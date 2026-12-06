using System.Security.Cryptography;
using Android.Content;
using Android.Content.PM;
using TravelVault.Core.AppUpdater;

namespace TravelVault.App.Services;

/// <summary>
/// Travel Vault's last release: it is now part of a new app (the one that was Use It Before). This finds that app,
/// installs it, opens it, and hands everything over to it, only ever to the genuine one: its signing certificate is
/// checked every time. After the hand-over this phone's Travel Vault stops syncing for good (the new app carries on
/// with the same identity in the family, so the two must never both sync).
/// </summary>
public static class NewApp
{
    public const string Package = "io.github.saisanthosh97.hometracker";

    /// <summary>The new app's test build, signed with the same key (installs beside the real one).</summary>
    public const string PreviewPackage = "io.github.saisanthosh97.hometracker.preview";

    /// <summary>SHA-256 of the new app's signing certificate.</summary>
    public const string CertificateSha256 = "f8b20d73f6722b4c3f257d84332dafb00193a1fc203d35b2d8bfcac0421777c8";

    /// <summary>Where the new app is released (it is Use It Before's update).</summary>
    public const string Owner = "SaiSanthosh97";
    public const string Repository = "expiry-tracker";

    private static Context Context => Platform.AppContext;

    /// <summary>After the hand-over: no more syncing, reminders or background work; the app only points to the new one.</summary>
    public static bool Moved
    {
        get => Preferences.Default.Get("handover.moved", false);
        set => Preferences.Default.Set("handover.moved", value);
    }

    /// <summary>The genuine new app on this phone (the real one, else its test build), or null.</summary>
    public static string? Installed() => new[] { Package, PreviewPackage }.FirstOrDefault(p => IsGenuine(p));

    public static bool IsGenuine(string package) =>
        CertificateOf(flags => Context.PackageManager!.GetPackageInfo(package, flags)) == CertificateSha256;

    /// <summary>A downloaded APK: the new app's package, signed with its certificate.</summary>
    public static bool IsGenuineDownload(string path) =>
        CertificateOf(flags => Context.PackageManager!.GetPackageArchiveInfo(path, flags) is { PackageName: Package } info ? info : null) == CertificateSha256;

    /// <summary>SHA-256 of the (single) signing certificate, or null (not installed, unreadable, or several signers).</summary>
    private static string? CertificateOf(Func<PackageInfoFlags, PackageInfo?> load)
    {
        try
        {
            Signature[]? signers;
            if (OperatingSystem.IsAndroidVersionAtLeast(28))
            {
                signers = load(PackageInfoFlags.SigningCertificates)?.SigningInfo is { HasMultipleSigners: false } signing ? signing.GetApkContentsSigners() : null;
            }
            else
            {
#pragma warning disable CA1422, CS0618 // Android 8 has only the older API (same certificate)
                signers = load(PackageInfoFlags.Signatures)?.Signatures?.ToArray();
#pragma warning restore CA1422, CS0618
            }

            return signers is { Length: 1 } && signers[0].ToByteArray() is { } certificate ? Convert.ToHexStringLower(SHA256.HashData(certificate)) : null;
        }
        catch (PackageManager.NameNotFoundException)
        {
            return null;
        }
    }

    public static void Open()
    {
        if (Installed() is { } package && Context.PackageManager!.GetLaunchIntentForPackage(package) is { } launch)
        {
            launch.AddFlags(ActivityFlags.NewTask);
            Context.StartActivity(launch);
        }
    }

    public static void UninstallMe()
    {
        var intent = new Intent(Intent.ActionDelete, Android.Net.Uri.Parse("package:" + Context.PackageName));
        intent.AddFlags(ActivityFlags.NewTask);
        Context.StartActivity(intent);
    }

    /// <summary>
    /// Asks (at most once a day) to move: open the new app if it's here (it brings everything over), or install it.
    /// </summary>
    public static async Task OfferAsync(HttpClient http, Dialogs dialogs)
    {
        if (Moved || Preferences.Default.Get("handover.askedDay", -1) == DateOnly.FromDateTime(DateTime.Now).DayNumber)
        {
            return;
        }

        Preferences.Default.Set("handover.askedDay", DateOnly.FromDateTime(DateTime.Now).DayNumber);
        if (Installed() is not null)
        {
            if (await dialogs.ConfirmAsync(
                    "Travel Vault has moved",
                    "Travel Vault is now part of a new app, and it's on this phone. Open it: it brings your tickets, trips and family over with one tap. Nobody has to join again.",
                    "Open it",
                    "Later"))
            {
                Open();
            }

            return;
        }

        if (await dialogs.ConfirmAsync(
                "Travel Vault is moving",
                "Travel Vault is becoming part of a new app, with your family's lists and food reminders in one place. Install it now? Then it brings your tickets over with one tap.",
                "Install",
                "Later"))
        {
            await InstallAsync(http, dialogs);
        }
    }

    /// <summary>Downloads the new app's latest release and opens Android's installer, after checking it's genuine.</summary>
    public static async Task InstallAsync(HttpClient http, Dialogs dialogs)
    {
        if (Context.PackageManager?.CanRequestPackageInstalls() != true)
        {
            await dialogs.AlertAsync("Install", "Allow Travel Vault to install apps (Android asks once), then tap Install again.");
            var allow = new Intent(Android.Provider.Settings.ActionManageUnknownAppSources, Android.Net.Uri.Parse($"package:{Context.PackageName}"));
            allow.AddFlags(ActivityFlags.NewTask);
            Context.StartActivity(allow);
            return;
        }

        try
        {
            var release = await new GitHubReleaseChecker(http, Owner, Repository, ".apk").CheckAsync(new Version(0, 0, 0))
                ?? throw new HttpRequestException("No release found.");
            var folder = Path.Combine(FileSystem.CacheDirectory, "new-app");
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }

            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "new-app.apk");
            await new UpdateDownloader(http).DownloadAsync(release, path);

            // Only ever install the genuine app: the same package and signing certificate as pinned above.
            if (!IsGenuineDownload(path))
            {
                File.Delete(path);
                await dialogs.AlertAsync("Install", "The download wasn't the genuine app, so it wasn't installed.");
                return;
            }

            await Launcher.Default.OpenAsync(new OpenFileRequest("Install", new ReadOnlyFile(path, "application/vnd.android.package-archive")));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or DamagedDownloadException)
        {
            await dialogs.AlertAsync("Install", "Couldn't download the new app. Check the internet and try again.");
        }
    }
}
