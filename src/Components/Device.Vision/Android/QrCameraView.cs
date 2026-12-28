using Android.Content;
using Android.Graphics;
using Android.Runtime;
using Android.Views;
using Android.Widget;
using Xamarin.Google.MLKit.Vision.BarCode;
using Xamarin.Google.MLKit.Vision.Common;
using Camera = Android.Hardware.Camera;
using MlBarcode = Xamarin.Google.MLKit.Vision.Barcode.Common.Barcode;

// Android's first camera API is marked obsolete but is still part of every Android version. It needs a tenth of the
// code of its successor and no extra libraries (CameraX would need AndroidX versions newer than .NET MAUI supports).
#pragma warning disable CS0618, CA1422

namespace TravelVault.Device.Vision;

/// <summary>
/// A live camera picture that reads QR codes by itself, as payment apps do: point the phone at the code, no photo.
/// Frames are looked at in memory one at a time and never stored. The camera is on only while the view is visible.
/// Needs the camera permission before it is shown.
/// </summary>
public sealed class QrCameraView : FrameLayout, TextureView.ISurfaceTextureListener, Camera.IPreviewCallback
{
    private readonly TextureView _picture;
    private IBarcodeScanner? _reader;
    private Camera? _camera;
    private SurfaceTexture? _surface;
    private Camera.Size? _size;
    private int _rotation;
    private bool _visible;

    public QrCameraView(Context context)
        : base(context)
    {
        _picture = new TextureView(context) { SurfaceTextureListener = this };
        SetBackgroundColor(Color.Black);
        AddView(_picture, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
    }

    /// <summary>A QR code was read (main thread). Return true to stop, false to keep looking.</summary>
    public Func<string, bool>? Read { get; set; }

    /// <summary>The camera can't be used (main thread), e.g. another app holds it.</summary>
    public Action? Unavailable { get; set; }

    public void OnSurfaceTextureAvailable(SurfaceTexture surface, int width, int height)
    {
        _surface = surface;
        Start();
    }

    public bool OnSurfaceTextureDestroyed(SurfaceTexture surface)
    {
        Stop();
        _surface = null;
        return true;
    }

    public void OnSurfaceTextureSizeChanged(SurfaceTexture surface, int width, int height) => FillView();

    public void OnSurfaceTextureUpdated(SurfaceTexture surface)
    {
    }

    /// <summary>Leaving the app or turning the screen off releases the camera; coming back takes it again.</summary>
    protected override void OnWindowVisibilityChanged(ViewStates visibility)
    {
        base.OnWindowVisibilityChanged(visibility);
        _visible = visibility == ViewStates.Visible;
        if (_visible)
        {
            Start();
        }
        else
        {
            Stop();
        }
    }

    protected override void OnDetachedFromWindow()
    {
        Stop();
        base.OnDetachedFromWindow();
    }

    public void OnPreviewFrame(byte[]? data, Camera? camera)
    {
        if (data is not null && _camera is not null)
        {
            _ = LookAsync(data);
        }
    }

    private void Start()
    {
        if (_camera is not null || _surface is null || !_visible)
        {
            return;
        }

        try
        {
            _camera = Camera.Open(); // the main back camera
            if (_camera is null)
            {
                Unavailable?.Invoke();
                return;
            }

            var info = new Camera.CameraInfo();
            Camera.GetCameraInfo(0, info);
            _rotation = (info.Orientation - DisplayDegrees() + 360) % 360;
            var settings = _camera.GetParameters()!;

            // Full HD if there is one: invite codes are dense and need the detail.
            _size = settings.SupportedPreviewSizes!.Where(s => s.Width <= 1920 && s.Height <= 1920).MaxBy(s => s.Width * s.Height) ?? settings.PreviewSize!;
            settings.SetPreviewSize(_size.Width, _size.Height);
            settings.PreviewFormat = ImageFormatType.Nv21;
            var focus = settings.SupportedFocusModes ?? [];
            if (focus.Contains(Camera.Parameters.FocusModeContinuousPicture))
            {
                settings.FocusMode = Camera.Parameters.FocusModeContinuousPicture;
            }
            else if (focus.Contains(Camera.Parameters.FocusModeContinuousVideo))
            {
                settings.FocusMode = Camera.Parameters.FocusModeContinuousVideo;
            }

            _camera.SetParameters(settings);
            _camera.SetDisplayOrientation(_rotation);
            _camera.SetPreviewTexture(_surface);
            _camera.StartPreview();
            _reader = BarcodeScanning.GetClient(new BarcodeScannerOptions.Builder().SetBarcodeFormats(MlBarcode.FormatQrCode).Build());
            FillView();
            _camera.SetOneShotPreviewCallback(this);
        }
        catch (Exception ex) when (ex is Java.Lang.Exception or Java.IO.IOException)
        {
            Android.Util.Log.Warn("TravelVault", $"Camera: {ex.Message}");
            Stop();
            Unavailable?.Invoke();
        }
    }

    private void Stop()
    {
        var camera = _camera;
        _camera = null;
        if (camera is not null)
        {
            camera.SetOneShotPreviewCallback(null);
            camera.StopPreview();
            camera.Release();
        }

        _reader?.Close();
        _reader = null;
    }

    /// <summary>One frame at a time: the next is asked for when this one is done, so slow phones don't fall behind.</summary>
    private async Task LookAsync(byte[] frame)
    {
        var camera = _camera;
        if (_reader is not { } reader || _size is not { } size || camera is null)
        {
            return;
        }

        var found = new List<string>();
        try
        {
            using var input = InputImage.FromByteArray(frame, size.Width, size.Height, _rotation, (int)ImageFormatType.Nv21);
            var result = await reader.Process(input).AsTask();
            if (result?.JavaCast<JavaList>() is { } codes)
            {
                found.AddRange(codes.Cast<Java.Lang.Object>().Select(o => o.JavaCast<MlBarcode>()?.RawValue).Where(v => !string.IsNullOrEmpty(v))!);
            }
        }
        catch (Java.Lang.Exception ex)
        {
            Android.Util.Log.Warn("TravelVault", $"QR frame skipped: {ex.Message}"); // e.g. closed while leaving
        }

        Post(() =>
        {
            if (_camera is null || !ReferenceEquals(_camera, camera))
            {
                return; // stopped meanwhile
            }

            if (found.Any(value => Read?.Invoke(value) == true))
            {
                Stop();
                return;
            }

            _camera.SetOneShotPreviewCallback(this);
        });
    }

    /// <summary>Fills the view without stretching (the camera's picture has another shape than the screen).</summary>
    private void FillView()
    {
        if (_size is null || _picture.Width == 0 || _picture.Height == 0)
        {
            return;
        }

        var sideways = _rotation % 180 != 0;
        var pictureShape = sideways ? _size.Height / (float)_size.Width : _size.Width / (float)_size.Height;
        var viewShape = _picture.Width / (float)_picture.Height;
        using var matrix = new Matrix();
        matrix.SetScale(Math.Max(1f, pictureShape / viewShape), Math.Max(1f, viewShape / pictureShape), _picture.Width / 2f, _picture.Height / 2f);
        _picture.SetTransform(matrix);
    }

    private int DisplayDegrees() => Display?.Rotation switch
    {
        SurfaceOrientation.Rotation90 => 90,
        SurfaceOrientation.Rotation180 => 180,
        SurfaceOrientation.Rotation270 => 270,
        _ => 0,
    };
}
