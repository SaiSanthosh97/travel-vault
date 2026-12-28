using System.Security.Cryptography;
using System.Text;
using TravelVault.Core.Families;
using TravelVault.Core.Vault;

namespace TravelVault.Core.Sync;

/// <summary>
/// Invitations by members who aren't admins (C-035). Their family record is accepted only if it does nothing but add
/// ordinary members. Two details keep every phone in step:
/// the last admin-signed record travels along ("base"), so a phone that missed it can still check what was added;
/// and when two members invite at the same moment, their additions are merged instead of one refusing the other.
/// </summary>
public sealed partial class FamilySync
{
    internal const string BaseType = "base";

    /// <summary>Only adds ordinary, active members with new keys; everything else is exactly as before.</summary>
    private static bool IsMemberInvite(Family local, Family incoming, string author)
    {
        if (!Admitted(local) || !IsNonAdmin(local, author) || incoming.IsDeleted != local.IsDeleted || incoming.Name != local.Name
            || incoming.RelayServer != local.RelayServer || incoming.RelayTopic != local.RelayTopic || incoming.KeyEpoch != local.KeyEpoch
            || incoming.Members.Select(m => m.MemberId).Distinct(StringComparer.Ordinal).Count() != incoming.Members.Count
            || incoming.Members.Select(m => Convert.ToBase64String(m.SigningPublicKey)).Distinct(StringComparer.Ordinal).Count() != incoming.Members.Count)
        {
            return false;
        }

        return incoming.Members.All(m => local.Find(m.MemberId) is { } same
            ? same.Role == m.Role && same.RemovedAt == m.RemovedAt && same.DisplayName == m.DisplayName
            : m is { Role: MemberRole.Member, IsActive: true, SigningPublicKey.Length: > 0, AgreementPublicKey.Length: > 0 });
    }

    /// <summary>
    /// Puts back members this phone knows but the newer record doesn't: they were invited at the same time by someone
    /// else. (Nobody is ever deleted from the list, only marked removed, so a missing member always means this.)
    /// </summary>
    private static bool MergeMissingMembers(Family local, Family incoming)
    {
        var missing = local.Members.Where(m => incoming.Find(m.MemberId) is null).ToList();
        incoming.Members.AddRange(missing);
        return missing.Count > 0;
    }

    /// <summary>Before a non-admin signs a family record: keep the last admin-signed one beside it.</summary>
    private async Task KeepBaseAsync(Family family, CancellationToken ct)
    {
        if (await _store.GetChangeAsync(FamilyType, family.Id, ct) is not { } current || !family.IsAdmin(current.Author))
        {
            return; // already built on a member's record: its base is kept
        }

        var change = SignedChange.Create(BaseType, BaseId(family.Id), family.Id, _session.Versions.Next(), Me, Json(current), _session.DeviceKeys);
        await _store.SaveChangeAsync(change, ct);
        await _store.EnqueueAsync(family.Id, "change", Json(change), ct);
    }

    /// <summary>Applies the admin-signed record inside, with all the usual checks (its own signature counts, not the sender's).</summary>
    private async Task<bool> ApplyBaseAsync(Cycle ctx, SignedChange change, CancellationToken ct)
    {
        if (change.Id != BaseId(ctx.Family.Id) || !ctx.Family.IsActiveMember(change.Author)
            || FromJson<SignedChange>(change.Payload) is not { Type: FamilyType } inner || inner.Id != ctx.Family.Id)
        {
            return false;
        }

        await ApplyChangeAsync(ctx, inner, ct);
        return true;
    }

    private Task SetAcceptedAsync(Family family, CancellationToken ct) =>
        _settings.SetJsonAsync(Keys.AdminAccepted(family.Id), family.Members.Select(m => m.MemberId).ToList(), ct);

    /// <summary>
    /// Members who may choose a new admin: active non-admins an admin has accepted. People a member invited don't
    /// count until then, so nobody can invite their own second phone to win the vote.
    /// </summary>
    private async Task<HashSet<string>> EligibleAsync(Family family, CancellationToken ct)
    {
        var accepted = await _settings.GetJsonAsync<List<string>>(Keys.AdminAccepted(family.Id), ct);
        if (accepted is null && await _store.GetChangeAsync(BaseType, BaseId(family.Id), ct) is { } kept
            && FromJson<SignedChange>(kept.Payload) is { Type: FamilyType } record && record.Id == family.Id
            && family.IsAdmin(record.Author) && record.Verify(family.Find(record.Author)!.SigningPublicKey))
        {
            // No admin has written since this phone joined: the last admin record tells who was accepted.
            accepted = FromJson<Family>(record.Payload)?.Members.Select(m => m.MemberId).ToList();
        }

        return family.ActiveMembers.Where(m => m.Role != MemberRole.Admin && (accepted is null || accepted.Contains(m.MemberId)))
            .Select(m => m.MemberId).ToHashSet(StringComparer.Ordinal);
    }

    private static string BaseId(string familyId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("base|" + familyId)))[..32];
}
