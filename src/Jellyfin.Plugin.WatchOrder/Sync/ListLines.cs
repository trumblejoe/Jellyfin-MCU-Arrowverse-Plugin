using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.WatchOrder.Sources;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.WatchOrder.Sync;

/// <summary>Library items written as the lines of a list file: what the settings page's editor works with.</summary>
public static partial class ListLines
{
    [GeneratedRegex(@"\s*\(\d{4}\)\s*$")]
    private static partial Regex TrailingYear();

    /// <summary>"@ Some Show (2014)".</summary>
    public static string Show(Series s) =>
        "@ " + Named(s.Name, s.PremiereDate?.Year ?? s.ProductionYear);

    /// <summary>"movie: Some Movie (1993) | tmdb:123 | imdb:tt0000456".</summary>
    public static string Movie(Movie m)
    {
        // "|" separates the parts of the line.
        var line = "movie: " + Named(m.Name.Replace('|', ' '), m.ProductionYear ?? m.PremiereDate?.Year);
        if (m.TryGetProviderId(MetadataProvider.Tmdb, out var tmdb) && int.TryParse(tmdb, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id < 1_000_000_000)
        {
            line += " | tmdb:" + id.ToString(CultureInfo.InvariantCulture);
        }

        if (m.TryGetProviderId(MetadataProvider.Imdb, out var imdb) && imdb.StartsWith("tt", StringComparison.Ordinal) && imdb.Length > 2 && imdb[2..].All(char.IsAsciiDigit))
        {
            line += " | imdb:" + imdb;
        }

        return line;
    }

    private static string Named(string name, int? year) =>
        TrailingYear().Replace(name, string.Empty) + (year is { } y ? $" ({y})" : string.Empty);

    /// <summary>"S01E02", or "S01E02-E05".</summary>
    public static string Code(int season, int first, int last) =>
        $"S{season:00}E{first:00}" + (last > first ? $"-E{last:00}" : string.Empty);

    /// <summary>
    /// A playlist's items as list lines, episodes in a row as one range. What a watch order can't
    /// hold (music, home videos, an episode without a number) is counted in <c>Skipped</c>.
    /// </summary>
    public static (List<string> Lines, int Skipped) From(IEnumerable<BaseItem> items, Func<Guid, Series?> seriesOf)
    {
        var lines = new List<string>();
        var skipped = 0;
        string? show = null;
        (int Season, int First, int Last)? run = null;

        void Flush()
        {
            if (run is { } r)
            {
                lines.Add(Code(r.Season, r.First, r.Last));
                run = null;
            }
        }

        foreach (var item in items)
        {
            if (item is Movie m)
            {
                Flush();
                show = null;
                lines.Add(Movie(m));
            }
            else if (item is Episode { ParentIndexNumber: { } season, IndexNumber: { } first } e && seriesOf(e.SeriesId) is { } series)
            {
                var last = Math.Max(first, e.IndexNumberEnd ?? first);
                var header = Show(series);
                if (header != show)
                {
                    Flush();
                    lines.Add(header);
                    show = header;
                }

                if (run is { } r && r.Season == season && r.Last + 1 == first)
                {
                    run = (season, r.First, last);
                }
                else
                {
                    Flush();
                    run = (season, first, last);
                }
            }
            else
            {
                skipped++;
            }
        }

        Flush();
        return (lines, skipped);
    }
}
