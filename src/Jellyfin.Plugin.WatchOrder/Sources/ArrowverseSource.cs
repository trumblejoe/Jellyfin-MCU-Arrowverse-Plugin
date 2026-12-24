using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.WatchOrder.Sync;

namespace Jellyfin.Plugin.WatchOrder.Sources;

/// <summary>
/// Reads https://arrowverse.info/ — a single HTML table already in viewing order.
/// Columns: #, Series, Episode (SxxEyy), Name, Original Air Date, Source.
/// The Name column is never read.
/// </summary>
public static partial class ArrowverseSource
{
    public const string Url = "https://arrowverse.info/";

    public const string PlaylistName = "Arrowverse";

    public const string Description =
        "Every Arrowverse episode in the order it first aired, with the shows interleaved so crossover episodes play in the right place. " +
        "Order from arrowverse.info; updated automatically.";

    [GeneratedRegex("<tr class=\"episode [^\"]*\">(.*?)</tr>", RegexOptions.Singleline)]
    private static partial Regex RowRegex();

    [GeneratedRegex("<td>(.*?)</td>", RegexOptions.Singleline)]
    private static partial Regex CellRegex();

    [GeneratedRegex(@"^S(\d+)E(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex CodeRegex();

    public static WatchOrderList Parse(string html)
    {
        var entries = new List<(int Order, WatchOrderEntry Entry)>();
        foreach (Match row in RowRegex().Matches(html))
        {
            var cells = CellRegex().Matches(row.Groups[1].Value);
            if (cells.Count < 5)
            {
                continue;
            }

            var code = CodeRegex().Match(cells[2].Groups[1].Value.Trim());
            if (!code.Success || !int.TryParse(cells[0].Groups[1].Value.Trim(), CultureInfo.InvariantCulture, out var order))
            {
                continue;
            }

            DateOnly? date = DateTime.TryParse(cells[4].Groups[1].Value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var aired)
                ? DateOnly.FromDateTime(aired)
                : null;

            entries.Add((order, new WatchOrderEntry(
                SeriesName: WebUtility.HtmlDecode(cells[1].Groups[1].Value.Trim()),
                Season: int.Parse(code.Groups[1].Value, CultureInfo.InvariantCulture),
                Episode: int.Parse(code.Groups[2].Value, CultureInfo.InvariantCulture),
                MovieTitle: null,
                Year: date?.Year) { Aired = date }));
        }

        if (entries.Count == 0)
        {
            throw new InvalidDataException("arrowverse.info returned no episode rows; the page layout may have changed.");
        }

        return new WatchOrderList(PlaylistName, entries.OrderBy(e => e.Order).Select(e => e.Entry).ToList());
    }

    /// <summary>
    /// The playlist from the guide's entries (freshly parsed or from a backup), with the guide's
    /// known numbering mistakes put right. Each fix looks for the mistake first, so it does nothing
    /// once the guide is corrected, or when it has already been applied.
    /// </summary>
    public static WatchOrderList Build(IReadOnlyList<WatchOrderEntry> entries)
    {
        var list = entries.ToList();
        FixLegendsSeason5(list);
        FixStargirlSeason1(list);
        return new WatchOrderList(PlaylistName, list.Distinct().ToList()) { Description = Description };
    }

    /// <summary>
    /// The guide numbers Legends of Tomorrow season 5 without its crossover episode, which TheTVDB
    /// counts as S05E01, so every code is one too low. Shift them, and put the crossover episode
    /// where it aired: right after Arrow S08E08.
    /// </summary>
    private static void FixLegendsSeason5(List<WatchOrderEntry> list)
    {
        bool IsSeason5(WatchOrderEntry e) => e.Season == 5 && Is(e, "legendsoftomorrow");
        var season = list.Where(IsSeason5).ToList();
        var crossover = list.FindIndex(e => Is(e, "arrow") && e is { Season: 8, Episode: 8 });
        if (crossover < 0 || !season.Select(e => e.Episode!.Value).Order().SequenceEqual(Enumerable.Range(1, 14)))
        {
            return;
        }

        for (var i = 0; i < list.Count; i++)
        {
            if (IsSeason5(list[i]))
            {
                list[i] = list[i] with { Episode = list[i].Episode + 1 };
            }
        }

        list.Insert(crossover + 1, season[0] with { Episode = 1, Year = list[crossover].Year, Aired = list[crossover].Aired });
    }

    /// <summary>The guide lists Stargirl S01E12 twice and S01E11 never; the first one is E11.</summary>
    private static void FixStargirlSeason1(List<WatchOrderEntry> list)
    {
        bool IsEpisode(WatchOrderEntry e, int number) => e.Season == 1 && e.Episode == number && Is(e, "stargirl");
        if (!list.Exists(e => IsEpisode(e, 11)) && list.Count(e => IsEpisode(e, 12)) == 2)
        {
            var first = list.FindIndex(e => IsEpisode(e, 12));
            list[first] = list[first] with { Episode = 11 };
        }
    }

    private static bool Is(WatchOrderEntry entry, string show) =>
        entry.IsEpisode && LibraryMatcher.Normalize(entry.SeriesName) == show;
}
