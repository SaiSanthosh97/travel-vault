using TravelVault.Core.Common;
using TravelVault.Core.Documents;
using TravelVault.Core.Families;

namespace TravelVault.Core.Sync;

/// <summary>Tickets another member added, now complete on this phone.</summary>
public sealed record TicketsAdded(string FamilyId, string Who, IReadOnlyList<TravelDocument> Documents);

/// <summary>
/// "Asha added a ticket" (C-041). Told once per ticket and only when it is ready to open: details and original file
/// have both arrived. Remembered between cycles, because the file can come later than the details.
/// </summary>
public sealed partial class FamilySync
{
    /// <summary>Someone else added tickets and they have finished syncing to this phone.</summary>
    public event Action<TicketsAdded>? Added;

    /// <summary>A new document arrived: tell the user later, unless it was there before this person joined.</summary>
    private async Task NoteAddedAsync(Cycle ctx, TravelDocument document, CancellationToken ct)
    {
        if (document.IsDeleted || document.OwnerMemberId == Me || ctx.Family.Find(Me) is not { } me || document.CreatedAt <= me.JoinedAt)
        {
            return;
        }

        var waiting = await _settings.GetJsonAsync<List<AddedTicket>>(Keys.AddedTickets(ctx.Family.Id), ct) ?? [];
        waiting.Add(new AddedTicket(document.Id, _session.Now));
        await _settings.SetJsonAsync(Keys.AddedTickets(ctx.Family.Id), waiting, ct);
    }

    private async Task AnnounceAddedAsync(Cycle ctx, CancellationToken ct)
    {
        var waiting = await _settings.GetJsonAsync<List<AddedTicket>>(Keys.AddedTickets(ctx.Family.Id), ct) ?? [];
        if (waiting.Count == 0)
        {
            return;
        }

        var present = await _fileKeys.PresentAsync(ctx.Family.Id, ct);
        var ready = new List<TravelDocument>();
        var later = new List<AddedTicket>();
        foreach (var ticket in waiting)
        {
            if (await _documents.GetAsync(ticket.DocumentId, ct) is not { IsDeleted: false } document)
            {
                continue; // deleted or made private meanwhile
            }

            // Too large to sync, or the sender's phone went offline: the ticket itself is still worth knowing about.
            var complete = document.Files.All(f => present.Contains(f.Id) || f.Size > _options.MaxSyncedFileSize);
            if (complete || _session.Now - ticket.Since > _options.WaitForFile)
            {
                ready.Add(document);
            }
            else
            {
                later.Add(ticket);
            }
        }

        await _settings.SetJsonAsync(Keys.AddedTickets(ctx.Family.Id), later, ct);
        foreach (var group in ready.GroupBy(d => d.OwnerMemberId))
        {
            Added?.Invoke(new TicketsAdded(ctx.Family.Id, ctx.Family.Find(group.Key)?.DisplayName ?? "Someone", [.. group]));
        }
    }
}

/// <summary>A ticket that arrived but hasn't been announced yet.</summary>
internal sealed record AddedTicket(string DocumentId, DateTimeOffset Since);
