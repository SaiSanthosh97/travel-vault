using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Handlers;
using TravelVault.App.Resources.Strings;
using TravelVault.Device.Vision;

namespace TravelVault.App.Views;

/// <summary>The live camera picture inside a MAUI page.</summary>
public sealed class QrCamera : View
{
    /// <summary>A code was read; return true to stop looking.</summary>
    public Func<string, bool>? Read { get; set; }

    public Action? Unavailable { get; set; }
}

public sealed class QrCameraHandler() : ViewHandler<QrCamera, QrCameraView>(ViewMapper)
{
    protected override QrCameraView CreatePlatformView() => new(Context)
    {
        Read = text => VirtualView?.Read?.Invoke(text) ?? false,
        Unavailable = () => VirtualView?.Unavailable?.Invoke(),
    };
}

/// <summary>Point the phone at a QR code and it is read at once, like in a payment app (C-043).</summary>
public sealed class ScanPage : ContentPage
{
    private readonly TaskCompletionSource<string?> _done = new();

    private ScanPage(Func<string, bool> wanted)
    {
        BackgroundColor = Colors.Black;
        var hint = new Label { Text = AppResources.Scan_Hint, TextColor = Colors.White, FontSize = 18, HorizontalTextAlignment = TextAlignment.Center };
        var camera = new QrCamera
        {
            Read = text =>
            {
                if (!wanted(text))
                {
                    hint.Text = AppResources.Scan_WrongCode;
                    return false;
                }

                _ = CloseAsync(text);
                return true;
            },
            Unavailable = () => hint.Text = AppResources.Scan_NoCamera,
        };
        var frame = new Border
        {
            Stroke = Colors.White,
            StrokeThickness = 4,
            StrokeShape = new RoundRectangle { CornerRadius = 24 },
            BackgroundColor = Colors.Transparent,
            WidthRequest = 270,
            HeightRequest = 270,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            InputTransparent = true,
        };
        var text = new Border
        {
            BackgroundColor = Color.FromArgb("#99000000"),
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = 14 },
            Padding = new Thickness(16, 10),
            Margin = new Thickness(24, 56, 24, 0),
            VerticalOptions = LayoutOptions.Start,
            Content = hint,
        };
        var cancel = new Button { Text = AppResources.Common_Cancel, Margin = new Thickness(24, 0, 24, 40), VerticalOptions = LayoutOptions.End };
        cancel.Clicked += async (_, _) => await CloseAsync(null);
        Content = new Grid { Children = { camera, frame, text, cancel } };
    }

    /// <param name="wanted">Which codes count; others show a hint and scanning goes on.</param>
    /// <returns>The code's text, or null when cancelled.</returns>
    /// <exception cref="PermissionException">The camera isn't allowed.</exception>
    public static async Task<string?> ScanAsync(Func<string, bool> wanted)
    {
        if (await Permissions.RequestAsync<Permissions.Camera>() != PermissionStatus.Granted)
        {
            throw new PermissionException("Camera");
        }

        var page = new ScanPage(wanted);
        await Shell.Current.Navigation.PushModalAsync(page);
        return await page._done.Task;
    }

    protected override bool OnBackButtonPressed()
    {
        _ = CloseAsync(null);
        return true;
    }

    private async Task CloseAsync(string? result)
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        await Shell.Current.Navigation.PopModalAsync();
        _done.TrySetResult(result);
    }

    private bool _closing;
}
