using TravelVault.Core.Common;
using TravelVault.Core.Documents;
using TravelVault.Core.Families;
using TravelVault.Core.Travelers;
using TravelVault.Core.Trips;
using TravelVault.Core.Vault;

namespace TravelVault.Core.Sync;

public sealed partial class FamilySync
{
    /// <summary>
    /// Applies one signed change from another phone. Checks, in order: right family; known author whose signature
    /// verifies; not written after the author was removed; newer than what we have. Conflicts: last writer wins by
    /// hybrid timestamp (documents keep local user edits, see DocumentConflicts).
    /// </summary>
    private async Task ApplyChangeAsync(Cycle ctx, SignedChange change, CancellationToken ct)
    {
        if (change.FamilyId != ctx.Family.Id || !SafeId(change.Id))
        {
            return;
        }

        var author = ctx.Family.Find(change.Author);
        if (author is null || author.SigningPublicKey.Length == 0 || !change.Verify(author.SigningPublicKey))
        {
            return;
        }

        if (author.RemovedAt is { } removed && change.VersionValue.WallMs > removed.ToUnixTimeMilliseconds())
        {
            return; // written after removal: not accepted
        }

        if (await _store.GetChangeAsync(change.Type, change.Id, ct) is { } known && change.VersionValue <= known.VersionValue)
        {
            return; // already have this or something newer
        }

        _session.Versions.Observe(change.VersionValue);
        var applied = change.Type switch
        {
            DocType => await ApplyDocumentAsync(ctx, change, ct),
            TravelerType => await ApplyTravelerAsync(ctx, change, ct),
            TripType => await ApplyTripAsync(ctx, change, ct),
            FamilyType => await ApplyFamilyAsync(ctx, change, ct),
            VoteType => AcceptVote(ctx, change),
            BaseType => await ApplyBaseAsync(ctx, change, ct),
            _ => false,
        };

        if (!applied)
        {
            return;
        }

        await _store.SaveChangeAsync(change, ct);
        ctx.Received++;
        var recordType = change.Type switch
        {
            DocType => RecordType.Document,
            TravelerType => RecordType.Traveler,
            TripType => RecordType.Trip,
            _ => RecordType.Family,
        };
        await _events.PublishAsync(new VaultChange(ctx.Family.Id, recordType, change.Id, FromSync: true), ct);
    }

    private async Task<bool> ApplyDocumentAsync(Cycle ctx, SignedChange change, CancellationToken ct)
    {
        var incoming = FromJson<TravelDocument>(change.Payload);
        if (incoming is null || incoming.Id != change.Id || incoming.FamilyId != ctx.Family.Id)
        {
            return false;
        }

        var local = await _documents.GetAsync(incoming.Id, ct);
        if (local is not null && (local.FamilyId != ctx.Family.Id || incoming.Version <= local.Version))
        {
            return false;
        }

        if (local is { Visibility: Visibility.Private } && local.OwnerMemberId == Me)
        {
            return false; // my private document: nobody else may change it
        }

        await _documents.SaveAsync(local is null ? incoming : DocumentConflicts.Resolve(local, incoming), ct);
        if (local is null)
        {
            await NoteAddedAsync(ctx, incoming, ct);
        }

        return true;
    }

    private async Task<bool> ApplyTravelerAsync(Cycle ctx, SignedChange change, CancellationToken ct)
    {
        var incoming = FromJson<Traveler>(change.Payload);
        if (incoming is null || incoming.Id != change.Id || incoming.FamilyId != ctx.Family.Id)
        {
            return false;
        }

        var local = await _travelers.GetAsync(incoming.Id, ct);
        if (local is not null && (local.FamilyId != ctx.Family.Id || !Versioning.Wins(incoming, local)))
        {
            return false;
        }

        await _travelers.SaveAsync(incoming, ct);
        return true;
    }

    private async Task<bool> ApplyTripAsync(Cycle ctx, SignedChange change, CancellationToken ct)
    {
        var incoming = FromJson<Trip>(change.Payload);
        if (incoming is null || incoming.Id != change.Id || incoming.FamilyId != ctx.Family.Id)
        {
            return false;
        }

        var local = await _trips.GetAsync(incoming.Id, ct);
        if (local is not null && (local.FamilyId != ctx.Family.Id || !Versioning.Wins(incoming, local)))
        {
            return false;
        }

        await _trips.SaveAsync(incoming, ct);
        return true;
    }

    /// <summary>
    /// Membership changes have the strictest rules: written by an active admin (or a member the others voted in, see FamilySync.Recovery,
    /// or who removed the last admin) — or a member leaving (only their own "removed" mark changes) or inviting, renaming or removing
    /// (no other role changes, see FamilySync.Invites); existing members' keys can never change (key pinning: a forged "same member, new key"
    /// is refused); nobody removed ever comes back; a new key epoch is only accepted once this phone holds that epoch's key.
    /// With a new key (<paramref name="rekeyed"/>) the record counts even if this phone wrote a later one under the old key;
    /// a catch-up is one member's word for everything this phone missed (see FamilySync.Membership).
    /// </summary>
    private async Task<bool> ApplyFamilyAsync(Cycle ctx, SignedChange change, CancellationToken ct, bool rekeyed = false, bool catchUp = false)
    {
        var incoming = FromJson<Family>(change.Payload);
        var local = ctx.Family;
        if (incoming is null || incoming.Id != local.Id || (incoming.Version <= local.Version && !rekeyed)
            || (incoming.KeyEpoch == local.KeyEpoch && incoming.RelayTopic != local.RelayTopic && !rekeyed))
        {
            return false;
        }

        var older = incoming.Version <= local.Version;
        var byAdmin = local.IsAdmin(change.Author) || TookOver(local, incoming, change.Author) || await IsVotedAdminAsync(local, change.Author, ct);
        var restored = Admitted(local) && KeepRemovals(local, incoming);
        var merged = (Admitted(local) && MergeMissingMembers(local, incoming)) | restored | older;
        if (!byAdmin && !catchUp && !IsSelfLeave(local, incoming, change.Author) && !IsMemberChange(local, incoming, change.Author))
        {
            return false;
        }

        foreach (var member in local.Members.Where(m => m.SigningPublicKey.Length > 0))
        {
            if (incoming.Find(member.MemberId) is not { } same
                || !same.SigningPublicKey.AsSpan().SequenceEqual(member.SigningPublicKey)
                || (member.AgreementPublicKey.Length > 0 && !same.AgreementPublicKey.AsSpan().SequenceEqual(member.AgreementPublicKey)))
            {
                return false;
            }
        }

        if (incoming.KeyEpoch < local.KeyEpoch || (incoming.KeyEpoch != local.KeyEpoch && await KeyAsync(incoming.Id, incoming.KeyEpoch, ct) is null))
        {
            return false;
        }

        var wasAdmitted = Admitted(local);
        if (byAdmin && wasAdmitted)
        {
            await SetAcceptedAsync(FromJson<Family>(change.Payload)!, ct); // as the admin wrote it, without merged members
        }

        await _families.SaveAsync(incoming, ct);
        ctx.Family = incoming;
        ctx.Relay = _relays.For(incoming.RelayServer);

        foreach (var added in incoming.ActiveMembers.Where(m => local.Find(m.MemberId) is null && m.MemberId != Me))
        {
            Tell(local.Id, $"{added.DisplayName} joined {incoming.Name}");
        }

        if (incoming.Find(Me) is { IsActive: false })
        {
            await MarkRemovedAsync(incoming, ct);
            return true;
        }

        if (!wasAdmitted && incoming.IsActiveMember(Me))
        {
            ctx.JustAdmitted = true;
            Tell(local.Id, $"You joined {incoming.Name}");
        }

        var gone = incoming.Members.Where(m => !m.IsActive && local.Find(m.MemberId) is { IsActive: true }).ToList();
        foreach (var member in gone)
        {
            Tell(local.Id, catchUp ? $"{member.DisplayName} is no longer in {incoming.Name}"
                : member.MemberId == change.Author ? $"{member.DisplayName} left {incoming.Name}"
                : $"{local.Find(change.Author)!.DisplayName} removed {member.DisplayName} from {incoming.Name}");
        }

        // Someone left on their own: they still hold the key, so the lead admin rotates it. The same if the new key
        // was also given to someone this phone knows is removed (two people removed others at the same moment).
        if ((gone.Count > 0 && incoming.KeyEpoch == local.KeyEpoch && !rekeyed && LeadAdmin(incoming) == Me) || (restored && rekeyed))
        {
            ctx.NeedsRotation = true;
        }

        if (merged)
        {
            await _store.SaveChangeAsync(change, ct); // the record this one builds on
            _session.Stamp(incoming);
            await _families.SaveAsync(incoming, ct);
            await _events.PublishAsync(new VaultChange(incoming.Id, RecordType.Family, incoming.Id), ct); // signs + queues the merged record
        }

        return true;
    }

    private static bool IsSelfLeave(Family local, Family incoming, string author)
    {
        if (local.Find(author) is not { IsActive: true } || incoming.Find(author) is not { IsActive: false })
        {
            return false;
        }

        // Nothing else may change: same name, relay, epoch, and the same other members with the same roles.
        if (incoming.Name != local.Name || incoming.RelayTopic != local.RelayTopic || incoming.KeyEpoch != local.KeyEpoch || incoming.Members.Count != local.Members.Count)
        {
            return false;
        }

        return local.Members.Where(m => m.MemberId != author).All(m =>
            incoming.Find(m.MemberId) is { } x && x.Role == m.Role && x.RemovedAt == m.RemovedAt);
    }

    /// <summary>One admin acts for automatic tasks so two admins don't rotate at once: the lowest member id.</summary>
    private static string? LeadAdmin(Family family) =>
        family.ActiveMembers.Where(m => m.Role == MemberRole.Admin).Select(m => m.MemberId).Order(StringComparer.Ordinal).FirstOrDefault();

    private async Task MarkRemovedAsync(Family family, CancellationToken ct)
    {
        await _settings.SetAsync(Keys.Removed(family.Id), "1", ct);
        Tell(family.Id, $"You were removed from {family.Name}. Documents already on this phone stay until you delete them.");
        await _events.PublishAsync(new VaultChange(family.Id, RecordType.Family, family.Id, FromSync: true), ct);
    }
}
