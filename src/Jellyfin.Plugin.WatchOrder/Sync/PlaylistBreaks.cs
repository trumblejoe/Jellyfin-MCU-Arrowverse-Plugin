using System.Text.Json;
using Jellyfin.Plugin.WatchOrder.Sources;

namespace Jellyfin.Plugin.WatchOrder.Sync;

/// <summary>A break in one user's copy of a playlist.</summary>
/// <param name="AfterId">The library item it comes after.</param>
/// <param name="Amount">How many <paramref name="Unit"/>s; 0 = no countdown.</param>
/// <param name="Unit">"Day", "Week" or "Month".</param>
public sealed record PlacedBreak(Guid AfterId, int Amount, string Unit);

/// <summary>
/// Where the breaks fall in each playlist, as the last sync placed them, so an app asking for them
/// doesn't need the lists matched to the library again (<c>breaks.json</c> in the plugin's data folder).
/// </summary>
public sealed class PlaylistBreakStore(string dataFolder)
{
    private readonly string _path = Path.Combine(dataFolder, "breaks.json");

    /// <summary>
    /// The library items of a list in order, and its breaks. A break whose entry isn't in the library
    /// moves to the last item before it (the longer of two that meet); one with nothing before or
    /// after it is left out.
    /// </summary>
    public static (List<Guid> Ids, List<PlacedBreak> Breaks) Place(IEnumerable<WatchOrderEntry> entries, Func<WatchOrderEntry, Guid?> match)
    {
        var ids = new List<Guid>();
        var seen = new HashSet<Guid>();
        var breaks = new List<PlacedBreak>();
        ListBreak? pending = null;
        foreach (var entry in entries)
        {
            if (match(entry) is { } id && seen.Add(id))
            {
                if (pending is not null && ids.Count > 0)
                {
                    breaks.Add(new PlacedBreak(ids[^1], pending.Amount, pending.Unit.ToString()));
                }

                pending = null;
                ids.Add(id);
            }

            if (entry.BreakAfter is { } pause)
            {
                pending = ListBreak.Longer(pending, pause);
            }
        }

        return (ids, breaks);
    }

    public Dictionary<Guid, List<PlacedBreak>> Load()
    {
        try
        {
            return File.Exists(_path)
                ? JsonSerializer.Deserialize<Dictionary<Guid, List<PlacedBreak>>>(File.ReadAllText(_path)) ?? []
                : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public void Save(Dictionary<Guid, List<PlacedBreak>> breaks)
    {
        Directory.CreateDirectory(dataFolder);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(breaks));
        File.Move(temp, _path, overwrite: true);
    }
}
