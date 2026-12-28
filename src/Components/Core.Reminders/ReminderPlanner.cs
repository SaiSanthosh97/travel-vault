using System.Globalization;
using TravelVault.Core.Documents;
using TravelVault.Core.Travelers;
using TravelVault.Core.Trips;

namespace TravelVault.Core.Reminders;

public enum ReminderKind
{
    Departure,
    MissingBoardingPass,
    TripTomorrow,
    TripStarted,
    IdentityExpiry,
}

/// <summary>
/// One notification to show at a time. <see cref="Key"/> is stable for the same event, so re-planning after every
/// change replaces reminders instead of duplicating them, and a changed departure time moves its reminder.
/// </summary>
public sealed record PlannedReminder(string Key, ReminderKind Kind, DateTimeOffset FireAtUtc, string Title, string Body, string? DocumentId, string FamilyId);

public sealed record ReminderSettings(bool AllFamilyTravel = true, bool Departure = true, bool MissingBoardingPass = true, bool TripTomorrow = true, bool IdentityExpiry = true)
{
    public static readonly ReminderSettings Default = new();
}

/// <summary>
/// Plans every reminder from the documents on this phone. Runs entirely offline: every phone already has all the
/// family's data, so no push service is needed. The whole plan is recomputed after any change (it's cheap), which
/// is simpler and safer than updating individual alarms.
/// </summary>
public static class ReminderPlanner
{
    private static readonly TimeSpan[] DepartureLeads = [.. new[] { 24, 12, 6, 3, 1 }.Select(h => TimeSpan.FromHours(h))];
    private static readonly TimeSpan[] ArrivalLeads = [TimeSpan.FromHours(24), TimeSpan.FromHours(3)]; // hotel check-in, event start
    private static readonly TimeSpan[] BoardingPassLeads = [TimeSpan.FromHours(24), TimeSpan.FromHours(6)];
    private static readonly int[] ExpiryLeadDays = [90, 30, 7];

    public static IReadOnlyList<PlannedReminder> Plan(
        IReadOnlyList<TravelDocument> documents,
        IReadOnlyDictionary<string, Traveler> travelers,
        string myMemberId,
        ReminderSettings settings,
        DateTimeOffset now,
        TimeZoneInfo phoneZone,
        IReadOnlyList<Trip>? trips = null)
    {
        var list = new List<PlannedReminder>();
        var live = documents.Where(d => !d.IsDeleted).ToList();
        if (settings.Departure)
        {
            PlanTripStarts(live.Where(d => d.BoardingPass is null && Relevant(d, travelers, myMemberId, settings)), trips ?? [], travelers, now, list);
        }

        foreach (var doc in live.Where(d => Relevant(d, travelers, myMemberId, settings)))
        {
            if (doc.Type is DocumentType.Visa or DocumentType.Passport)
            {
                PlanExpiry(doc, travelers, settings, now, phoneZone, list);
                continue;
            }

            if (doc.Type == DocumentType.BoardingPass && doc.BoardingPass is not null)
            {
                continue; // the ticket's own reminders cover it
            }

            for (var i = 0; i < doc.Segments.Count; i++)
            {
                var segment = doc.Segments[i];
                if (segment.DepartsUtc is not { } departs || departs <= now)
                {
                    continue;
                }

                // Without a printed time (midnight) "in 1 hour" would be wrong: the evening before is reminded instead.
                var hasTime = segment.Departs!.Value.HasTime;
                if (settings.Departure && hasTime)
                {
                    // On a connection only what still helps after the leg before it has left ("in 3 hours", "in 1 hour").
                    var legBefore = i > 0 && departs - doc.Segments[i - 1].DepartsUtc < TimeSpan.FromHours(24) ? doc.Segments[i - 1].DepartsUtc : null;
                    foreach (var lead in (Travels(segment) ? DepartureLeads : ArrivalLeads).Where(l => legBefore is null || departs - l > legBefore))
                    {
                        Add(list, $"dep:{doc.Id}:{segment.Id}:{lead.TotalHours}", ReminderKind.Departure, departs - lead, now,
                            DepartureTitle(segment, lead), Details(doc, segment), doc);
                    }
                }

                if (settings.MissingBoardingPass && segment.Mode == TravelMode.Flight && doc.Type == DocumentType.Flight)
                {
                    var missing = BoardingPassLinker.MissingFor(doc, segment, live);
                    if (missing.Count > 0)
                    {
                        var names = string.Join(", ", missing.Select(t => travelers.TryGetValue(t, out var tr) ? tr.DisplayName : "a traveler"));
                        foreach (var lead in BoardingPassLeads)
                        {
                            Add(list, $"bp:{doc.Id}:{segment.Id}:{lead.TotalHours}", ReminderKind.MissingBoardingPass, departs - lead, now,
                                $"Boarding pass missing for {names}", $"{Route(segment)} · {Local(segment)}", doc);
                        }
                    }
                }

                if (settings.TripTomorrow && (i == 0 || !hasTime))
                {
                    // 6 pm (phone time) on the day before.
                    var localDeparture = TimeZoneInfo.ConvertTime(departs, phoneZone);
                    var eveningBefore = new DateTimeOffset(localDeparture.Date.AddDays(-1).AddHours(18), phoneZone.GetUtcOffset(localDeparture.Date.AddDays(-1).AddHours(18)));
                    if (departs - eveningBefore >= TimeSpan.FromHours(6))
                    {
                        var who = Names(doc, travelers);
                        Add(list, i == 0 ? $"tomorrow:{doc.Id}" : $"tomorrow:{doc.Id}:{segment.Id}", ReminderKind.TripTomorrow, eveningBefore, now,
                            $"Tomorrow: {doc.Title}", (who.Length > 0 ? who + " · " : "") + Local(segment), doc);
                    }
                }
            }
        }

        return list.OrderBy(r => r.FireAtUtc).ToList();
    }

    /// <summary>
    /// "Happy Journey!" once per trip, when its first flight, train or bus leaves. A ticket that isn't in a trip is
    /// its own trip (8 in the morning if the ticket has no time); connections and the way back don't repeat it.
    /// </summary>
    private static void PlanTripStarts(
        IEnumerable<TravelDocument> documents, IReadOnlyList<Trip> trips, IReadOnlyDictionary<string, Traveler> travelers, DateTimeOffset now, List<PlannedReminder> list)
    {
        var names = trips.Where(t => !t.IsDeleted).ToDictionary(t => t.Id, t => t.Name);
        foreach (var journey in documents.GroupBy(d => d.TripId is { } id && names.ContainsKey(id) ? id : d.Id))
        {
            var first = journey.SelectMany(d => d.Segments.Where(s => Travels(s) && s.Departs is not null).Select(s => (Doc: d, Leg: s, At: s.DepartsUtc + (s.Departs!.Value.HasTime ? TimeSpan.Zero : TimeSpan.FromHours(8)))))
                .Where(x => x.At is not null).OrderBy(x => x.At).FirstOrDefault();
            if (first.At is not { } starts)
            {
                continue;
            }

            var who = Names(first.Doc, travelers);
            var title = names.TryGetValue(journey.Key, out var name) ? $"Happy Journey! {name} has started" : "Happy Journey!";
            Add(list, $"start:{journey.Key}", ReminderKind.TripStarted, starts, now, title, (who.Length > 0 ? who + " · " : "") + Details(first.Doc, first.Leg), first.Doc);
        }
    }

    private static bool Travels(Segment s) => s.Mode is not (TravelMode.Stay or TravelMode.Event);

    private static string Names(TravelDocument doc, IReadOnlyDictionary<string, Traveler> travelers) =>
        string.Join(", ", doc.AllTravelerIds().Select(t => travelers.TryGetValue(t, out var tr) ? tr.DisplayName : null).Where(n => n is not null));

    private static void PlanExpiry(TravelDocument doc, IReadOnlyDictionary<string, Traveler> travelers, ReminderSettings settings, DateTimeOffset now, TimeZoneInfo zone, List<PlannedReminder> list)
    {
        if (!settings.IdentityExpiry || doc.Identity?.ExpiresOn is not { } expires)
        {
            return;
        }

        var who = doc.Passengers.Select(p => travelers.TryGetValue(p.TravelerId, out var t) ? t.DisplayName : null).FirstOrDefault(n => n is not null);
        var kind = doc.Type == DocumentType.Visa ? "Visa" : "Passport";
        foreach (var days in ExpiryLeadDays)
        {
            var date = expires.ToDateTime(new TimeOnly(10, 0)).AddDays(-days);
            var at = new DateTimeOffset(date, zone.GetUtcOffset(date));
            Add(list, $"exp:{doc.Id}:{days}", ReminderKind.IdentityExpiry, at, now,
                $"{kind}{(who is null ? "" : " of " + who)} expires in {days} days",
                $"Expires on {expires.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}", doc);
        }
    }

    /// <summary>"My travel only": a document matters if one of its travelers is linked to this member.</summary>
    private static bool Relevant(TravelDocument doc, IReadOnlyDictionary<string, Traveler> travelers, string me, ReminderSettings settings) =>
        settings.AllFamilyTravel
        || doc.OwnerMemberId == me
        || doc.AllTravelerIds().Any(t => travelers.TryGetValue(t, out var traveler) && traveler.LinkedMemberId == me);

    private static void Add(List<PlannedReminder> list, string key, ReminderKind kind, DateTimeOffset at, DateTimeOffset now, string title, string body, TravelDocument? doc)
    {
        if (at > now)
        {
            list.Add(new PlannedReminder(key, kind, at, title, body, doc?.Id, doc?.FamilyId ?? ""));
        }
    }

    private static string DepartureTitle(Segment s, TimeSpan lead)
    {
        var when = lead.TotalHours >= 24 ? "tomorrow" : lead.TotalHours == 1 ? "in 1 hour" : $"in {lead.TotalHours:0} hours";
        return s.Mode switch
        {
            TravelMode.Flight => $"Flight to {Name(s.To)} {when}",
            TravelMode.Train => $"Train to {Name(s.To)} {when}",
            TravelMode.Bus => $"Bus to {Name(s.To)} {when}",
            TravelMode.Stay => $"Hotel check-in {when}: {s.From.Name}",
            TravelMode.Event => $"{s.From.Name} {when}",
            _ => $"Travel {when}",
        };
    }

    private static string Details(TravelDocument d, Segment s)
    {
        var parts = new List<string?> { s.ServiceNumber, Route(s), Local(s), d.Pnr is null ? null : "PNR " + d.Pnr, s.Seat is null ? null : "Seat " + s.Seat };
        return string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
    }

    private static string Route(Segment s) => s.To is null ? s.From.Display : $"{s.From.Code ?? s.From.Name} → {s.To.Code ?? s.To.Name}";

    private static string Local(Segment s) => DateFormats.Short(s.Departs);

    private static string Name(Place? p) => p?.City ?? p?.Name ?? "your destination";
}
