using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.WatchOrder.Sources;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.WatchOrder.Sync;

/// <summary>
/// Maps watch-order entries to items that actually exist (not virtual/missing) in the library.
/// Shows and movies match by database id (Nitrate, TheTVDB, TMDB or IMDb, in that order) where one is known, which works
/// whatever the library calls them, and otherwise by name: episodes on show name + season + episode
/// number, movies on title + year. Movies are looked for in the Movies library first, then among
/// shows' specials (a movie filed as Season 0 of a series). A Series Alias beats both.
/// </summary>
public sealed partial class LibraryMatcher
{
    private readonly Dictionary<string, List<Series>> _seriesByName = new();
    private readonly Dictionary<(Guid SeriesId, int Season, int Episode), Guid> _episodes = new();
    private readonly Dictionary<string, List<Movie>> _moviesByTitle = new();
    private readonly Dictionary<string, List<Special>> _specialsByTitle = new();
    private readonly Dictionary<string, (string Name, int? Year)> _aliases;
    private readonly Dictionary<(string, string), Series> _seriesById = new();
    private readonly Dictionary<(string, string), Movie> _moviesById = new();
    private readonly Dictionary<string, Guid> _specialsByImdb = new(StringComparer.OrdinalIgnoreCase);
    private readonly IdStore _ids;

    /// <summary>
    /// How far a show's year may be from the year a list gives ("@ Show (2003)"). Premiere dates
    /// vary by country (Battlestar Galactica: 2003 miniseries, 2004 UK, 2005 US), while
    /// same-named shows from different eras (Doctor Who 2005 vs 2023) stay far apart.
    /// </summary>
    private const int ShowYearTolerance = 2;

    /// <param name="user">
    /// Only match what this user may see (library access and parental controls); null = everything.
    /// </param>
    public LibraryMatcher(ILibraryManager libraryManager, string aliasText, IdStore ids, User? user = null)
        : this(
            libraryManager.GetItemList(Query(user, BaseItemKind.Series, null)).OfType<Series>(),
            libraryManager.GetItemList(Query(user, BaseItemKind.Episode, false)).OfType<Episode>(),
            libraryManager.GetItemList(Query(user, BaseItemKind.Movie, false)).OfType<Movie>(),
            aliasText,
            ids)
    {
    }

    private static InternalItemsQuery Query(User? user, BaseItemKind kind, bool? isVirtual) => new(user)
    {
        IncludeItemTypes = [kind],
        Recursive = true,
        IsVirtualItem = isVirtual,

        // With a user set, Jellyfin merges copies of a show in two libraries into one, which could
        // keep the series from one copy and its episodes from the other.
        GroupByPresentationUniqueKey = false
    };

    /// <summary>Builds the matcher from given items (the library, or test data).</summary>
    internal LibraryMatcher(IEnumerable<Series> allSeries, IEnumerable<Episode> allEpisodes, IEnumerable<Movie> allMovies, string aliasText, IdStore? ids = null)
    {
        _ids = ids ?? IdStore.Empty;
        _aliases = ParseAliases(aliasText);

        foreach (var s in allSeries)
        {
            AddIds(_seriesById, s);
            Add(_seriesByName, Normalize(s.Name), s);
            if (!string.IsNullOrWhiteSpace(s.OriginalTitle))
            {
                Add(_seriesByName, Normalize(s.OriginalTitle), s);
            }
        }

        foreach (var e in allEpisodes)
        {
            if (e.ParentIndexNumber is not { } season || e.IndexNumber is not { } first)
            {
                continue;
            }

            // A single file can cover several episodes (e.g. S01E01-E02).
            var last = e.IndexNumberEnd is { } end && end >= first ? end : first;
            for (var n = first; n <= last; n++)
            {
                _episodes.TryAdd((e.SeriesId, season, n), e.Id);
            }

            // Specials can be movies filed under a show (e.g. a series' feature film).
            if (season == 0)
            {
                if (e.TryGetProviderId(MetadataProvider.Imdb, out var imdb))
                {
                    _specialsByImdb.TryAdd(imdb, e.Id);
                }

                Add(_specialsByTitle, Normalize(e.Name), new Special(e.Id, e.PremiereDate?.Year ?? e.ProductionYear));
            }
        }

        foreach (var m in allMovies)
        {
            AddIds(_moviesById, m);
            Add(_moviesByTitle, Normalize(m.Name), m);
            if (!string.IsNullOrWhiteSpace(m.OriginalTitle))
            {
                Add(_moviesByTitle, Normalize(m.OriginalTitle), m);
            }
        }
    }

    /// <summary>Show names from the guide that have no matching series in the library.</summary>
    public HashSet<string> MissingSeries { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Guid? Match(WatchOrderEntry entry)
    {
        if (entry.IsEpisode)
        {
            var series = FindSeries(entry);
            if (series is null)
            {
                MissingSeries.Add(entry.SeriesName!);
                return null;
            }

            return _episodes.TryGetValue((series.Id, entry.Season!.Value, entry.Episode!.Value), out var id) ? id : null;
        }

        if (entry.MovieTitle is null)
        {
            return null;
        }

        var ids = entry.Ids ?? _ids.Movie(entry.MovieTitle, entry.Year);
        if (ById(_moviesById, ids) is { } movie)
        {
            return movie.Id;
        }

        if (ids?.Imdb is { } imdb && _specialsByImdb.TryGetValue(imdb, out var special))
        {
            return special;
        }

        var titles = new[] { entry.MovieTitle }.Concat(entry.MovieAltTitles ?? []).Select(Normalize).Distinct().ToList();

        // Movies library first, then movies filed as a show's specials (Season 0).
        return titles.Select(t => Pick(_moviesByTitle, t, entry.Year, m => m.ProductionYear, m => m.Id, m => !IsAnother(m, ids))).FirstOrDefault(id => id is not null)
            ?? titles.Select(t => Pick(_specialsByTitle, t, entry.Year, s => s.Year, s => s.Id)).FirstOrDefault(id => id is not null);
    }

    /// <summary>
    /// The list in the numbering this library uses. Lists follow the Nitrate database; where a line
    /// also gives TheTVDB's numbers, those are used for a show whose files are numbered that way.
    /// </summary>
    public WatchOrderList Resolve(WatchOrderList list)
    {
        var both = list.Entries.Select(e => e.Numberings).OfType<TwoNumberings>().Distinct().ToList();
        if (both.Count == 0)
        {
            return list;
        }

        // One answer per show, from all its lines: one season alone may not tell. Its specials get
        // their own, since they're often numbered from elsewhere; if they don't tell, they go with the rest.
        var tvdb = new HashSet<TwoNumberings>();
        foreach (var show in both.GroupBy(b => b.Nitrate[0] is var e && e.IsEpisode ? (e.SeriesName, e.SeriesYear) : (e.MovieTitle, e.Year)))
        {
            bool? regular = null;
            foreach (var part in show.GroupBy(b => b.Tvdb.All(e => e.Season == 0)).OrderBy(p => p.Key))
            {
                var uses = UsesTvdb(part.SelectMany(b => b.Nitrate).ToList(), part.SelectMany(b => b.Tvdb).ToList(), regular);
                regular = uses;
                if (uses)
                {
                    tvdb.UnionWith(part);
                }
            }
        }

        var entries = new List<WatchOrderEntry>();
        foreach (var e in list.Entries)
        {
            if (e.Numberings is not { } b || !tvdb.Contains(b))
            {
                entries.Add(e);
            }
            else if (ReferenceEquals(e, b.Nitrate[0]))
            {
                entries.AddRange(b.Tvdb);
                Break(e);
            }
            else
            {
                Break(e);
            }
        }

        return list with { Entries = entries };

        // A break follows its line's last episode, whichever way the line is numbered.
        void Break(WatchOrderEntry e)
        {
            if (e.BreakAfter is { } pause)
            {
                entries[^1] = entries[^1] with { BreakAfter = pause };
            }
        }
    }

    private bool UsesTvdb(List<WatchOrderEntry> nitrate, List<WatchOrderEntry> tvdb, bool? regular)
    {
        if (!nitrate[0].IsEpisode)
        {
            // A film that may be filed as a show's special, or as a show of its own.
            return Match(nitrate[0]) is null && Places(tvdb).Any(_episodes.ContainsKey);
        }

        if (FindSeries(nitrate[0]) is not { } show)
        {
            return FindSeries(tvdb[0]) is not null;
        }

        var (ours, theirs) = (Places(nitrate).ToHashSet(), Places(tvdb).ToHashSet());
        var identified = show.TryGetProviderId(DatabaseIds.NitrateProvider, out var nitrateId) && !string.IsNullOrWhiteSpace(nitrateId);
        if (theirs.All(p => p.Season == 0))
        {
            if (!identified && regular != false)
            {
                return true;
            }

            // The numbering more of the specials fit; on a tie, a number only TheTVDB has settles it.
            var (fitOurs, fitTheirs) = (ours.Count(_episodes.ContainsKey), theirs.Count(_episodes.ContainsKey));
            return fitTheirs != fitOurs ? fitTheirs > fitOurs : theirs.Except(ours).Any(_episodes.ContainsKey) || regular == true;
        }

        // Episodes only one numbering has settle it. Specials don't: a number there can be anything.
        if (ours.Except(theirs).Any(p => p.Season > 0 && _episodes.ContainsKey(p)))
        {
            return false;
        }

        if (theirs.Except(ours).Any(p => p.Season > 0 && _episodes.ContainsKey(p)))
        {
            return true;
        }

        // Every episode TheTVDB counts and none beyond: a complete library in its numbers. An
        // incomplete one is taken to follow Nitrate if the show was identified there.
        return !identified || theirs.Where(p => p.Season > 0).All(_episodes.ContainsKey);
    }

    private IEnumerable<(Guid SeriesId, int Season, int Episode)> Places(IEnumerable<WatchOrderEntry> entries) =>
        entries.Select(e => (Show: FindSeries(e), e)).Where(x => x.Show is not null).Select(x => (x.Show!.Id, x.e.Season!.Value, x.e.Episode!.Value));

    /// <summary>
    /// The item with this title, if any. With a year, the item's year must be within one
    /// (the same title can exist across decades, e.g. remakes); unknown years are allowed.
    /// </summary>
    private static Guid? Pick<T>(Dictionary<string, List<T>> byTitle, string title, int? year, Func<T, int?> yearOf, Func<T, Guid> idOf, Func<T, bool>? allowed = null)
    {
        if (!byTitle.TryGetValue(title, out var all))
        {
            return null;
        }

        var candidates = allowed is null ? all : all.Where(allowed).ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        if (year is null)
        {
            return idOf(candidates[0]);
        }

        return candidates
            .Where(c => yearOf(c) is null || Math.Abs(yearOf(c)!.Value - year.Value) <= 1)
            .OrderBy(c => yearOf(c) is null ? 99 : Math.Abs(yearOf(c)!.Value - year.Value))
            .Select(c => (Guid?)idOf(c))
            .FirstOrDefault();
    }

    private sealed record Special(Guid Id, int? Year);

    /// <summary>Whether the library has this entry's show (strict premiere year if the list gives one).</summary>
    public bool HasSeries(WatchOrderEntry entry) => FindSeries(entry) is not null;

    /// <summary>The entry's show: by alias if there's one, else by database id, else by name.</summary>
    private Series? FindSeries(WatchOrderEntry entry)
    {
        var name = entry.SeriesName!;
        if (!_aliases.ContainsKey(Normalize(name)) && ById(_seriesById, _ids.Show(name, entry.SeriesYear, entry.Year)) is { } series)
        {
            return series;
        }

        return entry.SeriesYear is { } premiered ? FindSeriesPremiered(name, premiered) : FindSeries(name, entry.Year);
    }

    /// <summary>The ids in the order they're tried: Nitrate first, as the lists follow its numbering.</summary>
    private static IEnumerable<(string Provider, string Id)> Keys(DatabaseIds ids)
    {
        if (ids.Nitrate is { } nitrate)
        {
            yield return (DatabaseIds.NitrateProvider, nitrate.ToLowerInvariant());
        }

        if (ids.Tvdb is { } tvdb)
        {
            yield return (nameof(MetadataProvider.Tvdb), tvdb.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (ids.Tmdb is { } tmdb)
        {
            yield return (nameof(MetadataProvider.Tmdb), tmdb.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (ids.Imdb is { } imdb)
        {
            yield return (nameof(MetadataProvider.Imdb), imdb.ToLowerInvariant());
        }
    }

    private static T? ById<T>(Dictionary<(string, string), T> byId, DatabaseIds? ids)
        where T : class =>
        ids is null ? null : Keys(ids).Select(k => byId.GetValueOrDefault(k)).FirstOrDefault(i => i is not null);

    private static void AddIds<T>(Dictionary<(string, string), T> byId, T item)
        where T : BaseItem
    {
        foreach (var provider in new[] { nameof(MetadataProvider.Tvdb), nameof(MetadataProvider.Tmdb), nameof(MetadataProvider.Imdb), DatabaseIds.NitrateProvider })
        {
            if (item.TryGetProviderId(provider, out var id) && !string.IsNullOrWhiteSpace(id))
            {
                byId.TryAdd((provider, id.Trim().ToLowerInvariant()), item);
            }
        }
    }

    /// <summary>
    /// Whether a movie with the right title is known to be a different one. It has already failed to
    /// match by id, so having an id from the same database means the ids differ. TheTVDB's isn't used:
    /// few libraries have it for movies.
    /// </summary>
    private static bool IsAnother(Movie movie, DatabaseIds? ids) =>
        ids is not null
        && ((ids.Tmdb is not null && movie.TryGetProviderId(MetadataProvider.Tmdb, out var tmdb) && !string.IsNullOrWhiteSpace(tmdb))
            || (ids.Imdb is not null && movie.TryGetProviderId(MetadataProvider.Imdb, out var imdb) && !string.IsNullOrWhiteSpace(imdb))
            || (ids.Nitrate is not null && movie.TryGetProviderId(DatabaseIds.NitrateProvider, out var nitrate) && !string.IsNullOrWhiteSpace(nitrate)));

    /// <summary>
    /// Strict lookup for a built-in list's "@ Show (2023)": only a series whose year is within
    /// <see cref="ShowYearTolerance"/> of that matches, never a same-named series from another era.
    /// A Series Alias wins over the list's year: "Show (2003) = Other Name (2005)" uses 2005, and an
    /// alias without a year accepts the named series whatever its year.
    /// </summary>
    private Series? FindSeriesPremiered(string siteName, int premiered)
    {
        if (_aliases.TryGetValue(Normalize(siteName), out var alias))
        {
            if (alias.Year is null)
            {
                return _seriesByName.TryGetValue(alias.Name, out var named) ? named[0] : null;
            }

            premiered = alias.Year.Value;
        }

        var name = alias.Name ?? Normalize(siteName);
        return _seriesByName.TryGetValue(name, out var candidates)
            ? candidates
                .Select(s => (Series: s, Distance: YearsOf(s).Select(y => Math.Abs(y - premiered)).DefaultIfEmpty(int.MaxValue).Min()))
                .Where(c => c.Distance <= ShowYearTolerance)
                .OrderBy(c => c.Distance)
                .Select(c => c.Series)
                .FirstOrDefault()
            : null;
    }

    /// <summary>
    /// Every year a series is known by: a year in its name ("Battlestar Galactica (2003)"), its
    /// premiere date, and its production year.
    /// </summary>
    private static IEnumerable<int> YearsOf(Series s)
    {
        foreach (var title in new[] { s.Name, s.OriginalTitle })
        {
            if (title is not null && NameYear().Match(title) is { Success: true } m)
            {
                yield return int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        if (s.PremiereDate is { } premiere)
        {
            yield return premiere.Year;
        }

        if (s.ProductionYear is { } production)
        {
            yield return production;
        }
    }

    [GeneratedRegex(@"\((\d{4})\)\s*$")]
    private static partial Regex NameYear();

    private Series? FindSeries(string siteName, int? year)
    {
        if (_aliases.TryGetValue(Normalize(siteName), out var alias) && alias.Year is { } aliasYear)
        {
            // The alias names a specific year's series; use it as-is.
            return FindSeriesPremiered(siteName, aliasYear);
        }

        var name = alias.Name ?? Normalize(siteName);
        if (!_seriesByName.TryGetValue(name, out var candidates))
        {
            return null;
        }

        if (candidates.Count == 1 || year is null)
        {
            return candidates[0];
        }

        // Several shows share the name (e.g. two series called "The Flash"):
        // pick the newest one that had started by the time this episode aired.
        return candidates
                   .Where(s => s.ProductionYear is not null && s.ProductionYear <= year)
                   .OrderByDescending(s => s.ProductionYear)
                   .FirstOrDefault()
               ?? candidates[0];
    }

    /// <summary>
    /// "Name on guide = Name in Jellyfin" lines. A year on the right ("Doctor Who (2005)") is kept,
    /// so an alias can pick one of several same-named shows; a year on the left is ignored.
    /// </summary>
    private static Dictionary<string, (string Name, int? Year)> ParseAliases(string text)
    {
        var map = new Dictionary<string, (string Name, int? Year)>();
        foreach (var line in (text ?? string.Empty).Split('\n'))
        {
            var parts = line.Split('=', 2);
            if (parts.Length == 2 && Normalize(parts[0]).Length > 0 && Normalize(parts[1]).Length > 0)
            {
                var target = parts[1].Trim();
                int? year = NameYear().Match(target) is { Success: true } m
                    ? int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)
                    : null;
                map[Normalize(parts[0])] = (Normalize(target), year);
            }
        }

        return map;
    }

    private static void Add<T>(Dictionary<string, List<T>> map, string key, T item)
    {
        if (key.Length == 0)
        {
            return;
        }

        if (!map.TryGetValue(key, out var list))
        {
            map[key] = list = [];
        }

        if (!list.Contains(item))
        {
            list.Add(item);
        }
    }

    [GeneratedRegex(@"\(\d{4}\)\s*$")]
    private static partial Regex TrailingYear();

    /// <summary>
    /// "Marvel's Agents of S.H.I.E.L.D." and "Agents of SHIELD" → "agentsofshield";
    /// "The Flash (2014)" → "theflash"; "Superman &amp; Lois" → "supermanandlois".
    /// </summary>
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var s = System.Net.WebUtility.HtmlDecode(value).Trim().ToLowerInvariant();
        s = TrailingYear().Replace(s, string.Empty).Trim();
        s = s.Replace("&", " and ", StringComparison.Ordinal)
             .Replace('’', '\'');
        foreach (var prefix in new[] { "marvel's ", "marvel studios' ", "dc's " })
        {
            if (s.StartsWith(prefix, StringComparison.Ordinal))
            {
                s = s[prefix.Length..];
            }
        }

        var sb = new StringBuilder(s.Length);
        foreach (var c in s.Normalize(NormalizationForm.FormD))
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }
}
