using TravelVault.Core.Backup;
using TravelVault.Core.Common;
using TravelVault.Core.Security;
using TravelVault.Core.Vault;

namespace TravelVault.Storage.Sqlite;

/// <summary>An unlocked vault: who this phone is, its database, and where its files live.</summary>
public sealed class OpenedVault(VaultSession session, VaultDatabase database, string folder) : IDisposable
{
    public VaultSession Session { get; } = session;

    public VaultDatabase Database { get; } = database;

    public string Folder { get; } = folder;

    public string FilesFolder => Path.Combine(Folder, "files");

    public string IncomingFolder => Path.Combine(Folder, "incoming");

    public void Dispose()
    {
        Database.Dispose();
        Session.KeyRing.Dispose();
        Session.DeviceKeys.Dispose();
    }
}

/// <summary>
/// First launch, every launch, restoring a backup and "erase everything". The only thing on disk outside the encrypted database is the
/// device master key wrapped by the platform key vault (Android Keystore) in <c>dmk.bin</c>.
/// </summary>
public sealed class VaultBootstrapper(string folder, IKeyVault keyVault, IClock clock)
{
    private string DmkPath => Path.Combine(folder, "dmk.bin");

    private string DbPath => Path.Combine(folder, "vault.db");

    public bool IsSetUp => File.Exists(DmkPath) && File.Exists(DbPath);

    /// <summary>New phone: master key, database and device keys.</summary>
    public async Task<OpenedVault> CreateAsync(string displayName, CancellationToken cancellationToken = default)
    {
        var name = displayName.Trim();
        if (name.Length == 0)
        {
            throw new ArgumentException("Please enter your name.", nameof(displayName));
        }

        using var keys = DeviceKeyPair.Create();
        var (signing, agreement) = keys.ExportPrivate();
        return await CreateVaultAsync(new DeviceIdentity(Ids.New(), name, signing, agreement), cancellationToken);
    }

    /// <returns>The vault, or null if the master key can't be unwrapped (e.g. the Keystore key was lost): offer to start over.</returns>
    public async Task<OpenedVault?> UnlockAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSetUp || KeyRing.Unlock(keyVault, await File.ReadAllBytesAsync(DmkPath, cancellationToken)) is not { } ring)
        {
            return null;
        }

        VaultDatabase db;
        try
        {
            db = VaultDatabase.Open(DbPath, ring.DatabaseKey());
        }
        catch (WrongKeyException)
        {
            ring.Dispose();
            return null;
        }

        var identity = await new DeviceIdentityStore(new SqliteSettings(db), ring).LoadAsync(cancellationToken);
        if (identity is null)
        {
            db.Dispose();
            ring.Dispose();
            return null;
        }

        return new OpenedVault(new VaultSession(identity.MemberId, identity.DisplayName, ring, identity.ToKeyPair(), clock), db, folder);
    }

    /// <summary>
    /// Restores a backup onto this phone (replacing anything here). The phone continues as the same family member
    /// (same member id and keys), so family phones keep trusting it; then a sync fills in anything newer.
    /// Nothing on the phone is touched until the password has opened the file.
    /// </summary>
    /// <exception cref="WrongBackupPasswordException">Wrong password.</exception>
    /// <exception cref="InvalidDataException">Not a backup, or damaged.</exception>
    public async Task<OpenedVault> RestoreAsync(Stream backupFile, string password, CancellationToken cancellationToken = default)
    {
        using var backup = await BackupFormat.OpenAsync(backupFile, password, cancellationToken);
        if (File.Exists(DmkPath))
        {
            EraseEverything();
        }

        var m = backup.Manifest;
        var vault = await CreateVaultAsync(new DeviceIdentity(m.MemberId, m.DisplayName, m.SigningPrivateKey, m.AgreementPrivateKey), cancellationToken);
        try
        {
            var db = vault.Database;
            var settings = new SqliteSettings(db);
            var documents = new SqliteDocumentRepository(db);
            var travelers = new SqliteTravelerRepository(db);
            var documentService = new DocumentService(
                vault.Session, documents, new FileVault(vault.FilesFolder), new SqliteFileKeyStore(db), NoRequests.Instance, new VaultEvents([]));
            var service = new BackupService(
                vault.Session, new SqliteFamilyRepository(db), travelers, documents, new SqliteTripRepository(db), new SqliteSyncStore(db), settings,
                documentService, new DeviceIdentityStore(settings, vault.Session.KeyRing));
            await service.ImportAsync(backup, new SearchService(new SqliteSearchIndex(db), documents, travelers), cancellationToken);
            return vault;
        }
        catch
        {
            vault.Dispose();
            EraseEverything(); // never leave a half-restored vault behind
            throw;
        }
    }

    private sealed class NoRequests : IFileRequester
    {
        public static readonly NoRequests Instance = new();

        public Task RequestAsync(string familyId, string fileVersionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>"Erase everything": destroys the Keystore key (all data becomes unreadable at once), then deletes the files.</summary>
    public void EraseEverything()
    {
        keyVault.Destroy();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
        {
            if (Directory.Exists(entry))
            {
                Directory.Delete(entry, recursive: true);
            }
            else
            {
                File.Delete(entry);
            }
        }
    }

    private async Task<OpenedVault> CreateVaultAsync(DeviceIdentity identity, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        var (ring, wrapped) = KeyRing.CreateNew(keyVault);
        await File.WriteAllBytesAsync(DmkPath, wrapped, cancellationToken);
        var db = VaultDatabase.Open(DbPath, ring.DatabaseKey());
        await new DeviceIdentityStore(new SqliteSettings(db), ring).SaveAsync(identity, cancellationToken);
        return new OpenedVault(new VaultSession(identity.MemberId, identity.DisplayName, ring, identity.ToKeyPair(), clock), db, folder);
    }
}
