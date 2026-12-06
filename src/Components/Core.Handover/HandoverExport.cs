using System.IO.Compression;
using System.Text;
using System.Text.Json;
using TravelVault.Core.Common;
using TravelVault.Core.Documents;
using TravelVault.Core.Families;
using TravelVault.Core.Security;
using TravelVault.Core.Sync;
using TravelVault.Core.Travelers;
using TravelVault.Core.Trips;
using TravelVault.Core.Vault;

namespace TravelVault.Core.Handover;

// The hand-over contract, the same records as the receiving app's HandoverBundle (HomeTracker.Platform.Migration.
// Handover): a zip with "bundle.json" and "files/<id>", sealed with RecipientBox to the receiving app's one-time key,
// label "handover/v1". Format 1; never change it.

public sealed record HandoverBundle(
    int Format,
    string App,
    string Dialect,
    HandoverIdentity Identity,
    List<HandoverGroup> Groups,
    List<HandoverRecord> Records,
    List<HandoverFile> Files,
    string? CurrentGroupId);

public sealed record HandoverIdentity(string MemberId, string DisplayName, string Signing, string Agreement);

public sealed record HandoverGroup(string Family, Dictionary<string, string> Keys, long LastSequence, List<string> Changes, bool Removed);

public sealed record HandoverRecord(string Type, string FamilyId, string Id, string Json);

public sealed record HandoverFile(string Id, string FamilyId, string Kind, string Entry);

/// <summary>
/// Packs everything Travel Vault has on this phone for the app it became part of: this phone's identity (its member id
/// and keys, which the family pins, so nobody joins again), every family with its keys and message numbering, every
/// document (private ones too: they stay private there), traveller and trip, and the original files.
/// </summary>
public sealed class HandoverExport(
    VaultSession session,
    IFamilyRepository families,
    ISettingsStore settings,
    ISyncStore store,
    IDocumentRepository documents,
    ITravelerRepository travelers,
    ITripRepository trips,
    DocumentService documentService)
{
    public const int Format = 1;
    public const string SealLabel = "handover/v1";

    /// <summary>The zip, sealed so only the receiving app's one-time key opens it.</summary>
    public async Task<byte[]> ExportSealedAsync(byte[] receiverPublicKey, string? currentFamilyId, CancellationToken ct = default) =>
        RecipientBox.Seal(receiverPublicKey, await ExportZipAsync(currentFamilyId, ct), SealLabel);

    public async Task<byte[]> ExportZipAsync(string? currentFamilyId, CancellationToken ct = default)
    {
        var (signing, agreement) = session.DeviceKeys.ExportPrivate();
        var bundle = new HandoverBundle(
            Format,
            "travelvault",
            "tv",
            new HandoverIdentity(session.MemberId, session.DisplayName, Convert.ToBase64String(signing), Convert.ToBase64String(agreement)),
            [],
            [],
            [],
            currentFamilyId);

        using var zipStream = new MemoryStream();
        using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var family in await families.ListAsync(ct))
            {
                var keys = new Dictionary<string, string>();
                foreach (var (epoch, wrapped) in await families.GetAllKeysAsync(family.Id, ct))
                {
                    if (session.KeyRing.Unprotect(wrapped, $"family/{family.Id}/{epoch}") is { } key)
                    {
                        keys[epoch.ToString(System.Globalization.CultureInfo.InvariantCulture)] = Convert.ToBase64String(key);
                    }
                }

                var seq = long.TryParse(await settings.GetAsync($"family.{family.Id}.seq", ct), out var n) ? n : 0;
                var removed = await settings.GetAsync($"family.{family.Id}.removed", ct) == "1";
                var changes = (await store.ListChangesAsync(family.Id, ct)).Select(Json).ToList();
                bundle.Groups.Add(new HandoverGroup(Json(family), keys, seq, changes, removed));
                if (removed)
                {
                    continue;
                }

                foreach (var traveler in await travelers.ListAsync(family.Id, includeDeleted: true, ct))
                {
                    bundle.Records.Add(new HandoverRecord("trv", family.Id, traveler.Id, Json(traveler)));
                }

                foreach (var trip in await trips.ListAsync(family.Id, ct))
                {
                    bundle.Records.Add(new HandoverRecord("trip", family.Id, trip.Id, Json(trip)));
                }

                foreach (var doc in (await documents.ListAsync(family.Id, ct)).Concat(await documents.ListDeletedAsync(family.Id, ct)))
                {
                    bundle.Records.Add(new HandoverRecord("doc", family.Id, doc.Id, Json(doc)));
                    foreach (var file in doc.Files)
                    {
                        if (await documentService.ReadLocalFileAsync(family.Id, file.Id, ct) is { } content)
                        {
                            var entry = "files/" + file.Id;
                            await using (var s = zip.CreateEntry(entry, CompressionLevel.NoCompression).Open())
                            {
                                await s.WriteAsync(content, ct);
                            }

                            bundle.Files.Add(new HandoverFile(file.Id, family.Id, "file", entry));
                        }
                    }
                }
            }

            await using var json = zip.CreateEntry("bundle.json").Open();
            await json.WriteAsync(Encoding.UTF8.GetBytes(Json(bundle)), ct);
        }

        return zipStream.ToArray();
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, JsonDefaults.Options);
}
