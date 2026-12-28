using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TravelVault.App.Resources.Strings;
using TravelVault.App.Services;
using TravelVault.Core.Documents;
using TravelVault.Core.Parsing;

using Visibility = TravelVault.Core.Documents.Visibility;

namespace TravelVault.App.ViewModels;

public sealed record PageImage(byte[] Content, string MediaType);

/// <summary>
/// The in-app viewer (FR-A1): the decrypted file exists only in memory. PDFs are rendered to page images on the
/// phone, images shown as they are, shared text as text. Pages can be zoomed (see ZoomView). Barcode mode (FR-B3) turns brightness up and keeps the
/// screen on for gate scanners. If the file isn't on this phone yet, family phones are asked for it.
/// </summary>
public sealed partial class ViewerViewModel(VaultHost host, AppSettings settings, FileActions files) : ObservableObject, IQueryAttributable
{
    private string _id = "";
    private string? _fileId;

    [ObservableProperty]
    public partial string Title { get; set; } = "";

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool Missing { get; set; }

    [ObservableProperty]
    public partial string Text { get; set; } = "";

    [ObservableProperty]
    public partial bool BarcodeMode { get; set; }

    [ObservableProperty]
    public partial bool HasPages { get; set; }

    /// <summary>The pages to show, once they are decrypted and rendered.</summary>
    public event Action<IReadOnlyList<PageImage>>? PagesReady;

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        _id = query["id"]?.ToString() ?? "";
        _fileId = query.TryGetValue("file", out var f) ? f?.ToString() : null;
        BarcodeMode = query.ContainsKey("barcode");
    }

    partial void OnBarcodeModeChanged(bool value) => Services.Activity.SetBarcodeMode(value);

    public async Task LoadAsync()
    {
        if (await host.Services.Documents.GetAsync(_id) is not { } doc)
        {
            return;
        }

        Title = doc.Title;
        Services.Activity.SetSecure(doc.Visibility == Visibility.Private || doc.Type is DocumentType.Passport or DocumentType.Visa, settings);
        Services.Activity.SetBarcodeMode(BarcodeMode);
        IsBusy = true;
        try
        {
            if (await files.OpenAsync(doc, _fileId) is not { } file)
            {
                Missing = true;
                return;
            }

            Missing = false;
            var pages = new List<PageImage>();
            Text = "";
            switch (file.File.MediaType)
            {
                case MediaTypes.Pdf:
                    foreach (var page in await host.Services.Rasterizer.RenderPagesAsync(file.Content, 20))
                    {
                        pages.Add(new PageImage(page, MediaTypes.Detect(page) ?? MediaTypes.Png));
                    }

                    break;
                case MediaTypes.Text:
                    Text = System.Text.Encoding.UTF8.GetString(file.Content);
                    break;
                case MediaTypes.Heic:
                    pages.Add(new PageImage(await Task.Run(() => ToJpeg(file.Content)), MediaTypes.Jpeg));
                    break;
                default:
                    pages.Add(new PageImage(file.Content, file.File.MediaType));
                    break;
            }

            HasPages = pages.Count > 0;
            PagesReady?.Invoke(pages);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Text = AppResources.Viewer_CantShow;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>iPhone-style photos: Android can decode them, but its web view can't show them.</summary>
    private static byte[] ToJpeg(byte[] image)
    {
        using var bitmap = Android.Graphics.BitmapFactory.DecodeByteArray(image, 0, image.Length) ?? throw new InvalidDataException("The photo can't be read.");
        using var output = new MemoryStream();
        bitmap.Compress(Android.Graphics.Bitmap.CompressFormat.Jpeg!, 92, output);
        return output.ToArray();
    }

    public void Leave() => Services.Activity.SetBarcodeMode(false);

    [RelayCommand]
    private void ToggleBarcode() => BarcodeMode = !BarcodeMode;

    [RelayCommand]
    private async Task ShareAsync()
    {
        if (await host.Services.Documents.GetAsync(_id) is { } doc)
        {
            await files.ShareAsync(doc, _fileId);
        }
    }

    [RelayCommand]
    private Task RetryAsync() => LoadAsync();
}
