using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.WatchOrder.Sources;

/// <summary>
/// The breaks of the playlists that are downloaded from guide sites (Arrowverse and MCU), whose
/// guides know nothing of breaks. One file per playlist, <c>Breaks/mcu-hybrid.txt</c>:
/// <code>
/// breaks: 2026-12-24                   titles aired up to then have been looked at (tools/lists/breaks.py)
/// after Some Show S01E13: 1 week
/// after movie 0a1b2c3d4e5f6a7b: 1 month   a hash of the title and year (see <see cref="IdStore.MovieKey"/>)
/// </code>
/// tools/lists/breaks.py writes them, and only ever adds breaks after newer titles, so lines
/// changed or removed by hand stay as they were left. Like the lists, newer copies are downloaded
/// when a Backup data URL is set.
/// </summary>
public static partial class GuideBreaks
{
    [GeneratedRegex(@"^after\s+(.+?)\s*:\s*([^:]*)$", RegexOptions.IgnoreCase)]
    private static partial Regex AfterRegex();

    /// <summary>The playlists whose breaks are kept this way, by file key ("mcu-hybrid").</summary>
    public static IReadOnlyList<string> Keys { get; } =
        Enum.GetValues<McuOrder>()
            .SelectMany(o => new[] { McuSource.PlaylistName(o, false), McuSource.PlaylistName(o, true) })
            .Append(ArrowverseSource.PlaylistName)
            .Select(Sync.PlaylistCovers.Slug)
            .ToList();

    public static Dictionary<string, ListBreak> Parse(string text)
    {
        var breaks = new Dictionary<string, ListBreak>(StringComparer.Ordinal);
        var lineNumber = 0;
        foreach (var raw in text.Split('\n'))
        {
            lineNumber++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || BuiltInLists.IsBreaksChecked(line, lineNumber))
            {
                continue;
            }

            if (AfterRegex().Match(line) is not { Success: true } m || ListBreak.Parse(m.Groups[2].Value) is not { } length)
            {
                throw new InvalidDataException($"Line {lineNumber}: expected 'after Some Show S01E13: 1 week'.");
            }

            breaks[Normal(m.Groups[1].Value)] = length;
        }

        return breaks;
    }

    /// <summary>How a break file names an entry: "Some Show S01E13" or "movie 0a1b2c3d4e5f6a7b".</summary>
    public static string? Name(WatchOrderEntry e) =>
        e.IsEpisode ? $"{e.SeriesName} S{e.Season:00}E{e.Episode:00}"
        : e is { MovieTitle: { } title, Year: { } year } ? "movie " + IdStore.MovieKey(title, year)
        : null;

    private static string Normal(string name) => string.Join(' ', name.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));

    public static WatchOrderList Apply(WatchOrderList list, IReadOnlyDictionary<string, ListBreak> breaks) =>
        breaks.Count == 0
            ? list
            : list with
            {
                Entries = list.Entries
                    .Select(e => Name(e) is { } name && breaks.TryGetValue(Normal(name), out var b) ? e with { BreakAfter = b } : e)
                    .ToList()
            };

    /// <summary>The list with its breaks: from the downloaded file if there's a good one, else the one shipped.</summary>
    public static WatchOrderList Apply(WatchOrderList list, string? downloadFolder) =>
        Apply(list, Load(Sync.PlaylistCovers.Slug(list.PlaylistName), downloadFolder));

    private static Dictionary<string, ListBreak> Load(string key, string? downloadFolder)
    {
        try
        {
            if (downloadFolder is not null && PathFor(downloadFolder, key) is var path && File.Exists(path))
            {
                return Parse(File.ReadAllText(path));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // Fall through to the shipped copy.
        }

        using var stream = typeof(GuideBreaks).Assembly.GetManifestResourceStream($"breaks/{key}.txt");
        if (stream is null)
        {
            return [];
        }

        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    public static string PathFor(string folder, string key) => Path.Combine(folder, "breaks", key + ".txt");
}
