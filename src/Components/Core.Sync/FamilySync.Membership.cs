using System.Security.Cryptography;
using System.Text;
using TravelVault.Core.Common;
using TravelVault.Core.Families;
using TravelVault.Core.Security;
using TravelVault.Core.Vault;

namespace TravelVault.Core.Sync;

public enum JoinOutcome
{
    Waiting,
    Joined,
    Rejected,
    Expired,
}

/// <summary>
/// Families and membership without a server:
/// create; invite in person (QR with the key) or remotely (text without the key + admin approval after comparing a
/// safety code); remove (with key rotation); leave.
/// </summary>
public sealed partial class FamilySync
{
    private const string JoinRequestPrefix = "tvj1.";
    private const string JoinApprovedPrefix = "tvj1ok.";
    private const string JoinRejectedPrefix = "tvj1no.";

    /// <summary>Creates a family with this phone as admin, a new key and topic, and this person's traveler profile.</summary>
    public async Task<Family> CreateFamilyAsync(string name, string relayServer = Family.DefaultRelay, CancellationToken cancellationToken = default)
    {
        var family = Family.Create(name, MeAsMember(), _session.Now, relayServer);
        await SaveKeyAsync(family.Id, family.KeyEpoch, AeadBox.NewKey(), cancellationToken);
        _session.Stamp(family);
        await _families.SaveAsync(family, cancellationToken);
        await _events.PublishAsync(new VaultChange(family.Id, RecordType.Family, family.Id), cancellationToken);
        await _travelerService.MyTravelerAsync(family.Id, cancellationToken);
        return family;
    }

    // ------------------------------------------------------------------ in person (QR)

    public async Task<InPersonInvite> CreateInPersonInviteAsync(string familyId, CancellationToken cancellationToken = default)
    {
        var family = await RequireMemberFamilyAsync(familyId, cancellationToken);
        var invite = new InPersonInvite(
            Ids.New(), InviteCodec.NewJoinSecret(), family.Id, family.Name, family.RelayServer, family.RelayTopic, family.KeyEpoch,
            await CurrentKeyAsync(family, cancellationToken), Me, _session.DeviceKeys.Public.Signing, _session.Now + InviteCodec.InPersonLifetime);
        await AddStoredInviteAsync(family.Id, new StoredInvite(invite.InviteId, false, null, invite.JoinSecret, invite.ExpiresAt), cancellationToken);
        return invite;
    }

    /// <summary>
    /// Joins from a scanned QR code. This phone stores a provisional copy of the family (just the inviting admin)
    /// and announces itself; the admin's phone checks the one-time invite and admits it, and the family record
    /// it then publishes completes the join on the next sync.
    /// </summary>
    public async Task<Family> JoinInPersonAsync(InPersonInvite invite, CancellationToken cancellationToken = default)
    {
        var known = await _families.GetAsync(invite.FamilyId, cancellationToken) is not null;
        var provisional = await EnterAsync(
            invite.FamilyId, invite.FamilyName, invite.RelayServer, invite.RelayTopic, invite.KeyEpoch, invite.FamilyKey,
            invite.InviterMemberId, invite.InviterSigningKey, cancellationToken);
        if (known)
        {
            return provisional;
        }

        var card = MemberCard.Of(Me, _session.DisplayName, _session.DeviceKeys.Public);
        var ctx = new Cycle(provisional, _relays.For(provisional.RelayServer));
        await PublishAsync(ctx, Kinds.Join, new JoinBody(card, invite.InviteId, Proof(invite.JoinSecret, card)), cancellationToken);
        return provisional;
    }

    /// <summary>
    /// Stores the key and a provisional family holding only the inviter, whose signature vouches for the family record
    /// that arrives next (version zero = not admitted yet).
    /// </summary>
    private async Task<Family> EnterAsync(
        string familyId, string name, string relayServer, string topic, int epoch, byte[] key, string inviterId, byte[] inviterSigningKey, CancellationToken ct)
    {
        if (await _families.GetAsync(familyId, ct) is { } existing)
        {
            // Restored from a backup made before the family's key changed: take the new key and topic from the
            // invite, then ask for everything that was missed. (An inviter we know must still have the same key.)
            // The same if two people changed the key at the same moment and this phone ended up on the other one.
            if ((epoch > existing.KeyEpoch || (epoch == existing.KeyEpoch && topic != existing.RelayTopic))
                && (existing.Find(inviterId) is not { } inviter || inviter.SigningPublicKey.AsSpan().SequenceEqual(inviterSigningKey)))
            {
                await SaveKeyAsync(existing.Id, epoch, key, ct);
                existing.KeyEpoch = epoch;
                existing.RelayTopic = topic;
                existing.RelayServer = relayServer;
                await _families.SaveAsync(existing, ct);
                await _settings.SetAsync(Keys.LastSync(existing.Id), null, ct);
            }

            return existing;
        }

        var provisional = new Family
        {
            Id = familyId,
            Name = name,
            RelayServer = relayServer,
            RelayTopic = topic,
            KeyEpoch = epoch,
            CreatedAt = _session.Now,
            Members =
            [
                new Member { MemberId = inviterId, DisplayName = "Admin", Role = MemberRole.Admin, SigningPublicKey = inviterSigningKey, AgreementPublicKey = [] },
                MeAsMember(),
            ],
        };
        await SaveKeyAsync(familyId, epoch, key, ct);
        await _families.SaveAsync(provisional, ct);
        return provisional;
    }

    private async Task HandleJoinAsync(Cycle ctx, Envelope envelope, byte[] box, byte[] signature, CancellationToken ct)
    {
        if (envelope.BodyAs<JoinBody>() is not { } body || body.Member.MemberId != envelope.From || !Admitted(ctx.Family) || !ctx.Family.IsActiveMember(Me))
        {
            return;
        }

        var keys = body.Member.Keys;
        if (!Signatures.Verify(keys.Signing, box, signature))
        {
            return;
        }

        var invites = await StoredInvitesAsync(ctx.Family.Id, ct);
        var invite = invites.FirstOrDefault(i => i.InviteId == body.InviteId && !i.Remote && !i.Used && i.ExpiresAt > _session.Now);
        if (invite is null || !CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(body.Proof), Convert.FromBase64String(Proof(invite.JoinSecret, body.Member))))
        {
            return;
        }

        await AdmitAsync(ctx.Family, body.Member, invite, ct);
        ctx.Family = await _families.GetAsync(ctx.Family.Id, ct) ?? ctx.Family;
    }

    // ------------------------------------------------------------------ remote (text + approval)

    public async Task<RemoteInvite> CreateRemoteInviteAsync(string familyId, TimeSpan? lifetime = null, CancellationToken cancellationToken = default)
    {
        var family = await RequireMemberFamilyAsync(familyId, cancellationToken);
        var invite = new RemoteInvite(
            Ids.New(), family.Id, family.Name, family.RelayServer, Family.NewTopic(), InviteCodec.NewJoinSecret(),
            Me, _session.DeviceKeys.Public.Signing, _session.DeviceKeys.Public.Agreement, _session.Now + (lifetime ?? InviteCodec.RemoteDefaultLifetime));
        await AddStoredInviteAsync(family.Id, new StoredInvite(invite.InviteId, true, invite.JoinTopic, invite.JoinSecret, invite.ExpiresAt), cancellationToken);
        return invite;
    }

    /// <summary>
    /// Sends this phone's keys to the admin (sealed so only the admin can read them).
    /// Returns the safety code to read out to the admin, who sees the same code before approving.
    /// </summary>
    public async Task<string> RequestRemoteJoinAsync(RemoteInvite invite, CancellationToken cancellationToken = default)
    {
        var card = MemberCard.Of(Me, _session.DisplayName, _session.DeviceKeys.Public);
        var request = new JoinRequest(invite.InviteId, card, Proof(invite.JoinSecret, card));
        var sealedRequest = RecipientBox.Seal(invite.AdminAgreementKey, Encoding.UTF8.GetBytes(Json(request)), "join/" + invite.InviteId);
        await _relays.For(invite.RelayServer).PublishAsync(invite.JoinTopic, JoinRequestPrefix + WireCodec.B64(sealedRequest), cancellationToken);

        var outgoing = await _settings.GetJsonAsync<List<OutgoingJoin>>(Keys.OutgoingJoins, cancellationToken) ?? [];
        outgoing.RemoveAll(o => o.Invite.InviteId == invite.InviteId);
        outgoing.Add(new OutgoingJoin(invite, _session.Now));
        await _settings.SetJsonAsync(Keys.OutgoingJoins, outgoing, cancellationToken);
        return SafetyCode.Compute(new DevicePublicKeys(invite.AdminSigningKey, invite.AdminAgreementKey), _session.DeviceKeys.Public, invite.JoinSecret);
    }

    /// <summary>Inviting side: reads join requests sent to this family's open remote invites.</summary>
    private async Task CheckRemoteJoinRequestsAsync(Family family, CancellationToken ct)
    {
        var invites = (await StoredInvitesAsync(family.Id, ct)).Where(i => i.Remote && !i.Used && i.ExpiresAt > _session.Now && i.JoinTopic is not null).ToList();
        if (invites.Count == 0)
        {
            return;
        }

        var relay = _relays.For(family.RelayServer);
        var pending = await PendingJoinsAsync(family.Id, ct);
        foreach (var invite in invites)
        {
            foreach (var message in await relay.FetchAsync(invite.JoinTopic!, null, ct))
            {
                if (!message.Text.StartsWith(JoinRequestPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                byte[]? opened;
                try
                {
                    opened = _session.DeviceKeys.OpenSealed(WireCodec.FromB64(message.Text[JoinRequestPrefix.Length..]), "join/" + invite.InviteId);
                }
                catch (FormatException)
                {
                    continue;
                }

                if (opened is null || FromJson<JoinRequest>(Encoding.UTF8.GetString(opened)) is not { } request || request.InviteId != invite.InviteId
                    || !CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(request.Proof), Convert.FromBase64String(Proof(invite.JoinSecret, request.Member)))
                    || pending.Any(p => p.Member.MemberId == request.Member.MemberId) || (family.Find(request.Member.MemberId) is { } known && !SameActiveMember(known, request.Member)))
                {
                    continue;
                }

                var code = SafetyCode.Compute(_session.DeviceKeys.Public, request.Member.Keys, invite.JoinSecret);
                pending.Add(new PendingJoin(invite.InviteId, request.Member, code, _session.Now));
                Tell(family.Id, $"{request.Member.DisplayName} wants to join {family.Name}. Compare the code {code} before approving.");
            }
        }

        await _settings.SetJsonAsync(Keys.PendingJoins(family.Id), pending, ct);
    }

    /// <summary>A member who restored an old backup may ask again to get the current key; nobody else can reuse their id.</summary>
    private static bool SameActiveMember(Member known, MemberCard card) =>
        known.IsActive && known.SigningPublicKey.AsSpan().SequenceEqual(card.Keys.Signing) && known.AgreementPublicKey.AsSpan().SequenceEqual(card.Keys.Agreement);

    public async Task<List<PendingJoin>> PendingJoinsAsync(string familyId, CancellationToken cancellationToken = default) =>
        await _settings.GetJsonAsync<List<PendingJoin>>(Keys.PendingJoins(familyId), cancellationToken) ?? [];

    /// <summary>The member who invited approves after comparing the safety code: the member is added and receives the family key.</summary>
    public async Task ApproveJoinAsync(string familyId, string memberId, CancellationToken cancellationToken = default)
    {
        var family = await RequireMemberFamilyAsync(familyId, cancellationToken);
        var pending = await PendingJoinsAsync(familyId, cancellationToken);
        var join = pending.FirstOrDefault(p => p.Member.MemberId == memberId) ?? throw new InvalidOperationException("No such join request.");
        var invite = (await StoredInvitesAsync(familyId, cancellationToken)).FirstOrDefault(i => i.InviteId == join.InviteId && !i.Used)
            ?? throw new InvalidOperationException("The invite was already used or has expired.");

        await AdmitAsync(family, join.Member, invite, cancellationToken);
        family = (await _families.GetAsync(familyId, cancellationToken))!;

        // Only the key and where to listen: the family record itself is too big for one relay message. It follows on
        // the family's topic (queued by AdmitAsync, sent below), as for an invite by QR code.
        var approval = new JoinApproval(family.Id, family.KeyEpoch, family.RelayTopic, Convert.ToBase64String(await CurrentKeyAsync(family, cancellationToken)));
        var box = RecipientBox.Seal(join.Member.Keys.Agreement, Encoding.UTF8.GetBytes(Json(approval)), "join-ok/" + invite.InviteId);
        await _relays.For(family.RelayServer).PublishAsync(invite.JoinTopic!, $"{JoinApprovedPrefix}{WireCodec.B64(box)}.{WireCodec.B64(_session.DeviceKeys.Sign(box))}", cancellationToken);

        pending.RemoveAll(p => p.Member.MemberId == memberId);
        await _settings.SetJsonAsync(Keys.PendingJoins(familyId), pending, cancellationToken);
        await FlushAsync(familyId, cancellationToken);
    }

    public async Task RejectJoinAsync(string familyId, string memberId, CancellationToken cancellationToken = default)
    {
        var family = await RequireMemberFamilyAsync(familyId, cancellationToken);
        var pending = await PendingJoinsAsync(familyId, cancellationToken);
        if (pending.FirstOrDefault(p => p.Member.MemberId == memberId) is not { } join)
        {
            return;
        }

        var invites = await StoredInvitesAsync(familyId, cancellationToken);
        if (invites.FirstOrDefault(i => i.InviteId == join.InviteId) is { JoinTopic: { } topic })
        {
            var signature = _session.DeviceKeys.Sign(Encoding.UTF8.GetBytes($"reject|{join.InviteId}|{memberId}"));
            await _relays.For(family.RelayServer).PublishAsync(topic, $"{JoinRejectedPrefix}{memberId}.{WireCodec.B64(signature)}", cancellationToken);
            await SetInvitesAsync(familyId, invites.Select(i => i.InviteId == join.InviteId ? i with { Used = true } : i).ToList(), cancellationToken);
        }

        pending.RemoveAll(p => p.Member.MemberId == memberId);
        await _settings.SetJsonAsync(Keys.PendingJoins(familyId), pending, cancellationToken);
    }

    /// <summary>Joiner side: looks for the admin's answer on each invite this phone used.</summary>
    public async Task<JoinOutcome> CheckJoinAsync(string inviteId, CancellationToken cancellationToken = default)
    {
        var outgoing = await _settings.GetJsonAsync<List<OutgoingJoin>>(Keys.OutgoingJoins, cancellationToken) ?? [];
        if (outgoing.FirstOrDefault(o => o.Invite.InviteId == inviteId) is not { } join)
        {
            return await _families.GetAsync(inviteId, cancellationToken) is null ? JoinOutcome.Expired : JoinOutcome.Joined;
        }

        var outcome = await CheckOneJoinAsync(join, cancellationToken);
        if (outcome != JoinOutcome.Waiting)
        {
            outgoing.RemoveAll(o => o.Invite.InviteId == inviteId);
            await _settings.SetJsonAsync(Keys.OutgoingJoins, outgoing, cancellationToken);
        }

        return outcome;
    }

    private async Task<int> CheckOutgoingJoinsAsync(CancellationToken ct)
    {
        var outgoing = await _settings.GetJsonAsync<List<OutgoingJoin>>(Keys.OutgoingJoins, ct) ?? [];
        var joined = 0;
        foreach (var join in outgoing.ToList())
        {
            if (await CheckJoinAsync(join.Invite.InviteId, ct) == JoinOutcome.Joined)
            {
                joined++;
            }
        }

        return joined;
    }

    private async Task<JoinOutcome> CheckOneJoinAsync(OutgoingJoin join, CancellationToken ct)
    {
        var invite = join.Invite;
        foreach (var message in await _relays.For(invite.RelayServer).FetchAsync(invite.JoinTopic, null, ct))
        {
            if (message.Text.StartsWith(JoinRejectedPrefix, StringComparison.Ordinal))
            {
                var parts = message.Text[JoinRejectedPrefix.Length..].Split('.');
                if (parts.Length == 2 && parts[0] == Me
                    && Signatures.Verify(invite.AdminSigningKey, Encoding.UTF8.GetBytes($"reject|{invite.InviteId}|{Me}"), WireCodec.FromB64(parts[1])))
                {
                    return JoinOutcome.Rejected;
                }

                continue;
            }

            if (!message.Text.StartsWith(JoinApprovedPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var body = message.Text[JoinApprovedPrefix.Length..].Split('.');
            if (body.Length != 2)
            {
                continue;
            }

            var box = WireCodec.FromB64(body[0]);
            if (!Signatures.Verify(invite.AdminSigningKey, box, WireCodec.FromB64(body[1]))
                || _session.DeviceKeys.OpenSealed(box, "join-ok/" + invite.InviteId) is not { } opened
                || FromJson<JoinApproval>(Encoding.UTF8.GetString(opened)) is not { } approval
                || approval.FamilyId != invite.FamilyId || approval.Topic is null || approval.Key is null)
            {
                continue;
            }

            var family = await EnterAsync(
                invite.FamilyId, invite.FamilyName, invite.RelayServer, approval.Topic, approval.Epoch, Convert.FromBase64String(approval.Key),
                invite.AdminMemberId, invite.AdminSigningKey, ct);
            await _travelerService.MyTravelerAsync(family.Id, ct);
            await _events.PublishAsync(new VaultChange(family.Id, RecordType.Family, family.Id, FromSync: true), ct);
            return JoinOutcome.Joined;
        }

        return _session.Now > invite.ExpiresAt + TimeSpan.FromDays(1) ? JoinOutcome.Expired : JoinOutcome.Waiting;
    }

    // ------------------------------------------------------------------ removal, rotation, leaving

    /// <summary>
    /// Any member removes another (C-039): new key + topic, sealed to each remaining member; the removed phone gets
    /// nothing new. Everyone else keeps everything: each phone has its own full copy, and only access changes here.
    /// Needs the relay: without a connection nothing changes and the error reaches the caller.
    /// </summary>
    public async Task RemoveMemberAsync(string familyId, string memberId, CancellationToken cancellationToken = default)
    {
        await SyncFamilyAsync(familyId, cancellationToken); // someone else may have just changed the list
        await _cycleGate.WaitAsync(cancellationToken);
        try
        {
            var family = await RequireMemberFamilyAsync(familyId, cancellationToken);
            if (memberId == Me)
            {
                throw new FamilyRuleException("Use “Leave this family” to remove yourself.");
            }

            if (family.IsActiveMember(memberId))
            {
                await KeepBaseAsync(family, cancellationToken);
                family.RemoveMember(memberId, Me, _session.Now);
                await RotateAsync(family, cancellationToken);
            }
        }
        finally
        {
            _cycleGate.Release();
        }
    }

    /// <summary>
    /// Key rotation: epoch+1 with a fresh random key and topic. The new key is sealed separately to every remaining
    /// member's device key and announced on the OLD topic (where everyone still listens); members switch over.
    /// The removed device can read the announcement's envelope but not the key inside it.
    /// Announced first and stored after, so a failed connection leaves the family as it was.
    /// </summary>
    private async Task RotateAsync(Family family, CancellationToken ct)
    {
        var oldTopic = family.RelayTopic;
        var oldEpoch = family.KeyEpoch;
        var oldKey = await CurrentKeyAsync(family, ct);

        // A try that failed halfway may still have reached the others: use the same key and topic again.
        var remaining = family.ActiveMembers.Select(m => m.MemberId).Order(StringComparer.Ordinal).ToList();
        var pending = await _settings.GetJsonAsync<PendingRotation>(Keys.PendingRotation(family.Id), ct);
        var again = pending?.Epoch == oldEpoch + 1 && pending.Members.SequenceEqual(remaining, StringComparer.Ordinal);
        family.RotateKeys(Me, again ? pending!.Topic : null);
        var newKey = (again ? await KeyAsync(family.Id, family.KeyEpoch, ct) : null) ?? AeadBox.NewKey();
        await SaveKeyAsync(family.Id, family.KeyEpoch, newKey, ct);
        await _settings.SetJsonAsync(Keys.PendingRotation(family.Id), new PendingRotation(family.KeyEpoch, family.RelayTopic, remaining), ct);
        _session.Stamp(family);
        var familyChange = SignedChange.Create(FamilyType, family.Id, family.Id, family.Version, Me, Json(family), _session.DeviceKeys);

        var sealedKeys = family.ActiveMembers
            .Where(m => m.MemberId != Me && m.AgreementPublicKey.Length > 0)
            .ToDictionary(m => m.MemberId, m => Convert.ToBase64String(RecipientBox.Seal(m.AgreementPublicKey, newKey, RekeyLabel(family.Id, family.KeyEpoch))));
        var relay = _relays.For(family.RelayServer);
        foreach (var announcement in await AnnouncementsAsync([.. sealedKeys]))
        {
            await relay.PublishAsync(oldTopic, announcement, ct);
        }

        await RememberOldTopicAsync(family.Id, oldTopic, ct);
        await _families.SaveAsync(family, ct);
        await _store.SaveChangeAsync(familyChange, ct);
        await _settings.SetAsync(Keys.PendingRotation(family.Id), null, ct);
        if (family.IsAdmin(Me))
        {
            await SetAcceptedAsync(family, ct);
        }

        await _events.PublishAsync(new VaultChange(family.Id, RecordType.Family, family.Id, FromSync: true), ct);

        // One message if it fits, otherwise the keys are spread over several (each phone waits for the one with its key).
        async Task<List<string>> AnnouncementsAsync(KeyValuePair<string, string>[] keys)
        {
            try
            {
                return [await EncodeAsync(family, Kinds.Rekey, new RekeyBody(family.KeyEpoch, family.RelayTopic, new(keys), familyChange), ct, oldEpoch, oldKey)];
            }
            catch (MessageTooLargeException) when (keys.Length > 1)
            {
                return [.. await AnnouncementsAsync(keys[..(keys.Length / 2)]), .. await AnnouncementsAsync(keys[(keys.Length / 2)..])];
            }
        }
    }

    /// <summary>
    /// A key change (or a catch-up) from any active member. If two people changed the key at the same moment there are
    /// two topics for one epoch; every phone picks the same one (the higher name), and whoever was on the other one
    /// sends its records again.
    /// </summary>
    private async Task HandleRekeyAsync(Cycle ctx, string topic, Member sender, RekeyBody rekey, CancellationToken ct)
    {
        if (rekey.ForRequest is not null)
        {
            ctx.AnsweredRequests.Add(rekey.ForRequest);
        }

        var local = ctx.Family;
        var change = rekey.Family;
        if (rekey.Epoch < local.KeyEpoch || change.Type != FamilyType || change.Author != sender.MemberId || !change.Verify(sender.SigningPublicKey)
            || FromJson<Family>(change.Payload) is not { } family || family.Id != local.Id || family.KeyEpoch != rekey.Epoch || family.RelayTopic != rekey.Topic)
        {
            return;
        }

        var newEpoch = rekey.Epoch > local.KeyEpoch;
        var otherTopic = !newEpoch && rekey.Topic != local.RelayTopic;
        if (!newEpoch && !otherTopic && !(rekey.CatchUp && change.VersionValue > local.Version))
        {
            return; // nothing new
        }

        if (family.Find(Me) is { IsActive: false })
        {
            await MarkRemovedAsync(family, ct); // no key for us: say so and stop syncing this family
            return;
        }

        var moves = newEpoch || (otherTopic && string.CompareOrdinal(rekey.Topic, local.RelayTopic) > 0);
        if (otherTopic && !moves)
        {
            return; // the others come to our topic
        }

        var before = await KeyAsync(local.Id, rekey.Epoch, ct);
        if (moves)
        {
            if (!rekey.Keys.TryGetValue(Me, out var sealedKey)
                || _session.DeviceKeys.OpenSealed(Convert.FromBase64String(sealedKey), RekeyLabel(local.Id, rekey.Epoch)) is not { } newKey)
            {
                return;
            }

            await SaveKeyAsync(local.Id, rekey.Epoch, newKey, ct);
        }

        _session.Versions.Observe(change.VersionValue);
        if (!await ApplyFamilyAsync(ctx, change, ct, rekeyed: moves, catchUp: rekey.CatchUp))
        {
            if (moves && before is not null)
            {
                await SaveKeyAsync(local.Id, rekey.Epoch, before, ct);
            }

            return;
        }

        await _store.SaveChangeAsync(change, ct);
        ctx.Received++;
        if (moves)
        {
            await RememberOldTopicAsync(local.Id, topic, ct);
            ctx.AskForState |= rekey.CatchUp || otherTopic;
            ctx.SendState |= otherTopic;
        }

        await _events.PublishAsync(new VaultChange(local.Id, RecordType.Family, local.Id, FromSync: true), ct);
    }

    /// <summary>
    /// Answers a phone that was away: the family as this phone knows it now and, if that phone still has an older key,
    /// the current key sealed to it alone, on the topic where it still listens. It trusts one member's word here because
    /// the changes in between may be gone or signed by people it never met; any member could make the same changes anyway.
    /// </summary>
    private async Task SendCatchUpAsync(Cycle ctx, string requestId, StateAsked asked, CancellationToken ct)
    {
        var family = ctx.Family;
        if (family.Find(asked.From) is not { IsActive: true, AgreementPublicKey.Length: > 0 } member
            || await KeyAsync(family.Id, asked.Epoch, ct) is not { } theirKey)
        {
            return;
        }

        var keys = new Dictionary<string, string>();
        if (asked.Epoch < family.KeyEpoch)
        {
            keys[member.MemberId] = Convert.ToBase64String(
                RecipientBox.Seal(member.AgreementPublicKey, await CurrentKeyAsync(family, ct), RekeyLabel(family.Id, family.KeyEpoch)));
        }

        var view = SignedChange.Create(FamilyType, family.Id, family.Id, family.Version, Me, Json(family), _session.DeviceKeys);
        var body = new RekeyBody(family.KeyEpoch, family.RelayTopic, keys, view, CatchUp: true, ForRequest: requestId);
        await ctx.Relay.PublishAsync(asked.Topic, await EncodeAsync(family, Kinds.Rekey, body, ct, asked.Epoch, theirKey), ct);
        ctx.Sent++;
    }

    /// <summary>Leaves a family: tells the others, then deletes this family's data and keys from this phone.</summary>
    public async Task LeaveFamilyAsync(string familyId, CancellationToken cancellationToken = default)
    {
        var family = await _families.GetAsync(familyId, cancellationToken) ?? throw new InvalidOperationException("Not a member.");
        if (Admitted(family) && family.ActiveMembers.Count() > 1 && !await IsRemovedAsync(familyId, cancellationToken))
        {
            family.RemoveMember(Me, Me, _session.Now); // throws if this is the last admin
            _session.Stamp(family);
            var change = SignedChange.Create(FamilyType, family.Id, family.Id, family.Version, Me, Json(family), _session.DeviceKeys);
            var ctx = new Cycle(family, _relays.For(family.RelayServer));
            await PublishAsync(ctx, Kinds.Changes, new ChangesBody([change]), cancellationToken);
        }

        await DeleteFamilyDataAsync(familyId, cancellationToken);
    }

    /// <summary>Removes everything about a family from this phone (after leaving or being removed).</summary>
    public async Task DeleteFamilyDataAsync(string familyId, CancellationToken cancellationToken = default)
    {
        await _families.DeleteEverythingAsync(familyId, cancellationToken);
        await _store.DeleteFamilyAsync(familyId, cancellationToken);
        _files.DeleteFamily(familyId);
        var incoming = Path.Combine(_incomingFolder, familyId);
        if (Directory.Exists(incoming))
        {
            Directory.Delete(incoming, recursive: true);
        }

        await _events.PublishAsync(new VaultChange(familyId, RecordType.Family, familyId, FromSync: true), cancellationToken);
    }

    // ------------------------------------------------------------------ helpers

    private async Task AdmitAsync(Family family, MemberCard card, StoredInvite invite, CancellationToken ct)
    {
        var keys = card.Keys;
        var added = family.AddMember(
            new Member
            {
                MemberId = card.MemberId,
                DisplayName = string.IsNullOrWhiteSpace(card.DisplayName) ? "Family member" : card.DisplayName.Trim(),
                SigningPublicKey = keys.Signing,
                AgreementPublicKey = keys.Agreement,
                JoinedAt = _session.Now,
            },
            Me);

        var invites = await StoredInvitesAsync(family.Id, ct);
        await SetInvitesAsync(family.Id, invites.Select(i => i.InviteId == invite.InviteId ? i with { Used = true } : i).ToList(), ct);
        if (!added)
        {
            return;
        }

        _session.Stamp(family);
        await _families.SaveAsync(family, ct);
        await _events.PublishAsync(new VaultChange(family.Id, RecordType.Family, family.Id), ct); // signs + queues the family record
        Tell(family.Id, $"{card.DisplayName} joined {family.Name}");
    }

    private async Task<Family> RequireMemberFamilyAsync(string familyId, CancellationToken ct)
    {
        var family = await _families.GetAsync(familyId, ct) ?? throw new InvalidOperationException("Not a member of this family.");
        return Admitted(family) && family.IsActiveMember(Me) && !await IsRemovedAsync(familyId, ct)
            ? family
            : throw new FamilyRuleException("Only a family member can do this.");
    }

    private Member MeAsMember() => new()
    {
        MemberId = Me,
        DisplayName = _session.DisplayName,
        SigningPublicKey = _session.DeviceKeys.Public.Signing,
        AgreementPublicKey = _session.DeviceKeys.Public.Agreement,
        JoinedAt = _session.Now,
    };

    private async Task<List<StoredInvite>> StoredInvitesAsync(string familyId, CancellationToken ct) =>
        await _settings.GetJsonAsync<List<StoredInvite>>(Keys.Invites(familyId), ct) ?? [];

    private async Task AddStoredInviteAsync(string familyId, StoredInvite invite, CancellationToken ct)
    {
        var invites = (await StoredInvitesAsync(familyId, ct)).Where(i => i.ExpiresAt > _session.Now - TimeSpan.FromDays(7)).ToList();
        invites.Add(invite);
        await SetInvitesAsync(familyId, invites, ct);
    }

    private Task SetInvitesAsync(string familyId, List<StoredInvite> invites, CancellationToken ct) => _settings.SetJsonAsync(Keys.Invites(familyId), invites, ct);

    private async Task RememberOldTopicAsync(string familyId, string topic, CancellationToken ct)
    {
        var old = await _settings.GetJsonAsync<List<OldTopic>>(Keys.OldTopics(familyId), ct) ?? [];
        old.RemoveAll(o => o.Topic == topic);
        old.Add(new OldTopic(topic, _session.Now + _options.OldTopicKeptFor));
        await _settings.SetJsonAsync(Keys.OldTopics(familyId), old, ct);
    }

    /// <summary>Proof of holding the invite secret, bound to the joiner's keys (HMAC-SHA256).</summary>
    private static string Proof(byte[] joinSecret, MemberCard card) =>
        Convert.ToBase64String(HMACSHA256.HashData(joinSecret, Encoding.UTF8.GetBytes($"{card.MemberId}|{card.SigningKey}|{card.AgreementKey}")));

    private static string RekeyLabel(string familyId, int epoch) => $"rekey/{familyId}/{epoch}";

    private sealed record JoinRequest(string InviteId, MemberCard Member, string Proof);

    private sealed record JoinApproval(string FamilyId, int Epoch, string Topic, string Key);
}
