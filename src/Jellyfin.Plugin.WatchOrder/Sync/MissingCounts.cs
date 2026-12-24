using System.Text.Json;

namespace Jellyfin.Plugin.WatchOrder.Sync;

/// <summary>
/// How many of each playlist's items aren't in the library, by playlist name, as the last sync counted
/// them (<c>missing.json</c> in the plugin's data folder), so an app asking doesn't need the lists
/// matched to the library again. Counts only, no titles.
/// </summary>
public sealed class MissingCountStore(string dataFolder)
{
    private readonly string _path = Path.Combine(dataFolder, "missing.json");

    public Dictionary<string, int> Load()
    {
        try
        {
            var saved = File.Exists(_path) ? JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(_path)) : null;
            return new Dictionary<string, int>(saved ?? [], StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Replaces the counts of these playlists; one whose guide couldn't be read this time keeps its last count.</summary>
    public void Update(IEnumerable<MissingReport.PlaylistSummary> playlists)
    {
        var counts = Load();
        foreach (var playlist in playlists)
        {
            counts[playlist.Name] = playlist.MissingEpisodes + playlist.MissingMovies;
        }

        Directory.CreateDirectory(dataFolder);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(counts));
        File.Move(temp, _path, overwrite: true);
    }
}
