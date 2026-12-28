using System.Text;
using TravelVault.Core.Backup;
using TravelVault.Core.Common;
using TravelVault.Core.Documents;
using TravelVault.Core.Families;
using TravelVault.Core.Security;
using TravelVault.Core.Vault;

namespace TravelVault.Core.Sync.Tests;

/// <summary>End-to-end sync between simulated phones (Mom = creator/admin, Dad, Grandpa).</summary>
public sealed class FamilySyncTests : IDisposable
{
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 11, 17, 9, 0, 0, TimeSpan.Zero));
    private readonly InMemoryRelay _relay;
    private readonly List<Phone> _phones = [];

    public FamilySyncTests() => _relay = new InMemoryRelay(_clock);

    private Phone NewPhone(string name, SyncOptions? options = null)
    {
        var phone = new Phone(name, _clock, _relay, options);
        _phones.Add(phone);
        return phone;
    }

    /// <summary>Mom creates the family; Dad joins in person (QR); both fully synced.</summary>
    private async Task<(Phone Mom, Phone Dad, Family Family)> FamilyOfTwoAsync(SyncOptions? options = null)
    {
        var mom = NewPhone("Mom", options);
        var dad = NewPhone("Dad", options);
        var family = await mom.Sync.CreateFamilyAsync("Sharma Family");
        await mom.SyncAsync();

        var qr = InviteCodec.Encode(await mom.Sync.CreateInPersonInviteAsync(family.Id));
        await dad.Sync.JoinInPersonAsync((InPersonInvite)InviteCodec.Decode(qr, _clock.UtcNow)!);
        await Rounds(mom, dad);
        return (mom, dad, family);
    }

    /// <summary>Lets every phone sync a few times, the way background sync would over half an hour.</summary>
    private static async Task Rounds(params Phone[] phones)
    {
        for (var i = 0; i < 3; i++)
        {
            foreach (var phone in phones)
            {
                await phone.SyncAsync();
            }
        }
    }

    [Fact]
    public async Task In_person_join_then_documents_and_files_reach_the_other_phone()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();

        var dadsFamily = (await dad.Families.GetAsync(family.Id))!;
        Assert.True(FamilySync.Admitted(dadsFamily));
        Assert.Equal(2, dadsFamily.ActiveMembers.Count());
        Assert.Contains("Dad joined Sharma Family", mom.Notices);

        var ticket = await mom.ImportAsync(family.Id, "flight-eticket-domestic.txt");
        await Rounds(mom, dad);

        var received = await dad.DocumentService.GetAsync(ticket.Id);
        Assert.NotNull(received);
        Assert.Equal("X7KQ2P", received!.Pnr);
        var file = await dad.DocumentService.OpenFileAsync(ticket.Id);
        Assert.Equal(FileAvailability.Present, file.Availability);
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine("samples", "flight-eticket-domestic.txt")), file.Content);
        Assert.Single(await dad.Search.SearchAsync(family.Id, "priya"));
        Assert.Empty(mom.Failures.Concat(dad.Failures));
    }

    [Fact]
    public async Task Edits_flow_back_and_the_newer_version_wins()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var ticket = await mom.ImportAsync(family.Id, "train-europe.txt");
        await Rounds(mom, dad);

        var onDad = (await dad.DocumentService.GetAsync(ticket.Id))!;
        onDad.Title = "Paris with the kids";
        await dad.DocumentService.UpdateAsync(onDad, [TravelDocument.Fields.Title]);
        await Rounds(dad, mom);

        Assert.Equal("Paris with the kids", (await mom.DocumentService.GetAsync(ticket.Id))!.Title);

        await mom.DocumentService.DeleteAsync(ticket.Id);
        await Rounds(mom, dad);
        Assert.True((await dad.DocumentService.GetAsync(ticket.Id))!.IsDeleted);
    }

    [Fact]
    public async Task Remote_invite_needs_approval_and_both_phones_show_the_same_safety_code()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        await mom.ImportAsync(family.Id, "hotel-booking.txt");
        await Rounds(mom, dad);

        var grandpa = NewPhone("Grandpa");
        var text = InviteCodec.ShareText(await mom.Sync.CreateRemoteInviteAsync(family.Id));
        var invite = (RemoteInvite)InviteCodec.Decode(text, _clock.UtcNow)!;
        var grandpasCode = await grandpa.Sync.RequestRemoteJoinAsync(invite);

        await grandpa.SyncAsync();
        Assert.Equal(JoinOutcome.Waiting, await grandpa.Sync.CheckJoinAsync(invite.InviteId));
        Assert.Null(await grandpa.Families.GetAsync(family.Id)); // nothing without approval

        await mom.SyncAsync();
        var pending = Assert.Single(await mom.Sync.PendingJoinsAsync(family.Id));
        Assert.Equal(grandpasCode, pending.SafetyCode);
        Assert.Equal("Grandpa", pending.Member.DisplayName);

        await mom.Sync.ApproveJoinAsync(family.Id, pending.Member.MemberId);
        await Rounds(grandpa, mom, dad, grandpa);

        Assert.Contains("You joined Sharma Family", grandpa.Notices);
        Assert.Single(await grandpa.DocumentService.ListAsync(family.Id), d => d.Type == DocumentType.Hotel);
        Assert.Equal(3, (await dad.Families.GetAsync(family.Id))!.ActiveMembers.Count());
    }

    [Fact]
    public async Task A_rejected_or_tampered_remote_join_gets_nothing()
    {
        var (mom, _, family) = await FamilyOfTwoAsync();
        var stranger = NewPhone("Stranger");
        var invite = await mom.Sync.CreateRemoteInviteAsync(family.Id);

        // Someone who saw the text tries with a changed secret: the admin's phone ignores the request.
        var forged = invite with { JoinSecret = InviteCodec.NewJoinSecret() };
        await stranger.Sync.RequestRemoteJoinAsync(forged);
        await mom.SyncAsync();
        Assert.Empty(await mom.Sync.PendingJoinsAsync(family.Id));

        await stranger.Sync.RequestRemoteJoinAsync(invite);
        await mom.SyncAsync();
        var pending = Assert.Single(await mom.Sync.PendingJoinsAsync(family.Id));
        await mom.Sync.RejectJoinAsync(family.Id, pending.Member.MemberId);
        Assert.Equal(JoinOutcome.Rejected, await stranger.Sync.CheckJoinAsync(invite.InviteId));
        Assert.Null(await stranger.Families.GetAsync(family.Id));
    }

    [Fact]
    public async Task Removing_a_member_rotates_keys_and_the_removed_phone_gets_nothing_new()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var grandpa = NewPhone("Grandpa");
        await grandpa.Sync.JoinInPersonAsync(await mom.Sync.CreateInPersonInviteAsync(family.Id));
        await Rounds(grandpa, mom, dad, grandpa);

        await mom.Sync.RemoveMemberAsync(family.Id, dad.Id);
        await Rounds(mom, dad, grandpa);

        Assert.True(await dad.Sync.IsRemovedAsync(family.Id));
        Assert.Contains(dad.Notices, n => n.StartsWith("You were removed", StringComparison.Ordinal));
        var grandpasFamily = (await grandpa.Families.GetAsync(family.Id))!;
        Assert.Equal(2, grandpasFamily.KeyEpoch);
        Assert.NotEqual(family.RelayTopic, grandpasFamily.RelayTopic);

        var secret = await mom.ImportAsync(family.Id, "visa-evisa.txt");
        await Rounds(mom, dad, grandpa);
        Assert.NotNull(await grandpa.DocumentService.GetAsync(secret.Id));
        Assert.Null(await dad.DocumentService.GetAsync(secret.Id));
    }

    private async Task<(Phone Mom, Phone Dad, Phone Grandpa, Family Family)> FamilyOfThreeAsync()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var grandpa = NewPhone("Grandpa");
        await grandpa.Sync.JoinInPersonAsync(await mom.Sync.CreateInPersonInviteAsync(family.Id));
        await Rounds(grandpa, mom, dad, grandpa);
        return (mom, dad, grandpa, family);
    }

    [Fact]
    public async Task When_the_only_admin_is_lost_the_others_choose_a_new_one_who_can_invite_them_back()
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        var ticket = await mom.ImportAsync(family.Id, "hotel-booking.txt");
        await Rounds(mom, dad, grandpa);
        _clock.Advance(TimeSpan.FromDays(3)); // Mom's app is gone: she never syncs again

        await dad.Sync.RequestAdminAsync(family.Id);
        await Rounds(dad, grandpa);
        Assert.False((await dad.Families.GetAsync(family.Id))!.IsAdmin(dad.Id)); // asking alone isn't enough
        var request = Assert.Single(await grandpa.Sync.AdminRequestsAsync(family.Id));
        Assert.Equal((dad.Id, 1, 2, false), (request.CandidateId, request.Approvals, request.Needed, request.ApprovedByMe));

        await grandpa.Sync.ApproveAdminAsync(family.Id, dad.Id);
        await Rounds(dad, grandpa);
        Assert.True((await dad.Families.GetAsync(family.Id))!.IsAdmin(dad.Id));
        Assert.True((await grandpa.Families.GetAsync(family.Id))!.IsAdmin(dad.Id));
        Assert.Empty(await grandpa.Sync.AdminRequestsAsync(family.Id));

        // Mom reinstalled: a new identity, invited back, made admin; the lost one is removed.
        var newMom = NewPhone("Mom");
        await newMom.Sync.JoinInPersonAsync(await dad.Sync.CreateInPersonInviteAsync(family.Id));
        await Rounds(newMom, dad, grandpa);
        var dads = (await dad.Families.GetAsync(family.Id))!;
        dads.SetRole(newMom.Id, MemberRole.Admin, dad.Id);
        dad.Session.Stamp(dads);
        await dad.Families.SaveAsync(dads);
        await dad.Events.PublishAsync(new VaultChange(family.Id, RecordType.Family, family.Id));
        await Rounds(dad, newMom, grandpa);
        await dad.Sync.RemoveMemberAsync(family.Id, mom.Id);
        await Rounds(dad, newMom, grandpa);

        Assert.True((await newMom.Families.GetAsync(family.Id))!.IsAdmin(newMom.Id));
        Assert.False((await grandpa.Families.GetAsync(family.Id))!.IsActiveMember(mom.Id));
        Assert.NotNull(await newMom.DocumentService.GetAsync(ticket.Id));
        Assert.Equal(FileAvailability.Present, (await newMom.DocumentService.OpenFileAsync(ticket.Id)).Availability);
        Assert.NotNull(await newMom.Sync.CreateRemoteInviteAsync(family.Id));
        Assert.Empty(dad.Failures.Concat(grandpa.Failures).Concat(newMom.Failures));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_member_can_invite_without_any_admin_around(bool inPerson)
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        var ticket = await mom.ImportAsync(family.Id, "hotel-booking.txt");
        await Rounds(mom, dad, grandpa);
        _clock.Advance(TimeSpan.FromDays(3)); // Mom's app is gone

        var newMom = NewPhone("Mom");
        if (inPerson)
        {
            await newMom.Sync.JoinInPersonAsync(await dad.Sync.CreateInPersonInviteAsync(family.Id));
        }
        else
        {
            var invite = await dad.Sync.CreateRemoteInviteAsync(family.Id);
            var code = await newMom.Sync.RequestRemoteJoinAsync(invite);
            await dad.SyncAsync();
            var pending = Assert.Single(await dad.Sync.PendingJoinsAsync(family.Id));
            Assert.Equal(code, pending.SafetyCode);
            await dad.Sync.ApproveJoinAsync(family.Id, pending.Member.MemberId);
        }

        await Rounds(newMom, dad, grandpa);
        Assert.NotNull(await newMom.DocumentService.GetAsync(ticket.Id));
        Assert.True((await grandpa.Families.GetAsync(family.Id))!.IsActiveMember(newMom.Id));

        // Her tickets reach everyone, and she can't vote herself in.
        var hers = await newMom.ImportAsync(family.Id, "bus-ticket.txt");
        await Rounds(newMom, dad, grandpa);
        Assert.NotNull(await grandpa.DocumentService.GetAsync(hers.Id));
        Assert.Null(await newMom.Sync.VotesNeededAsync(family.Id));

        // The two members left choose an admin, who makes her admin again and removes the lost phone.
        await dad.Sync.RequestAdminAsync(family.Id);
        await Rounds(dad, grandpa, newMom);
        await grandpa.Sync.ApproveAdminAsync(family.Id, dad.Id);
        await Rounds(grandpa, dad, newMom);
        Assert.All(new[] { dad, grandpa, newMom }, p => Assert.True(p.Families.GetAsync(family.Id).Result!.IsAdmin(dad.Id), p.Name));
        await dad.Sync.RemoveMemberAsync(family.Id, mom.Id);
        await Rounds(dad, grandpa, newMom);
        Assert.Equal(2, (await newMom.Families.GetAsync(family.Id))!.KeyEpoch);
        Assert.Empty(dad.Failures.Concat(grandpa.Failures).Concat(newMom.Failures));
    }

    [Fact]
    public async Task Two_members_inviting_at_the_same_moment_keep_both_people()
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        var aunt = NewPhone("Aunt");
        var uncle = NewPhone("Uncle");
        await aunt.Sync.JoinInPersonAsync(await dad.Sync.CreateInPersonInviteAsync(family.Id));
        await uncle.Sync.JoinInPersonAsync(await grandpa.Sync.CreateInPersonInviteAsync(family.Id));

        // Both fetch before either has published the new list.
        await Task.WhenAll(dad.SyncAsync(), grandpa.SyncAsync());
        await Rounds(mom, dad, grandpa, aunt, uncle);
        await Rounds(mom, dad, grandpa, aunt, uncle);

        foreach (var phone in new[] { mom, dad, grandpa, aunt, uncle })
        {
            Assert.Equal(5, (await phone.Families.GetAsync(family.Id))!.ActiveMembers.Count());
        }
    }

    [Fact]
    public async Task A_phone_that_missed_the_admins_last_change_still_accepts_a_members_invite()
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        var renamed = (await mom.Families.GetAsync(family.Id))!;
        renamed.Rename("Sharmas", mom.Id);
        mom.Session.Stamp(renamed);
        await mom.Families.SaveAsync(renamed);
        await mom.Events.PublishAsync(new VaultChange(family.Id, RecordType.Family, family.Id));
        await Rounds(mom, dad);
        _clock.Advance(TimeSpan.FromDays(2)); // Grandpa's phone was off; Mom's is gone

        var aunt = NewPhone("Aunt");
        await aunt.Sync.JoinInPersonAsync(await dad.Sync.CreateInPersonInviteAsync(family.Id));
        await Rounds(aunt, dad, grandpa);

        var grandpas = (await grandpa.Families.GetAsync(family.Id))!;
        Assert.Equal("Sharmas", grandpas.Name);
        Assert.True(grandpas.IsActiveMember(aunt.Id));
    }

    [Fact]
    public async Task Inviting_a_second_phone_does_not_win_the_vote()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var tablet = NewPhone("Tablet");
        await tablet.Sync.JoinInPersonAsync(await dad.Sync.CreateInPersonInviteAsync(family.Id));
        await Rounds(tablet, dad, mom);

        Assert.Null(await dad.Sync.VotesNeededAsync(family.Id));
        await Assert.ThrowsAsync<FamilyRuleException>(() => dad.Sync.RequestAdminAsync(family.Id));
        await Assert.ThrowsAsync<FamilyRuleException>(() => tablet.Sync.RequestAdminAsync(family.Id));
    }

    private async Task<Phone> RestoreAsync(string name, byte[] backup)
    {
        using var opened = await BackupFormat.OpenAsync(new MemoryStream(backup), "correct horse");
        var phone = new Phone(name, _clock, _relay, null, opened.Manifest);
        _phones.Add(phone);
        await phone.Backup.ImportAsync(opened);
        return phone;
    }

    [Fact]
    public async Task A_restored_phone_is_the_same_admin_with_its_private_documents_and_keeps_syncing()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var passport = await mom.ImportAsync(family.Id, "passport-mrz.txt");
        await mom.DocumentService.SetVisibilityAsync(passport.Id, Visibility.Private);
        await Rounds(mom, dad);
        _relay.Offline = true;
        var unsent = await mom.ImportAsync(family.Id, "train-europe.txt"); // not delivered yet when the backup is made
        var backup = await mom.BackUpAsync("correct horse");
        _relay.Offline = false;

        for (var time = 1; time <= 2; time++) // the same backup can be used again later
        {
            _clock.Advance(TimeSpan.FromDays(1));
            var again = await RestoreAsync("Mom", backup);
            await Rounds(again, dad);
            Assert.True((await again.Families.GetAsync(family.Id))!.IsAdmin(again.Id));
            Assert.NotNull((await again.DocumentService.GetAsync(passport.Id))!.Identity);
            Assert.NotNull(await dad.DocumentService.GetAsync(unsent.Id));

            var ticket = await again.ImportAsync(family.Id, time == 1 ? "bus-ticket.txt" : "event-ticket.txt");
            await Rounds(again, dad);
            Assert.NotNull(await dad.DocumentService.GetAsync(ticket.Id)); // not mistaken for a replay
            Assert.Empty(again.Failures);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_backup_older_than_the_family_key_catches_up_with_an_invite(bool inPerson)
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        var backup = await grandpa.BackUpAsync("correct horse");
        await mom.Sync.RemoveMemberAsync(family.Id, dad.Id); // new key and topic
        await mom.SyncAsync();
        var ticket = await mom.ImportAsync(family.Id, "hotel-booking.txt");
        await mom.SyncAsync();
        _clock.Advance(TimeSpan.FromDays(70)); // so long ago that nobody listens on the old topic any more

        var restored = await RestoreAsync("Grandpa", backup);
        await Rounds(restored, mom);
        Assert.Null(await restored.DocumentService.GetAsync(ticket.Id));

        if (inPerson)
        {
            await restored.Sync.JoinInPersonAsync(await mom.Sync.CreateInPersonInviteAsync(family.Id));
        }
        else
        {
            var invite = await mom.Sync.CreateRemoteInviteAsync(family.Id);
            await restored.Sync.RequestRemoteJoinAsync(invite);
            await mom.SyncAsync();
            await mom.Sync.ApproveJoinAsync(family.Id, Assert.Single(await mom.Sync.PendingJoinsAsync(family.Id)).Member.MemberId);
        }

        await Rounds(restored, mom);
        await Rounds(restored, mom);
        Assert.NotNull(await restored.DocumentService.GetAsync(ticket.Id));
        Assert.False((await restored.Families.GetAsync(family.Id))!.IsActiveMember(dad.Id));
        Assert.Equal(2, (await mom.Families.GetAsync(family.Id))!.ActiveMembers.Count());
    }

    [Fact]
    public async Task Any_member_can_rename_the_family_but_not_choose_admins()
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        async Task PublishAsync(Phone phone, Action<Family> change)
        {
            var mine = (await phone.Families.GetAsync(family.Id))!;
            change(mine);
            phone.Session.Stamp(mine);
            await phone.Families.SaveAsync(mine);
            await phone.Events.PublishAsync(new VaultChange(family.Id, RecordType.Family, family.Id));
            await Rounds(phone, mom, grandpa);
        }

        await PublishAsync(dad, f => f.Rename("Our family", dad.Id));
        Assert.Equal("Our family", (await mom.Families.GetAsync(family.Id))!.Name);
        Assert.Equal("Our family", (await grandpa.Families.GetAsync(family.Id))!.Name);

        // A modified app that slips a new admin into a rename: refused as a whole.
        await PublishAsync(dad, f =>
        {
            f.Name = "Hijacked";
            f.Find(grandpa.Id)!.Role = MemberRole.Admin;
        });
        Assert.Equal("Our family", (await mom.Families.GetAsync(family.Id))!.Name);
        Assert.False((await mom.Families.GetAsync(family.Id))!.IsAdmin(grandpa.Id));
    }

    [Fact]
    public async Task Removing_the_only_admin_costs_nobody_else_any_data()
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        var ticket = await mom.ImportAsync(family.Id, "hotel-booking.txt");
        await Rounds(mom, dad, grandpa);

        await dad.Sync.RemoveMemberAsync(family.Id, mom.Id);
        await Rounds(dad, grandpa, mom);

        foreach (var phone in new[] { dad, grandpa })
        {
            var now = (await phone.Families.GetAsync(family.Id))!;
            Assert.Equal((2, 2, true), (now.KeyEpoch, now.ActiveMembers.Count(), now.IsAdmin(dad.Id)));
            Assert.False((await phone.DocumentService.GetAsync(ticket.Id))!.IsDeleted);
            Assert.Equal(FileAvailability.Present, (await phone.DocumentService.OpenFileAsync(ticket.Id)).Availability);
        }

        Assert.True(await mom.Sync.IsRemovedAsync(family.Id)); // she gets nothing new but keeps what she had
        Assert.NotNull(await mom.DocumentService.GetAsync(ticket.Id));
        Assert.Contains("Dad removed Mom from Sharma Family", grandpa.Notices);

        // The family goes on: tickets sync, and Mom's new phone gets her old ticket back.
        _clock.Advance(TimeSpan.FromDays(1));
        var bus = await grandpa.ImportAsync(family.Id, "bus-ticket.txt");
        var newMom = NewPhone("Mom");
        await newMom.Sync.JoinInPersonAsync(await grandpa.Sync.CreateInPersonInviteAsync(family.Id));
        await Rounds(newMom, grandpa, dad);
        await Rounds(newMom, grandpa, dad);
        Assert.NotNull(await dad.DocumentService.GetAsync(bus.Id));
        Assert.Null(await mom.DocumentService.GetAsync(bus.Id));
        Assert.Equal(FileAvailability.Present, (await newMom.DocumentService.OpenFileAsync(ticket.Id)).Availability);
        Assert.Empty(dad.Failures.Concat(grandpa.Failures).Concat(newMom.Failures));
    }

    [Fact]
    public async Task A_member_removes_an_ordinary_member_and_stays_a_member()
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        await dad.Sync.RemoveMemberAsync(family.Id, grandpa.Id);
        await Rounds(dad, mom, grandpa);
        var moms = (await mom.Families.GetAsync(family.Id))!;
        Assert.Equal((2, false, false, true), (moms.KeyEpoch, moms.IsActiveMember(grandpa.Id), moms.IsAdmin(dad.Id), moms.IsAdmin(mom.Id)));
        Assert.True(await grandpa.Sync.IsRemovedAsync(family.Id));

        var ticket = await mom.ImportAsync(family.Id, "bus-ticket.txt");
        await Rounds(mom, dad, grandpa);
        Assert.NotNull(await dad.DocumentService.GetAsync(ticket.Id));
        Assert.Null(await grandpa.DocumentService.GetAsync(ticket.Id));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    public async Task A_phone_that_was_off_during_removals_catches_up_by_itself(int days)
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        await dad.Sync.RemoveMemberAsync(family.Id, mom.Id); // Grandpa's phone is off from here
        await dad.SyncAsync();
        var aunt = NewPhone("Aunt");
        await aunt.Sync.JoinInPersonAsync(await dad.Sync.CreateInPersonInviteAsync(family.Id));
        await Rounds(aunt, dad);
        var hers = await aunt.ImportAsync(family.Id, "bus-ticket.txt");
        await Rounds(aunt, dad);
        var cousin = NewPhone("Cousin");
        await cousin.Sync.JoinInPersonAsync(await dad.Sync.CreateInPersonInviteAsync(family.Id));
        await Rounds(cousin, dad, aunt);
        await aunt.Sync.RemoveMemberAsync(family.Id, cousin.Id); // a second key change, by someone Grandpa never met
        await Rounds(aunt, dad);
        _clock.Advance(TimeSpan.FromDays(days));

        var his = await grandpa.ImportAsync(family.Id, "event-ticket.txt"); // added before he is back in touch
        await Rounds(grandpa, dad, aunt);
        await Rounds(grandpa, dad, aunt);

        var grandpas = (await grandpa.Families.GetAsync(family.Id))!;
        Assert.Equal(3, grandpas.KeyEpoch);
        Assert.Equal(new[] { aunt.Id, dad.Id, grandpa.Id }.Order(), grandpas.ActiveMembers.Select(m => m.MemberId).Order());
        Assert.NotNull(await grandpa.DocumentService.GetAsync(hers.Id));
        Assert.NotNull(await aunt.DocumentService.GetAsync(his.Id));
        Assert.Empty(grandpa.Failures.Concat(dad.Failures).Concat(aunt.Failures));
    }

    [Fact]
    public async Task A_phone_nobody_answered_keeps_asking()
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        await dad.Sync.RemoveMemberAsync(family.Id, mom.Id);
        _clock.Advance(TimeSpan.FromDays(1));
        for (var hours = 0; hours < 48; hours += 6) // Grandpa is on, Dad is off
        {
            await grandpa.SyncAsync();
            _clock.Advance(TimeSpan.FromHours(6));
        }

        await Rounds(dad, grandpa);
        await Rounds(dad, grandpa);
        Assert.Equal(2, (await grandpa.Families.GetAsync(family.Id))!.KeyEpoch);
    }

    [Fact]
    public async Task Two_removals_at_the_same_moment_end_in_one_family()
    {
        for (var attempt = 0; attempt < 4; attempt++) // which key wins is random
        {
            var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
            var phones = new List<Phone> { mom, dad, grandpa };
            foreach (var name in new[] { "Aunt", "Uncle" })
            {
                var phone = NewPhone(name);
                await phone.Sync.JoinInPersonAsync(await mom.Sync.CreateInPersonInviteAsync(family.Id));
                phones.Add(phone);
                await Rounds([.. phones]);
            }

            var (aunt, uncle) = (phones[3], phones[4]);
            _relay.Delayed = true;
            await dad.Sync.RemoveMemberAsync(family.Id, mom.Id);
            await grandpa.Sync.RemoveMemberAsync(family.Id, uncle.Id);
            _relay.Delayed = false;
            var fromDad = await dad.ImportAsync(family.Id, "bus-ticket.txt");
            var fromGrandpa = await grandpa.ImportAsync(family.Id, "event-ticket.txt");
            await Rounds(dad, grandpa, aunt, mom, uncle);
            await Rounds(dad, grandpa, aunt, mom, uncle);

            var states = new List<(int, string)>();
            foreach (var phone in new[] { dad, grandpa, aunt })
            {
                var f = (await phone.Families.GetAsync(family.Id))!;
                states.Add((f.KeyEpoch, f.RelayTopic));
                Assert.False(f.IsActiveMember(mom.Id));
                Assert.False(f.IsActiveMember(uncle.Id));
                Assert.Contains(f.ActiveMembers, m => m.Role == MemberRole.Admin);
                Assert.NotNull(await phone.DocumentService.GetAsync(fromDad.Id));
                Assert.NotNull(await phone.DocumentService.GetAsync(fromGrandpa.Id));
            }

            Assert.Single(states.Distinct());
            Assert.True(states[0].Item1 >= 3); // the winning key had been given to one of the removed people
        }
    }

    [Fact]
    public async Task Others_hear_about_a_new_ticket_once_and_only_when_its_file_is_there()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        var ticket = await mom.ImportAsync(family.Id, "bus-ticket.txt");
        await mom.SyncAsync();
        _clock.Advance(TimeSpan.FromHours(4)); // the file has expired on the relay, the details haven't
        await dad.SyncAsync();
        Assert.NotNull(await dad.DocumentService.GetAsync(ticket.Id));
        Assert.Empty(dad.Added);

        await mom.SyncAsync(); // sends the file again
        await dad.SyncAsync();
        Assert.Equal([$"Mom: {ticket.Id}"], dad.Added);
        Assert.Equal(FileAvailability.Present, (await dad.DocumentService.OpenFileAsync(ticket.Id)).Availability);

        var edited = (await dad.DocumentService.GetAsync(ticket.Id))!;
        edited.Title = "Bus home";
        await dad.DocumentService.UpdateAsync(edited, [TravelDocument.Fields.Title]);
        await Rounds(dad, mom);
        Assert.Single(dad.Added); // an edit isn't news
        Assert.Empty(mom.Added);  // nor is her own ticket
    }

    [Fact]
    public async Task A_new_ticket_is_announced_without_its_file_if_the_sender_stays_offline()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        var ticket = await mom.ImportAsync(family.Id, "bus-ticket.txt");
        await mom.SyncAsync();
        _clock.Advance(TimeSpan.FromHours(4));
        await dad.SyncAsync();
        Assert.Empty(dad.Added);
        _clock.Advance(TimeSpan.FromMinutes(61));
        await dad.SyncAsync();
        Assert.Equal([$"Mom: {ticket.Id}"], dad.Added);
    }

    [Fact]
    public async Task Someone_who_just_joined_is_not_told_about_every_old_ticket()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var old = await mom.ImportAsync(family.Id, "hotel-booking.txt");
        await Rounds(mom, dad);
        _clock.Advance(TimeSpan.FromHours(1));
        var aunt = NewPhone("Aunt");
        await aunt.Sync.JoinInPersonAsync(await mom.Sync.CreateInPersonInviteAsync(family.Id));
        await Rounds(aunt, mom, dad);
        await Rounds(aunt, mom, dad);
        Assert.NotNull(await aunt.DocumentService.GetAsync(old.Id));
        Assert.Empty(aunt.Added);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    public async Task Removing_works_in_a_large_family(int size)
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var phones = new List<Phone> { mom, dad };
        for (var i = 3; i <= size; i++)
        {
            var phone = NewPhone($"Family member {i}");
            await phone.Sync.JoinInPersonAsync(await mom.Sync.CreateInPersonInviteAsync(family.Id));
            phones.Add(phone);
            await Rounds(phone, mom);
        }

        await dad.SyncAsync();
        Assert.Empty(phones.SelectMany(p => p.Failures).Select(f => f.Message));
        await dad.Sync.RemoveMemberAsync(family.Id, phones[^1].Id);
        foreach (var phone in phones[..^1])
        {
            await phone.SyncAsync();
            Assert.Equal(2, (await phone.Families.GetAsync(family.Id))!.KeyEpoch);
        }

        await phones[^1].SyncAsync();
        Assert.True(await phones[^1].Sync.IsRemovedAsync(family.Id));
        Assert.Empty(phones.SelectMany(p => p.Failures).Select(f => f.Message));
    }

    [Fact]
    public async Task Two_messages_the_relay_returns_in_the_wrong_order_are_both_applied()
    {
        // ntfy.sh can return two messages sent in the same second in either order (seen with Family Lists).
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var bus = await mom.ImportAsync(family.Id, "bus-ticket.txt");
        await Rounds(mom, dad);
        async Task RenameAsync(string name)
        {
            var mine = (await mom.DocumentService.GetAsync(bus.Id))!;
            mine.Title = name;
            await mom.DocumentService.UpdateAsync(mine, [TravelDocument.Fields.Title]);
            await mom.Sync.FlushAsync(family.Id);
        }

        await RenameAsync("Bus home");
        await mom.Travelers.CreateAsync(family.Id, "Grandma");
        await mom.Sync.FlushAsync(family.Id);
        _relay.SwapLastTwo(family.RelayTopic);
        await dad.SyncAsync();
        Assert.Equal("Bus home", (await dad.DocumentService.GetAsync(bus.Id))!.Title);
        Assert.Empty(dad.Failures);
    }

    [Fact]
    public async Task Removing_someone_without_internet_changes_nothing()
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        _relay.Offline = true;
        await Assert.ThrowsAnyAsync<Exception>(() => dad.Sync.RemoveMemberAsync(family.Id, grandpa.Id));
        var dads = (await dad.Families.GetAsync(family.Id))!;
        Assert.Equal((1, true), (dads.KeyEpoch, dads.IsActiveMember(grandpa.Id)));

        _relay.Offline = false;
        await dad.Sync.RemoveMemberAsync(family.Id, grandpa.Id);
        await Rounds(dad, mom, grandpa);
        Assert.Equal(2, (await mom.Families.GetAsync(family.Id))!.KeyEpoch);
        Assert.True(await grandpa.Sync.IsRemovedAsync(family.Id));
    }

    [Fact]
    public async Task One_member_cannot_make_themselves_admin()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        await Assert.ThrowsAsync<FamilyRuleException>(() => dad.Sync.RequestAdminAsync(family.Id));

        // A modified app that simply claims it: refused by everyone else.
        var forged = (await dad.Families.GetAsync(family.Id))!;
        forged.Find(dad.Id)!.Role = MemberRole.Admin;
        dad.Session.Stamp(forged);
        await dad.Families.SaveAsync(forged);
        await dad.Events.PublishAsync(new VaultChange(family.Id, RecordType.Family, family.Id));
        await Rounds(dad, mom);
        Assert.False((await mom.Families.GetAsync(family.Id))!.IsAdmin(dad.Id));
    }

    [Fact]
    public async Task Votes_do_not_count_after_the_admins_or_the_key_changed()
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        await dad.Sync.RequestAdminAsync(family.Id);
        await Rounds(dad, grandpa, mom);
        Assert.Contains(mom.Notices, n => n.StartsWith("Dad asks to become admin", StringComparison.Ordinal));

        var aunt = NewPhone("Aunt");
        await aunt.Sync.JoinInPersonAsync(await mom.Sync.CreateInPersonInviteAsync(family.Id));
        await Rounds(aunt, mom, dad, grandpa);
        await mom.Sync.RemoveMemberAsync(family.Id, aunt.Id); // new key epoch
        await Rounds(mom, dad, grandpa);

        Assert.Empty(await grandpa.Sync.AdminRequestsAsync(family.Id));
        await Assert.ThrowsAsync<FamilyRuleException>(() => grandpa.Sync.ApproveAdminAsync(family.Id, dad.Id));
    }

    [Fact]
    public async Task A_phone_that_was_away_during_the_vote_accepts_the_new_admin()
    {
        var (mom, dad, grandpa, family) = await FamilyOfThreeAsync();
        var aunt = NewPhone("Aunt");
        await aunt.Sync.JoinInPersonAsync(await mom.Sync.CreateInPersonInviteAsync(family.Id));
        await Rounds(aunt, mom, dad, grandpa);

        await dad.Sync.RequestAdminAsync(family.Id);
        await Rounds(dad, grandpa);
        await grandpa.Sync.ApproveAdminAsync(family.Id, dad.Id);
        await Rounds(dad, grandpa);
        _clock.Advance(TimeSpan.FromDays(2)); // the relay has forgotten the votes
        await Rounds(aunt, dad, grandpa);

        Assert.True((await aunt.Families.GetAsync(family.Id))!.IsAdmin(dad.Id));
    }

    [Fact]
    public async Task A_phone_away_longer_than_the_relay_keeps_messages_catches_up_from_family()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var ticket = await mom.ImportAsync(family.Id, "bus-ticket.txt");
        await mom.SyncAsync();

        _clock.Advance(TimeSpan.FromDays(2)); // Dad's phone was off; the relay has forgotten everything

        await dad.SyncAsync();  // "I was away" → state request
        await mom.SyncAsync();  // answers with everything it holds
        await dad.SyncAsync();  // gets the document, asks for the file
        await mom.SyncAsync();  // sends the file
        await dad.SyncAsync();  // receives the file

        Assert.NotNull(await dad.DocumentService.GetAsync(ticket.Id));
        Assert.Equal(FileAvailability.Present, (await dad.DocumentService.OpenFileAsync(ticket.Id)).Availability);
    }

    [Fact]
    public async Task Private_documents_never_leave_the_phone_and_withdrawing_one_removes_family_copies()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var shared = await mom.ImportAsync(family.Id, "event-ticket.txt");
        await Rounds(mom, dad);
        Assert.False((await dad.DocumentService.GetAsync(shared.Id))!.IsDeleted);

        await mom.DocumentService.SetVisibilityAsync(shared.Id, Visibility.Private);
        await Rounds(mom, dad);
        var withdrawn = (await dad.DocumentService.GetAsync(shared.Id))!;
        Assert.True(withdrawn.IsDeleted);
        Assert.Null(withdrawn.Pnr); // the tombstone carries no details
        Assert.False((await mom.DocumentService.GetAsync(shared.Id))!.IsDeleted);

        var passport = await mom.ImportAsync(family.Id, "passport-mrz.txt");
        await mom.DocumentService.SetVisibilityAsync(passport.Id, Visibility.Private);
        await Rounds(mom, dad);
        // The import itself was queued before it became private; the outbox sends only the latest signed state,
        // which for a private document is a content-free tombstone.
        var onDad = await dad.DocumentService.GetAsync(passport.Id);
        Assert.True(onDad is null || (onDad.IsDeleted && onDad.Identity is null));
    }

    [Fact]
    public async Task Forged_replayed_and_foreign_messages_are_ignored()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var ticket = await mom.ImportAsync(family.Id, "flight-us-style.txt");
        await mom.SyncAsync();

        // An attacker who learned the topic posts junk and a message encrypted with the wrong key.
        var attacker = DeviceKeyPair.Create();
        var fake = Envelope.Create(family.Id, "attacker", 1, HybridTimestamp.Zero, Kinds.Changes, new ChangesBody([]));
        await _relay.PublishAsync(family.RelayTopic, WireCodec.Encode(fake, AeadBox.NewKey(), 1, attacker));
        await _relay.PublishAsync(family.RelayTopic, "hello");

        // Replay: the same genuine message posted again later.
        var genuine = _relay.All(family.RelayTopic).First(m => m.Text.StartsWith("tv2.", StringComparison.Ordinal));
        await dad.SyncAsync();
        var title = (await dad.DocumentService.GetAsync(ticket.Id))!.Title;
        await _relay.PublishAsync(family.RelayTopic, genuine.Text);
        await dad.SyncAsync();

        Assert.Equal(title, (await dad.DocumentService.GetAsync(ticket.Id))!.Title);
        Assert.Empty(dad.Failures);
    }

    [Fact]
    public async Task Large_files_travel_in_chunks_and_are_verified()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync(new SyncOptions { ChunkSize = 300 });
        var text = File.ReadAllText(Path.Combine("samples", "hotel-booking.txt")) + "\n" + new string('x', 1500);
        var ticket = await mom.ImportAsync(family.Id, text);
        await Rounds(mom, dad);

        var opened = await dad.DocumentService.OpenFileAsync(ticket.Id);
        Assert.Equal(FileAvailability.Present, opened.Availability);
        Assert.Equal(Encoding.UTF8.GetBytes(text), opened.Content);
    }

    [Fact]
    public async Task Viewing_a_missing_file_asks_family_immediately()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        var ticket = await mom.ImportAsync(family.Id, "flight-connecting-international.txt");
        await mom.SyncAsync();
        _clock.Advance(TimeSpan.FromHours(4)); // file attachments expired; metadata messages still there
        await dad.SyncAsync();
        Assert.Equal(FileAvailability.Requested, (await dad.DocumentService.OpenFileAsync(ticket.Id)).Availability);

        await mom.SyncAsync();
        await dad.SyncAsync();
        Assert.Equal(FileAvailability.Present, (await dad.DocumentService.OpenFileAsync(ticket.Id)).Availability);
    }

    [Fact]
    public async Task Leaving_wipes_the_phone_and_the_admin_rotates_the_key()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        await mom.ImportAsync(family.Id, "event-ticket.txt");
        await Rounds(mom, dad);

        await dad.Sync.LeaveFamilyAsync(family.Id);
        Assert.Null(await dad.Families.GetAsync(family.Id));
        Assert.Empty(await dad.DocumentService.ListAsync(family.Id));

        await mom.SyncAsync();
        var momsFamily = (await mom.Families.GetAsync(family.Id))!;
        Assert.False(momsFamily.IsActiveMember(dad.Id));
        Assert.Equal(2, momsFamily.KeyEpoch);
    }

    [Fact]
    public async Task Offline_changes_wait_in_the_outbox_and_go_out_when_back_online()
    {
        var (mom, dad, family) = await FamilyOfTwoAsync();
        _relay.Offline = true;
        var ticket = await mom.ImportAsync(family.Id, "train-india-style.txt");
        var report = await mom.Sync.SyncFamilyAsync(family.Id);
        Assert.NotEmpty(report.Errors);
        Assert.True(await mom.Sync.PendingCountAsync(family.Id) > 0);

        _relay.Offline = false;
        await Rounds(mom, dad);
        Assert.Equal(0, await mom.Sync.PendingCountAsync(family.Id));
        Assert.NotNull(await dad.DocumentService.GetAsync(ticket.Id));
    }

    public void Dispose()
    {
        foreach (var phone in _phones)
        {
            phone.Dispose();
        }
    }
}

public class WireCodecTests
{
    [Fact]
    public void Envelopes_round_trip_and_are_padded_to_buckets()
    {
        using var keys = DeviceKeyPair.Create();
        var familyKey = AeadBox.NewKey();
        var small = Envelope.Create("fam", "me", 1, HybridTimestamp.Zero, Kinds.CheckIn, new CheckInBody("Mom"));
        var bigger = Envelope.Create("fam", "me", 2, HybridTimestamp.Zero, Kinds.CheckIn, new CheckInBody("Mom with a longer name"));

        var a = WireCodec.Encode(small, familyKey, 3, keys);
        var b = WireCodec.Encode(bigger, familyKey, 3, keys);

        Assert.Equal(a.Length, b.Length); // same bucket: sizes don't reveal content
        Assert.Equal(3, WireCodec.EpochOf(a));
        var decoded = WireCodec.Decode(a, "fam", familyKey)!.Value;
        Assert.Equal("Mom", decoded.Envelope.BodyAs<CheckInBody>()!.Name);
        Assert.True(Signatures.Verify(keys.Public.Signing, decoded.Box, decoded.Signature));
        Assert.Null(WireCodec.Decode(a, "other-family", familyKey));
        Assert.Null(WireCodec.Decode(a, "fam", AeadBox.NewKey()));
    }

    [Fact]
    public void Signed_changes_detect_any_modification()
    {
        using var author = DeviceKeyPair.Create();
        var change = SignedChange.Create("doc", "d1", "fam", new HybridTimestamp(5, 0, "me"), "me", "{\"pnr\":\"X7KQ2P\"}", author);
        Assert.True(change.Verify(author.Public.Signing));
        Assert.False((change with { Payload = "{\"pnr\":\"HACKED\"}" }).Verify(author.Public.Signing));
        Assert.False((change with { Author = "someone" }).Verify(author.Public.Signing));
    }

    [Fact]
    public void Batches_stay_within_the_relay_limit()
    {
        using var keys = DeviceKeyPair.Create();
        var familyKey = AeadBox.NewKey();
        var changes = Enumerable.Range(0, 60)
            .Select(i => SignedChange.Create("doc", Ids.New(), "fam", new HybridTimestamp(i, 0, "me"), "me", Convert.ToBase64String(AeadBox.NewKey()) + i, keys))
            .ToList();
        var batches = WireCodec.Batch(changes, b => WireCodec.Fits(Envelope.Create("fam", "me", 1, HybridTimestamp.Zero, Kinds.Changes, new ChangesBody([.. b])), familyKey, keys));
        Assert.True(batches.Count > 1);
        Assert.Equal(60, batches.Sum(b => b.Count));
        foreach (var batch in batches)
        {
            var text = WireCodec.Encode(Envelope.Create("fam", "me", 1, HybridTimestamp.Zero, Kinds.Changes, new ChangesBody([.. batch])), familyKey, 1, keys);
            Assert.True(text.Length <= WireCodec.MaxTextLength);
        }
    }
}
