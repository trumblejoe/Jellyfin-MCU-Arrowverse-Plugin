// Refreshes the guide backup copies in the given folder (the checked-out "data" branch).
// Prints counts only — never titles. Exits 1 if any guide couldn't be refreshed, so the
// workflow run fails and GitHub emails the repo owner.
//
// With --entries it downloads nothing and prints each guide playlist's entries as JSON, from the
// copies in the folder, for tools/lists/breaks.py. Movies are named by a hash, never by title.
using System.Text.Json;
using Jellyfin.Plugin.WatchOrder.Sources;
using Jellyfin.Plugin.WatchOrder.Sync;

if (args is ["--entries", var folder])
{
    var saved = new GuideSnapshotStore(folder);
    var lists = new List<WatchOrderList>();
    if (saved.Peek<WatchOrderEntry>(GuideDownloader.ArrowverseName) is { } arrow)
    {
        lists.Add(ArrowverseSource.Build(arrow.Items));
    }

    if (saved.Peek<McuSource.McuItem>(GuideDownloader.McuName) is { } guide)
    {
        McuSource.Index(guide.Items);
        lists.AddRange(
            from order in Enum.GetValues<McuOrder>()
            from extended in new[] { false, true }
            select McuSource.Build(guide.Items, order, extended, DateOnly.FromDateTime(DateTime.UtcNow)));
    }

    Console.WriteLine(JsonSerializer.Serialize(lists.ToDictionary(
        l => PlaylistCovers.Slug(l.PlaylistName),
        l => l.Entries.Select(e => new
        {
            name = GuideBreaks.Name(e),
            show = e.SeriesName,
            season = e.Season,
            episode = e.Episode,
            aired = e.Aired?.ToString("yyyy-MM-dd"),
            isShort = e.IsShort
        }))));
    return 0;
}

if (args.Length != 1)
{
    Console.Error.WriteLine("usage: GuideDataUpdater [--entries] <data-folder>");
    return 2;
}

var store = new GuideSnapshotStore(args[0]);
using var http = new HttpClient();
http.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyfin-WatchOrderPlaylists-Backup/1.1");

// backupUrl: null — the data branch *is* the backup here.
var arrowverse = await GuideDownloader.ArrowverseAsync(http, store, backupUrl: null, CancellationToken.None);
var mcu = await GuideDownloader.McuAsync(http, store, backupUrl: null, CancellationToken.None);

var ok = true;
foreach (var (name, outcome, count, fresh, error) in new[]
         {
             ("arrowverse.info", arrowverse.Outcome, arrowverse.Items?.Count, arrowverse.FreshCount, arrowverse.Error),
             ("MCU guide", mcu.Outcome, mcu.Items?.Count, mcu.FreshCount, mcu.Error)
         })
{
    Console.WriteLine($"{name}: {outcome}; backup has {count?.ToString() ?? "no"} entries (download: {fresh?.ToString() ?? "failed"}){(error is null ? "" : $" - {error}")}");
    ok &= outcome == SnapshotOutcome.Fresh;
}

return ok ? 0 : 1;
