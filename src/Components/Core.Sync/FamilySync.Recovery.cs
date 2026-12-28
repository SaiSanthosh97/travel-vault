using System.Security.Cryptography;
using System.Text;
using TravelVault.Core.Families;
using TravelVault.Core.Vault;

namespace TravelVault.Core.Sync;

/// <summary>A member asking to become admin because the admin's phone is gone.</summary>
public sealed record AdminRequest(string CandidateId, string Name, int Approvals, int Needed, bool ApprovedByMe);

/// <summary>
/// Replacing a lost admin. An admin is a phone's keys, so a wiped phone takes the only admin with it. The members
/// left can then agree on a new one: each signs a vote, and more than half of the members an admin had accepted (never fewer than
/// two, so nobody can promote themselves) make the candidate an admin. Every phone counts the signed votes itself.
/// A vote is tied to the admins and key epoch it was cast under, so it can't be used again later.
/// Votes travel as ordinary signed changes; versions before 0.1.4 ignore them.
/// </summary>
public sealed partial class FamilySync
{
    internal const string VoteType = "vote";

    private sealed record AdminVote(string Candidate, int Epoch, List<string> Admins);

    /// <summary>
    /// How many members must agree on this phone becoming an admin (it counts as one), or null when that isn't
    /// possible: nobody else is left who could agree, or this phone was never accepted by an admin.
    /// </summary>
    public async Task<int?> VotesNeededAsync(string familyId, CancellationToken cancellationToken = default)
    {
        if (await _families.GetAsync(familyId, cancellationToken) is not { } family || !Admitted(family))
        {
            return null;
        }

        var eligible = await EligibleAsync(family, cancellationToken);
        return eligible.Count >= 2 && eligible.Contains(Me) ? Needed(eligible) : null;
    }

    private static int Needed(HashSet<string> eligible) => Math.Max(2, eligible.Count / 2 + 1);

    /// <summary>Asks the other members to make this phone an admin (this phone's own vote is the first).</summary>
    public Task RequestAdminAsync(string familyId, CancellationToken cancellationToken = default) => VoteAsync(familyId, Me, cancellationToken);

    /// <summary>Agrees that another member becomes an admin.</summary>
    public async Task ApproveAdminAsync(string familyId, string candidateId, CancellationToken cancellationToken = default)
    {
        if (!(await AdminRequestsAsync(familyId, cancellationToken)).Any(r => r.CandidateId == candidateId))
        {
            throw new FamilyRuleException("This request is no longer open.");
        }

        await VoteAsync(familyId, candidateId, cancellationToken);
    }

    /// <summary>Open requests: only those the candidate made themselves.</summary>
    public async Task<IReadOnlyList<AdminRequest>> AdminRequestsAsync(string familyId, CancellationToken cancellationToken = default)
    {
        if (await _families.GetAsync(familyId, cancellationToken) is not { } family || !Admitted(family))
        {
            return [];
        }

        var votes = await ValidVotesAsync(family, cancellationToken);
        var needed = Needed(await EligibleAsync(family, cancellationToken));
        return votes.Where(v => v.Key == v.Value)
            .Select(v => new AdminRequest(
                v.Key, family.Find(v.Key)!.DisplayName, votes.Count(x => x.Value == v.Key), needed, votes.GetValueOrDefault(Me) == v.Key))
            .ToList();
    }

    private async Task VoteAsync(string familyId, string candidate, CancellationToken ct)
    {
        await _cycleGate.WaitAsync(ct);
        try
        {
            var family = await _families.GetAsync(familyId, ct) ?? throw new InvalidOperationException("Not a member of this family.");
            var eligible = await EligibleAsync(family, ct);
            if (!Admitted(family) || await IsRemovedAsync(familyId, ct) || eligible.Count < 2 || !eligible.Contains(Me) || !eligible.Contains(candidate))
            {
                throw new FamilyRuleException("A new admin can't be chosen in this family.");
            }

            var vote = SignedChange.Create(
                VoteType, VoteId(family.Id, Me), family.Id, _session.Versions.Next(), Me,
                Json(new AdminVote(candidate, family.KeyEpoch, AdminIds(family))), _session.DeviceKeys);
            await _store.SaveChangeAsync(vote, ct);
            await _store.EnqueueAsync(family.Id, "change", Json(vote), ct);
        }
        finally
        {
            _cycleGate.Release();
        }

        await FlushAsync(familyId, ct);
    }

    /// <summary>Another member's vote: kept (and passed on) if it is their own and names a real candidate.</summary>
    private bool AcceptVote(Cycle ctx, SignedChange change)
    {
        if (change.Id != VoteId(ctx.Family.Id, change.Author) || FromJson<AdminVote>(change.Payload) is not { Admins: not null } vote
            || !IsNonAdmin(ctx.Family, change.Author) || !IsNonAdmin(ctx.Family, vote.Candidate))
        {
            return false;
        }

        if (vote.Candidate == change.Author && Counts(ctx.Family, vote))
        {
            Tell(ctx.Family.Id, $"{ctx.Family.Find(change.Author)!.DisplayName} asks to become admin of {ctx.Family.Name}. See the Family tab.");
        }

        return true;
    }

    /// <summary>The candidate's phone: once enough members agreed, become admin and publish the family record.</summary>
    private async Task BecomeAdminIfApprovedAsync(Cycle ctx, CancellationToken ct)
    {
        if (!Admitted(ctx.Family) || !IsNonAdmin(ctx.Family, Me) || !await IsVotedAdminAsync(ctx.Family, Me, ct))
        {
            return;
        }

        ctx.Family.Find(Me)!.Role = MemberRole.Admin;
        _session.Stamp(ctx.Family);
        await _families.SaveAsync(ctx.Family, ct);
        await _events.PublishAsync(new VaultChange(ctx.Family.Id, RecordType.Family, ctx.Family.Id), ct); // signs + queues the family record
        Tell(ctx.Family.Id, $"You are now an admin of {ctx.Family.Name}");
    }

    private async Task<bool> IsVotedAdminAsync(Family family, string memberId, CancellationToken ct)
    {
        if (!IsNonAdmin(family, memberId))
        {
            return false;
        }

        var votes = await ValidVotesAsync(family, ct);
        return votes.GetValueOrDefault(memberId) == memberId && votes.Count(v => v.Value == memberId) >= Needed(await EligibleAsync(family, ct));
    }

    /// <summary>Voter → candidate, one vote per eligible member, verified against the members' pinned keys.</summary>
    private async Task<Dictionary<string, string>> ValidVotesAsync(Family family, CancellationToken ct)
    {
        var votes = new Dictionary<string, string>(StringComparer.Ordinal);
        var eligible = await EligibleAsync(family, ct);
        foreach (var change in (await _store.ListChangesAsync(family.Id, ct)).Where(c => c.Type == VoteType))
        {
            if (change.Id == VoteId(family.Id, change.Author) && eligible.Contains(change.Author) && change.Verify(family.Find(change.Author)!.SigningPublicKey)
                && FromJson<AdminVote>(change.Payload) is { Admins: not null } vote && eligible.Contains(vote.Candidate) && Counts(family, vote))
            {
                votes[change.Author] = vote.Candidate;
            }
        }

        return votes;
    }

    private static bool Counts(Family family, AdminVote vote) =>
        vote.Epoch == family.KeyEpoch && vote.Admins.Order(StringComparer.Ordinal).SequenceEqual(AdminIds(family), StringComparer.Ordinal);

    private static List<string> AdminIds(Family family) =>
        [.. family.ActiveMembers.Where(m => m.Role == MemberRole.Admin).Select(m => m.MemberId).Order(StringComparer.Ordinal)];

    private static bool IsNonAdmin(Family family, string memberId) => family.Find(memberId) is { IsActive: true, Role: not MemberRole.Admin };

    /// <summary>One record per voter and family (a newer vote replaces the older one).</summary>
    private static string VoteId(string familyId, string voter) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"vote|{familyId}|{voter}")))[..32];
}
