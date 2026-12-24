using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.WatchOrder.Sources;

/// <summary>
/// Watch orders shipped inside the plugin (the <c>Lists/*.txt</c> files), for franchises whose
/// guides have no data feed. If the server admin set a Backup data URL, newer copies are
/// downloaded daily (see <see cref="ListDownloader"/>) so list updates need no plugin release.
///
/// File format (one item per line; blank lines and <c># comments</c> ignored):
/// <code>
/// playlist: Batman TAS Fan Order        the playlist name (required, once)
/// description: A fan-curated order ...  shown on the playlist in Jellyfin; spoiler-free (lines join)
/// updates: finished                     'finished' (never checked), 'auto' (release-order list: newly
///                                       aired episodes are appended each week) or 'ongoing' (hand-
///                                       ordered: new episodes go right after that show's last one)
/// upcoming: movie: Some Movie (2027-05-28) | alt: Other Title | after: Earlier Movie
///                                       added as a movie entry once its date passes (not played before)
/// upcoming: New series (2027-01-01)     a reminder only, reported when its date passes
/// @ Batman: The Animated Series         the show for the codes that follow
/// @ Doctor Who (2023)                   optional premiere year: only a series that premiered then matches
/// S01E13                                one episode
/// S01E02-E05                            a range within one season (also S01E02-S01E05)
/// S01E01-E15 | tvdb: S01E01-E13         the same episodes as TheTVDB numbers them
/// S01E01-E13 | tvdb: Show (2001) S03E01-E13   ... under another show there
/// movie: Some Movie (1993) | tvdb: Show S00E02   a movie TheTVDB files as a show's special
/// movie: Some Movie (1993)              a movie, by title and year (Movies library, or a show's specials)
/// movie: Main Title (2001) | Other Title  alternate titles after "|"
/// break: 1 week                        a recommended break after the entry above: days, weeks or months
/// break:                               a good place to stop, with no countdown
/// breaks: 2026-12-24                   how far tools/lists/breaks.py has looked for breaks; it only adds
///                                       ones after newer titles, so breaks changed by hand stay
/// movie: Some Movie (1993) | tmdb:123 | imdb:tt0000456 | nitrate:mv-0a1b2c3d   database ids, matched before the title
/// </code>
/// Episode codes follow the Nitrate database's aired order (a two-part episode is two episodes).
/// Where TheTVDB numbers a line's episodes differently, its codes come after "| tvdb:", and
/// <c>LibraryMatcher.Resolve</c> picks the numbering a library's files use.
/// Lists never contain episode titles or notes, to stay spoiler-free.
/// </summary>
public static partial class BuiltInLists
{
    /// <summary>
    /// Every list in effect, sorted by playlist name: the ones shipped with the plugin, updated by
    /// any newer copies downloaded to the server (read fresh each time, so updates apply without
    /// a restart).
    /// </summary>
    public static IReadOnlyList<WatchOrderList> All =>
        Load(DownloadFolder).Concat(OwnLists.Load(OwnLists.Folder)).OrderBy(l => l.PlaylistName, StringComparer.OrdinalIgnoreCase).ToList();

    [GeneratedRegex(@"^S(\d+)E(\d+)(?:-(?:S(\d+))?E(\d+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex CodeRegex();

    [GeneratedRegex(@"^(?:tmdb:(\d{1,9})|imdb:(tt\d+)|nitrate:(mv-[0-9a-z]{8}))$", RegexOptions.IgnoreCase)]
    private static partial Regex IdRegex();

    [GeneratedRegex(@"^(.*?)\s*\((\d{4})\)$")]
    private static partial Regex NameYearRegex();

    [GeneratedRegex(@"^.+\(\d{4}(-\d{2}-\d{2})?\)(\s*\|.*)?$")]
    private static partial Regex UpcomingRegex();

    [GeneratedRegex(@"^tvdb:\s*(?:(\S.*?)\s+)?(S\d+E\d+\S*)$", RegexOptions.IgnoreCase)]
    private static partial Regex TvdbRegex();

    [GeneratedRegex(@"^breaks:\s*\d{4}-\d{2}-\d{2}$", RegexOptions.IgnoreCase)]
    private static partial Regex BreaksCheckedRegex();

    /// <summary>Whether this is the "breaks: 2026-12-24" line, which only the repo's tool uses.</summary>
    internal static bool IsBreaksChecked(string line, int lineNumber)
    {
        if (!line.StartsWith("breaks:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return BreaksCheckedRegex().IsMatch(line)
            ? true
            : throw new InvalidDataException($"Line {lineNumber}: breaks needs a date, e.g. 'breaks: 2026-12-24'.");
    }

    public static WatchOrderList Parse(string text)
    {
        string? playlist = null;
        string? description = null;
        bool? ongoing = null;
        string? show = null;
        int? showYear = null;
        var entries = new List<WatchOrderEntry>();
        var lineNumber = 0;

        foreach (var raw in text.Split('\n'))
        {
            lineNumber++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith("playlist:", StringComparison.OrdinalIgnoreCase))
            {
                playlist = line["playlist:".Length..].Trim();
            }
            else if (line.StartsWith("description:", StringComparison.OrdinalIgnoreCase))
            {
                // Several description lines join into one paragraph.
                var part = line["description:".Length..].Trim();
                description = description is null ? part : description + " " + part;
            }
            else if (line.StartsWith("updates:", StringComparison.OrdinalIgnoreCase))
            {
                // For the repo's list-update checks only; the plugin doesn't use it.
                ongoing = line["updates:".Length..].Trim().ToLowerInvariant() switch
                {
                    "auto" or "ongoing" => true,
                    "finished" => false,
                    _ => throw new InvalidDataException($"Line {lineNumber}: updates must be 'auto', 'ongoing' or 'finished'.")
                };
            }
            else if (line.StartsWith("upcoming:", StringComparison.OrdinalIgnoreCase))
            {
                // Announced titles, for the repo's update checks only; not a playlist item.
                if (!UpcomingRegex().IsMatch(line["upcoming:".Length..].Trim()))
                {
                    throw new InvalidDataException($"Line {lineNumber}: upcoming needs a date, e.g. 'upcoming: Title (2027-05-28)'.");
                }
            }
            else if (IsBreaksChecked(line, lineNumber))
            {
            }
            else if (line.StartsWith("break:", StringComparison.OrdinalIgnoreCase))
            {
                if (entries.Count == 0)
                {
                    throw new InvalidDataException($"Line {lineNumber}: a break needs something before it.");
                }

                entries[^1] = entries[^1] with
                {
                    BreakAfter = ListBreak.Parse(line["break:".Length..])
                        ?? throw new InvalidDataException($"Line {lineNumber}: a break is a number of days, weeks or months, e.g. 'break: 1 week'.")
                };
            }
            else if (line.StartsWith('@'))
            {
                (show, showYear) = SplitYear(line[1..].Trim());
            }
            else if (line.StartsWith("movie:", StringComparison.OrdinalIgnoreCase))
            {
                // movie: Main Title (Year) | Alternate Title | Another Title
                var parts = line["movie:".Length..].Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0)
                {
                    throw new InvalidDataException($"Line {lineNumber}: movie needs a title.");
                }

                var (title, year) = SplitYear(parts[0]);
                var ids = new DatabaseIds();
                var alternates = new List<string>();
                List<WatchOrderEntry>? filedAs = null;
                foreach (var part in parts[1..])
                {
                    if (TvdbRegex().IsMatch(part))
                    {
                        filedAs = Tvdb(part, null, null, lineNumber);
                    }
                    else if (IdRegex().Match(part) is not { Success: true } id)
                    {
                        alternates.Add(part);
                    }
                    else if (id.Groups[1].Success)
                    {
                        ids = ids with { Tmdb = Int(id.Groups[1]) };
                    }
                    else if (id.Groups[3].Success)
                    {
                        ids = ids with { Nitrate = id.Groups[3].Value };
                    }
                    else
                    {
                        ids = ids with { Imdb = id.Groups[2].Value };
                    }
                }

                Add([new WatchOrderEntry(null, null, null, title, year, alternates.Count > 0 ? alternates : null, Ids: ids.IsEmpty ? null : ids)], filedAs);
            }
            else if (line.Split('|', 2, StringSplitOptions.TrimEntries) is var halves && CodeRegex().Match(halves[0]) is { Success: true } m)
            {
                if (show is null)
                {
                    throw new InvalidDataException($"Line {lineNumber}: episode code before any '@ Show' line.");
                }

                Add(Expand(m, show, showYear, lineNumber), halves.Length > 1 ? Tvdb(halves[1], show, showYear, lineNumber) : null);
            }
            else
            {
                throw new InvalidDataException($"Line {lineNumber}: not understood.");
            }
        }

        if (string.IsNullOrWhiteSpace(playlist))
        {
            throw new InvalidDataException("Missing 'playlist:' line.");
        }

        return new WatchOrderList(playlist, entries) { Ongoing = ongoing, Description = description };

        void Add(List<WatchOrderEntry> line, List<WatchOrderEntry>? tvdb)
        {
            if (tvdb is not null)
            {
                var both = new TwoNumberings();
                line = line.ConvertAll(e => e with { Numberings = both });
                (both.Nitrate, both.Tvdb) = (line, tvdb);
            }

            entries.AddRange(line);
        }
    }

    /// <summary>The episodes of "S01E01" or "S01E01-E13".</summary>
    private static List<WatchOrderEntry> Expand(Match m, string show, int? showYear, int lineNumber)
    {
        var season = Int(m.Groups[1]);
        var first = Int(m.Groups[2]);
        var last = m.Groups[4].Success ? Int(m.Groups[4]) : first;
        if (m.Groups[3].Success && Int(m.Groups[3]) != season)
        {
            throw new InvalidDataException($"Line {lineNumber}: a range must stay within one season.");
        }

        if (last < first)
        {
            throw new InvalidDataException($"Line {lineNumber}: range ends before it starts.");
        }

        return Enumerable.Range(first, last - first + 1)
            .Select(e => new WatchOrderEntry(show, season, e, null, showYear, SeriesYear: showYear)).ToList();
    }

    /// <summary>"tvdb: S01E01-E13", or with another show's name in front: "tvdb: Some Show (2001) S03E01-E13".</summary>
    private static List<WatchOrderEntry> Tvdb(string part, string? show, int? showYear, int lineNumber)
    {
        if (TvdbRegex().Match(part) is not { Success: true } m || CodeRegex().Match(m.Groups[2].Value) is not { Success: true } code)
        {
            throw new InvalidDataException($"Line {lineNumber}: expected '| tvdb: S01E01-E13'.");
        }

        if (m.Groups[1].Success)
        {
            (show, showYear) = SplitYear(m.Groups[1].Value);
        }

        return Expand(code, show ?? throw new InvalidDataException($"Line {lineNumber}: 'tvdb:' on a movie needs the show's name."), showYear, lineNumber);
    }

    private static int Int(Group g) => int.Parse(g.Value, CultureInfo.InvariantCulture);

    private static (string Name, int? Year) SplitYear(string value) =>
        NameYearRegex().Match(value) is { Success: true } m
            ? (m.Groups[1].Value, Int(m.Groups[2]))
            : (value, null);

    /// <summary>
    /// The lists shipped inside the plugin, by file key (e.g. "batman-tas-fan-order").
    /// </summary>
    public static IReadOnlyDictionary<string, WatchOrderList> Embedded => EmbeddedByKey.Value;

    private static readonly Lazy<IReadOnlyDictionary<string, WatchOrderList>> EmbeddedByKey = new(() =>
    {
        const string Marker = ".Lists.";
        var assembly = typeof(BuiltInLists).Assembly;
        return assembly.GetManifestResourceNames()
            .Where(n => n.Contains(Marker, StringComparison.Ordinal) && n.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(
                n => n[(n.IndexOf(Marker, StringComparison.Ordinal) + Marker.Length)..^".txt".Length],
                n => Parse(Read(assembly, n)),
                StringComparer.OrdinalIgnoreCase);
    });

    /// <summary>
    /// The lists in effect: the embedded ones, each replaced by a downloaded copy in
    /// <paramref name="downloadFolder"/> when one exists and parses (see <see cref="ListDownloader"/>),
    /// plus any list that only exists as a download. Sorted by playlist name.
    /// </summary>
    public static IReadOnlyList<WatchOrderList> Load(string? downloadFolder) =>
        LoadByKey(downloadFolder).Values.OrderBy(l => l.PlaylistName, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The lists in effect, by file key (embedded, replaced by valid downloaded copies).</summary>
    public static Dictionary<string, WatchOrderList> LoadByKey(string? downloadFolder)
    {
        var lists = new Dictionary<string, WatchOrderList>(Embedded, StringComparer.OrdinalIgnoreCase);
        if (downloadFolder is not null && Directory.Exists(downloadFolder))
        {
            foreach (var file in Directory.EnumerateFiles(downloadFolder, "*.txt"))
            {
                try
                {
                    lists[Path.GetFileNameWithoutExtension(file)] = Parse(File.ReadAllText(file));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    // A bad download never replaces a good list.
                }
            }
        }

        return lists;
    }

    /// <summary>Where downloaded list updates live: the plugin's data folder on the server.</summary>
    public static string? DownloadFolder =>
        Plugin.Instance?.DataFolderPath is { } data ? Path.Combine(data, "lists") : null;

    private static string Read(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
