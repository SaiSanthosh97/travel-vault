using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TravelVault.App.Resources.Strings;
using TravelVault.App.Services;
using TravelVault.App.Views;
using TravelVault.Device.Files;
using TravelVault.Core.Backup;

namespace TravelVault.App.ViewModels;

/// <summary>Decides where the app starts: setup, lock, or home.</summary>
public sealed class StartViewModel(VaultHost host, LockService lockService, UpdateService updates)
{
    public async Task RouteAsync()
    {
        if (!host.IsSetUp)
        {
            await Nav.GoAsync("//welcome");
            return;
        }

        if (!await host.EnsureOpenAsync())
        {
            // The Keystore key is gone (factory reset, app data copied): restore a backup, or start over and rejoin the family.
            await Nav.GoAsync("//welcome?lost=1");
            return;
        }

        if (lockService.IsEnabled && !await lockService.UnlockAsync())
        {
            await ((App)Application.Current!).ShowLockAsync();
        }

        await Nav.HomeAsync();
        await ((App)Application.Current!).AfterUnlockAsync();
        _ = updates.OfferIfDueAsync();
    }
}

/// <summary>J1: first launch, "your name". A new or reset phone restores a backup, or joins the family again.</summary>
public sealed partial class WelcomeViewModel(VaultHost host, AppSettings settings, ReminderService reminders, Dialogs dialogs) : ObservableObject, IQueryAttributable
{
    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool KeyLost { get; set; }

    public void ApplyQueryAttributes(IDictionary<string, object> query) => KeyLost = query.ContainsKey("lost");

    [RelayCommand]
    private async Task RestoreAsync()
    {
        if (!await dialogs.ConfirmAsync(AppResources.Restore_Title, AppResources.Restore_Where, AppResources.Restore_Choose)
            || Platform.CurrentActivity is not { } activity)
        {
            return;
        }

        await using var picked = await DownloadsPicker.PickAsync(activity);
        if (picked is null || await PasswordPage.AskAsync(choose: false) is not { } password)
        {
            return;
        }

        IsBusy = true;
        var path = FileActions.TemporaryPath("restore.tvbackup");
        try
        {
            // Copied first: a file from Google Drive can't be read back and forth.
            await using (var copy = File.Create(path))
            {
                await picked.CopyToAsync(copy);
            }

            await using (var backup = File.OpenRead(path))
            {
                await host.RestoreAsync(backup, password);
            }

            settings.CurrentFamilyId = null;
            await Nav.HomeAsync();
            Dialogs.Toast(AppResources.Restore_Done);
            await reminders.ReplanAsync();
            _ = host.Services.Sync.SyncAllAsync();
        }
        catch (WrongBackupPasswordException)
        {
            await dialogs.AlertAsync(AppResources.Restore_Title, AppResources.Restore_WrongPassword);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException)
        {
            await dialogs.AlertAsync(AppResources.Restore_Title, AppResources.Restore_NotBackup);
        }
        finally
        {
            File.Delete(path);
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CreateAsync()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            await dialogs.AlertAsync(AppResources.Welcome_Title, AppResources.Welcome_NameNeeded);
            return;
        }

        if (KeyLost && !await dialogs.ConfirmAsync(AppResources.Welcome_StartOverTitle, AppResources.Welcome_StartOverText, AppResources.Welcome_StartOver))
        {
            return;
        }

        IsBusy = true;
        try
        {
            if (KeyLost)
            {
                host.EraseEverything();
            }

            await host.CreateAsync(Name.Trim());
            await Nav.HomeAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }
}

