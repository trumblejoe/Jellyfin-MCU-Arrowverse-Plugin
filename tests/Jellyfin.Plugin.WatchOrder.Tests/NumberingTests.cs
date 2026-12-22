using Jellyfin.Plugin.WatchOrder.Sources;
using Jellyfin.Plugin.WatchOrder.Sync;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.WatchOrder.Tests;

// Which numbering a library's files use. Sample data is made up.
public class NumberingTests
{
    private static readonly WatchOrderList List = BuiltInLists.Parse(
        "playlist: X\n@ Show A (2001)\nS01E01-E04 | tvdb: S01E01-E03\nmovie: Film (2003)\n@ Show A (2001)\nS02E01-E02\nS00E01 | tvdb: S00E05");

    private static Series Show(string name, bool nitrate = false)
    {
        var show = new Series { Id = Guid.NewGuid(), Name = name, ProductionYear = 2001 };
        if (nitrate)
        {
            show.SetProviderId(DatabaseIds.NitrateProvider, "tv-0a1b2c3d");
        }

        return show;
    }

    private static IEnumerable<Episode> Eps(Series s, int season, params int[] numbers) =>
        numbers.Select(n => new Episode { Id = Guid.NewGuid(), SeriesId = s.Id, ParentIndexNumber = season, IndexNumber = n, Name = "x" });

    private static string Codes(WatchOrderList list, IEnumerable<Series> shows, IEnumerable<Episode> episodes, params Movie[] movies) =>
        string.Join(" ", new LibraryMatcher(shows, episodes, movies, "").Resolve(list).Entries
            .Select(e => e.IsEpisode ? $"{e.SeriesName![^1]}{e.Season}x{e.Episode}" : "film"));

    private const string Nitrate = "A1x1 A1x2 A1x3 A1x4 film A2x1 A2x2 A0x1";
    private const string Tvdb = "A1x1 A1x2 A1x3 film A2x1 A2x2 A0x5";

    [Fact]
    public void An_episode_only_one_numbering_has_decides()
    {
        var show = Show("Show A");
        Assert.Equal(Nitrate, Codes(List, [show], Eps(show, 1, 1, 2, 3, 4)));
        Assert.Equal(Nitrate, Codes(List, [show], Eps(show, 1, 4)));
    }

    [Fact]
    public void A_complete_library_in_TheTVDBs_numbers_keeps_them_even_with_a_Nitrate_id()
    {
        var show = Show("Show A", nitrate: true);
        Assert.Equal(Tvdb, Codes(List, [show], Eps(show, 1, 1, 2, 3)));
    }

    [Fact]
    public void An_incomplete_library_follows_Nitrate_if_identified_there()
    {
        var (known, other) = (Show("Show A", nitrate: true), Show("Show A"));
        Assert.Equal(Nitrate, Codes(List, [known], Eps(known, 1, 1, 2)));
        Assert.Equal(Tvdb, Codes(List, [other], Eps(other, 1, 1, 2)));
    }

    [Fact]
    public void Without_the_show_the_list_stays_as_written() => Assert.Equal(Nitrate, Codes(List, [], []));

    [Fact]
    public void Seasons_filed_under_another_show_are_found_there()
    {
        var list = BuiltInLists.Parse("playlist: X\n@ Show B (2004)\nS01E01-E02 | tvdb: Show A (2001) S03E01-E02");
        var (a, b) = (Show("Show A"), new Series { Id = Guid.NewGuid(), Name = "Show B", ProductionYear = 2004 });

        Assert.Equal("A3x1 A3x2", Codes(list, [a], Eps(a, 3, 1, 2)));
        Assert.Equal("B1x1 B1x2", Codes(list, [a, b], Eps(b, 1, 1)));
        Assert.Equal("A3x1 A3x2", Codes(list, [a, b], Eps(a, 3, 1)));
    }

    [Fact]
    public void Specials_follow_the_id_unless_a_number_only_TheTVDB_has_is_there()
    {
        var list = BuiltInLists.Parse("playlist: X\n@ Show A (2001)\nS00E01-E02 | tvdb: S00E02-E03");
        var (known, other) = (Show("Show A", nitrate: true), Show("Show A"));

        Assert.Equal("A0x1 A0x2", Codes(list, [known], Eps(known, 0, 1, 2)));
        Assert.Equal("A0x2 A0x3", Codes(list, [known], Eps(known, 0, 1, 2, 3)));
        Assert.Equal("A0x2 A0x3", Codes(list, [other], Eps(other, 0, 1, 2)));
    }

    [Fact]
    public void A_film_filed_as_a_special_is_used_only_without_the_film()
    {
        var list = BuiltInLists.Parse("playlist: X\nmovie: Film (2003) | tvdb: Show A (2001) S00E02");
        var show = Show("Show A");
        var film = new Movie { Id = Guid.NewGuid(), Name = "Film", ProductionYear = 2003 };

        Assert.Equal("A0x2", Codes(list, [show], Eps(show, 0, 2)));
        Assert.Equal("film", Codes(list, [show], Eps(show, 0, 2), film));
        Assert.Equal("film", Codes(list, [show], []));
    }

    [Fact]
    public void Specials_can_be_numbered_unlike_the_rest_of_the_show()
    {
        var show = Show("Show A");

        Assert.Equal("A1x1 A1x2 A1x3 A1x4 film A2x1 A2x2 A0x5", Codes(List, [show], Eps(show, 1, 4).Concat(Eps(show, 0, 5))));
    }

    [Fact]
    public void Specials_use_the_numbering_most_of_them_fit()
    {
        var list = BuiltInLists.Parse("playlist: X\n@ Show A (2001)\nS00E02 | tvdb: S00E04\nS00E03 | tvdb: S00E09\nS00E06 | tvdb: S00E20");
        var show = Show("Show A", nitrate: true);

        Assert.Equal("A0x2 A0x3 A0x6", Codes(list, [show], Eps(show, 0, 1, 2, 3, 4, 5, 6))); // has a 4 too
        Assert.Equal("A0x4 A0x9 A0x20", Codes(list, [show], Eps(show, 0, 4, 6, 9, 20)));
        Assert.Equal("A0x4 A0x9 A0x20", Codes(list, [show], Eps(show, 0, [.. Enumerable.Range(1, 25)])));
    }
}
