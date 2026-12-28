using Android.App;
using Android.Content;
using Android.Provider;
using AndroidApp = Android.App.Application;

namespace TravelVault.Device.Files;

/// <summary>
/// Android's own file chooser, opened in the Downloads folder, where the app saves backups. (MAUI's FilePicker can't
/// choose a start folder, and after a reinstall Android doesn't let the app look for its old files itself.)
/// </summary>
public static class DownloadsPicker
{
    private const int RequestCode = 7301;

    private static TaskCompletionSource<Android.Net.Uri?>? _waiting;

    /// <returns>The chosen file, or null when cancelled.</returns>
    public static async Task<Stream?> PickAsync(Activity activity)
    {
        _waiting?.TrySetResult(null);
        var waiting = _waiting = new TaskCompletionSource<Android.Net.Uri?>();
        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*"); // the backup's own ending has no known type
        intent.PutExtra(DocumentsContract.ExtraInitialUri, DocumentsContract.BuildDocumentUri("com.android.externalstorage.documents", "primary:Download"));
        activity.StartActivityForResult(intent, RequestCode);
        return await waiting.Task is { } uri ? AndroidApp.Context.ContentResolver!.OpenInputStream(uri) : null;
    }

    /// <summary>Called by the activity with every result; ignores those of others.</summary>
    public static void OnResult(int requestCode, Result result, Intent? data)
    {
        if (requestCode == RequestCode)
        {
            _waiting?.TrySetResult(result == Result.Ok ? data?.Data : null);
        }
    }
}
