using System.Text.Json;
using Jellyfin.Plugin.WatchOrder.Sync;

namespace Jellyfin.Plugin.WatchOrder.Sources;

/// <summary>
/// Downloads updated built-in lists from the Backup data URL (the repo's data branch, where the
/// weekly "Update lists" workflow publishes them as <c>lists/index.json</c> + <c>lists/*.txt</c>),
/// so list updates reach the server without a plugin release or restart.
///
/// Safety: only when a Backup data URL is set (blank = never contacted); a file must pass the
/// list format check; a download with far fewer items than the list in effect (under 80%) is
/// treated as broken; anything that fails keeps the last good copy.
/// </summary>
public static class ListDownloader
{
    public sealed record Result(int Updated, int Unchanged, int Rejected, string? Error);

    public static async Task<Result> RefreshAsync(HttpClient http, string? backupUrl, string folder, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(backupUrl))
        {
            return new Result(0, 0, 0, null);
        }

        var baseUrl = backupUrl.TrimEnd('/') + "/lists/";
        List<string> keys;
        try
        {
            keys = JsonSerializer.Deserialize<List<string>>(await http.GetStringAsync(baseUrl + "index.json", ct).ConfigureAwait(false)) ?? [];
        }
        catch (Exception ex) when (IsDownloadProblem(ex, ct))
        {
            return new Result(0, 0, 0, ex.Message);
        }

        var current = BuiltInLists.LoadByKey(folder);

        int updated = 0, unchanged = 0, rejected = 0;
        Directory.CreateDirectory(folder);
        foreach (var key in keys.Where(IsSafeKey))
        {
            string text;
            WatchOrderList fresh;
            try
            {
                text = await http.GetStringAsync(baseUrl + key + ".txt", ct).ConfigureAwait(false);
                fresh = BuiltInLists.Parse(text);
            }
            catch (Exception ex) when (IsDownloadProblem(ex, ct))
            {
                rejected++;
                continue;
            }

            if (current.TryGetValue(key, out var existing)
                && fresh.Entries.Count < existing.Entries.Count * GuideSnapshotStore.MinimumShareOfSaved)
            {
                rejected++;
                continue;
            }

            var path = Path.Combine(folder, key + ".txt");
            if (File.Exists(path) && File.ReadAllText(path) == text)
            {
                unchanged++;
                continue;
            }

            var temp = path + ".tmp";
            await File.WriteAllTextAsync(temp, text, ct).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
            updated++;
        }

        await RefreshBreaksAsync(http, baseUrl, folder, ct).ConfigureAwait(false);
        await RefreshIdsAsync(http, baseUrl, folder, ct).ConfigureAwait(false);
        await FetchCoversAsync(http, baseUrl, folder, ct).ConfigureAwait(false);
        return new Result(updated, unchanged, rejected, null);
    }

    /// <summary>Newer breaks for the MCU and Arrowverse playlists. Optional: without them the last copy is used.</summary>
    private static async Task RefreshBreaksAsync(HttpClient http, string baseUrl, string folder, CancellationToken ct)
    {
        foreach (var key in GuideBreaks.Keys)
        {
            try
            {
                var text = await http.GetStringAsync(baseUrl + "breaks/" + key + ".txt", ct).ConfigureAwait(false);
                GuideBreaks.Parse(text);
                var path = GuideBreaks.PathFor(folder, key);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await SaveAsync(path, System.Text.Encoding.UTF8.GetBytes(text), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsDownloadProblem(ex, ct))
            {
                // The breaks already here stay.
            }
        }
    }

    /// <summary>Newer database ids. Optional: without them the last copy is used.</summary>
    private static async Task RefreshIdsAsync(HttpClient http, string baseUrl, string folder, CancellationToken ct)
    {
        try
        {
            var text = await http.GetStringAsync(baseUrl + IdStore.FileName, ct).ConfigureAwait(false);
            if (IdStore.Parse(text).Count >= IdStore.Load(folder).Count * GuideSnapshotStore.MinimumShareOfSaved)
            {
                await SaveAsync(Path.Combine(folder, IdStore.FileName), System.Text.Encoding.UTF8.GetBytes(text), ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (IsDownloadProblem(ex, ct))
        {
            // Matching still works by the ids already here, and by name.
        }
    }

    /// <summary>Covers for lists that are newer than the plugin (the plugin ships the others).</summary>
    private static async Task FetchCoversAsync(HttpClient http, string baseUrl, string folder, CancellationToken ct)
    {
        foreach (var name in BuiltInLists.Load(folder).Select(l => l.PlaylistName).Where(n => !PlaylistCovers.IsShipped(n)))
        {
            var path = CoverPath(folder, name);
            if (File.Exists(path))
            {
                continue;
            }

            try
            {
                var image = await http.GetByteArrayAsync(baseUrl + "covers/" + Path.GetFileName(path), ct).ConfigureAwait(false);
                if (image.Length is > 3 and < 2_000_000 && image[0] == 0xFF && image[1] == 0xD8 && image[2] == 0xFF) // a JPEG
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await SaveAsync(path, image, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (IsDownloadProblem(ex, ct))
            {
                // The playlist keeps Jellyfin's own collage.
            }
        }
    }

    /// <summary>Where a downloaded cover is kept.</summary>
    public static string CoverPath(string folder, string playlistName) =>
        Path.Combine(folder, "covers", PlaylistCovers.Slug(playlistName) + ".jpg");

    private static async Task SaveAsync(string path, byte[] content, CancellationToken ct)
    {
        var temp = path + ".tmp";
        await File.WriteAllBytesAsync(temp, content, ct).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>File keys look like "star-wars-release-order": nothing that could escape the folder.</summary>
    private static bool IsSafeKey(string key) =>
        key.Length is > 0 and <= 100 && key.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    private static bool IsDownloadProblem(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException or InvalidDataException or JsonException or IOException
        || (ex is TaskCanceledException && !ct.IsCancellationRequested);
}
