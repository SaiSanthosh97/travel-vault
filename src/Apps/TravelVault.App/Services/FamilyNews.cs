using TravelVault.App.Resources.Strings;
using TravelVault.Core.Documents;
using TravelVault.Core.Sync;
using TravelVault.Device.Reminders;

namespace TravelVault.App.Services;

/// <summary>The notification that someone in the family added a ticket (C-041), also from the background job.</summary>
public static class FamilyNews
{
    private const int MostListed = 5;

    public static void Show(TicketsAdded added)
    {
        var documents = added.Documents;
        var first = documents[0];
        if (documents.Count == 1)
        {
            var format = first.Type is DocumentType.Passport or DocumentType.Visa or DocumentType.Other ? AppResources.Added_Document : AppResources.Added_Ticket;
            TravelReminders.ShowFamilyNews("added:" + first.Id, string.Format(format, added.Who), Line(first), first.Id, AppResources.Added_LockScreen);
            return;
        }

        TravelReminders.ShowFamilyNews(
            "added:" + first.Id, string.Format(AppResources.Added_Many, added.Who, documents.Count),
            string.Join("\n", documents.Take(MostListed).Select(Line)) + (documents.Count > MostListed ? "\n…" : ""), null, AppResources.Added_LockScreen);
    }

    private static string Line(TravelDocument document)
    {
        var when = document.Segments.Count > 0 ? DateFormats.Short(document.Segments[0].Departs) : "";
        return when.Length > 0 ? $"{document.Title} · {when}" : document.Title;
    }
}
