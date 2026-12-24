using System.Text;

namespace Jellyfin.Plugin.WatchOrder.Sources;

/// <summary>
/// Watch orders made on this server, in the plugin's settings. Kept as list files like the
/// built-in ones (<c>&lt;plugin data&gt;/own/my-order.txt</c>), so everything that works for those
/// works for these: a copy for each user, breaks, Recommended, matching by database id.
/// </summary>
public static class OwnLists
{
    public static string? Folder => Plugin.Instance?.DataFolderPath is { } data ? Path.Combine(data, "own") : null;

    public static IReadOnlyList<WatchOrderList> Load(string? folder)
    {
        if (folder is null || !Directory.Exists(folder))
        {
            return [];
        }

        var lists = new List<WatchOrderList>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.txt"))
        {
            try
            {
                lists.Add(BuiltInLists.Parse(File.ReadAllText(file)) with { Own = true });
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // One that can't be read is left alone; its playlists stay as they are.
            }
        }

        return lists;
    }

    /// <summary>The list's lines (without its name and description), or null if there's no such list.</summary>
    public static IReadOnlyList<string>? Lines(string folder, string name) =>
        PathFor(folder, name) is { } path && File.Exists(path)
            ? File.ReadAllLines(path).Where(l => l.Trim().Length > 0 && !IsHeader(l)).ToList()
            : null;

    /// <summary>Checks the list and saves it.</summary>
    /// <exception cref="InvalidDataException">A line isn't understood, or there's nothing in it.</exception>
    public static async Task<WatchOrderList> SaveAsync(string folder, string name, string? description, IEnumerable<string> lines, CancellationToken ct)
    {
        name = OneLine(name);
        description = OneLine(description ?? string.Empty);
        var path = PathFor(folder, name) ?? throw new InvalidDataException("The name needs a letter or a number from A to Z.");
        var text = new StringBuilder().Append("playlist: ").Append(name).Append('\n');
        if (description.Length > 0)
        {
            text.Append("description: ").Append(description).Append('\n');
        }

        foreach (var line in lines.Select(OneLine).Where(l => l.Length > 0))
        {
            if (IsHeader(line))
            {
                throw new InvalidDataException("Only shows, episodes, movies and breaks can be in a list.");
            }

            text.Append(line).Append('\n');
        }

        var list = BuiltInLists.Parse(text.ToString()) with { Own = true };
        if (list.Entries.Count == 0)
        {
            throw new InvalidDataException("Add at least one movie or episode.");
        }

        Directory.CreateDirectory(folder);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, text.ToString(), ct).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
        return list;
    }

    public static void Delete(string folder, string name)
    {
        if (PathFor(folder, name) is { } path)
        {
            File.Delete(path);
        }
    }

    /// <summary>The file for a list's name: made of the name's letters and digits only, so it can't leave the folder.</summary>
    private static string? PathFor(string folder, string name) =>
        Sync.PlaylistCovers.Slug(name) is { Length: > 0 and <= 100 } slug ? Path.Combine(folder, slug + ".txt") : null;

    private static bool IsHeader(string line)
    {
        line = line.TrimStart();
        return line.StartsWith('#')
            || new[] { "playlist:", "description:", "updates:", "upcoming:", "breaks:" }.Any(h => line.StartsWith(h, StringComparison.OrdinalIgnoreCase));
    }

    private static string OneLine(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
