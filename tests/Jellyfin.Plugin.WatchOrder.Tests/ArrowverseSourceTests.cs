using Jellyfin.Plugin.WatchOrder.Sources;

namespace Jellyfin.Plugin.WatchOrder.Tests;

// Sample data is made up. Never paste real guide content (titles) into tests.
public class ArrowverseSourceTests
{
    private static string Row(int order, string series, string code, string date) =>
        $"""
         <tr class="episode x"> <td>{order}</td> <td>{series}</td> <td>{code}</td> <td>Placeholder</td> <td>{date}</td> <td> <a href=./x>link</a> </td> </tr>
         """;

    private static string Page(params string[] rows) =>
        $"<table id=episode-list><thead><tr><th>#</th></tr></thead><tbody>{string.Join("\n", rows)}</tbody></table>";

    [Fact]
    public void Parses_rows_in_site_order()
    {
        var list = ArrowverseSource.Parse(Page(
            Row(2, "Show B", "S01E01", "October 17, 2012"),
            Row(1, "Show A", "S02E05", "October 10, 2012")));

        Assert.Equal("Arrowverse", list.PlaylistName);
        Assert.Collection(
            list.Entries,
            e => Assert.Equal(("Show A", 2, 5, 2012), (e.SeriesName, e.Season, e.Episode, e.Year)),
            e => Assert.Equal(("Show B", 1, 1, 2012), (e.SeriesName, e.Season, e.Episode, e.Year)));
    }

    [Fact]
    public void Decodes_html_entities_in_show_names()
    {
        var list = ArrowverseSource.Parse(Page(Row(1, "Hero &amp; Friend", "S01E01", "January 01, 2020")));

        Assert.Equal("Hero & Friend", list.Entries[0].SeriesName);
    }

    [Fact]
    public void Never_reads_the_name_column()
    {
        var list = ArrowverseSource.Parse(Page(Row(1, "Show A", "S01E01", "January 01, 2020")));

        Assert.Null(list.Entries[0].MovieTitle);
        Assert.True(list.Entries[0].IsEpisode);
    }

    [Fact]
    public void Skips_rows_with_malformed_episode_codes()
    {
        var list = ArrowverseSource.Parse(Page(
            Row(1, "Show A", "S01E01", "January 01, 2020"),
            Row(2, "Show A", "S05E0?", "January 08, 2020")));

        Assert.Single(list.Entries);
    }

    [Fact]
    public void Throws_when_layout_changes_so_playlist_is_left_alone()
    {
        Assert.Throws<InvalidDataException>(() => ArrowverseSource.Parse("<html><body>redesigned</body></html>"));
    }

    private static List<WatchOrderEntry> Season(string show, int season, params int[] episodes) =>
        episodes.Select(e => new WatchOrderEntry(show, season, e, null, 2020)).ToList();

    [Fact]
    public void Legends_season_5_is_renumbered_with_its_crossover_episode()
    {
        List<WatchOrderEntry> guide =
        [
            .. Season("Arrow", 8, 8), .. Season("Batwoman", 1, 10),
            .. Season("DC's Legends of Tomorrow", 5, [.. Enumerable.Range(1, 14)])
        ];

        var fixedList = ArrowverseSource.Build(guide).Entries;

        Assert.Equal(("DC's Legends of Tomorrow", 5, 1), (fixedList[1].SeriesName, fixedList[1].Season, fixedList[1].Episode)); // right after Arrow
        Assert.Equal(Enumerable.Range(1, 15), fixedList.Where(e => e.Season == 5).Select(e => e.Episode!.Value));
        Assert.Equal(("Batwoman", 2), (fixedList[2].SeriesName, fixedList[3].Episode));
        Assert.Equal(fixedList, ArrowverseSource.Build(fixedList).Entries); // applying it again changes nothing
    }

    [Fact]
    public void A_corrected_guide_is_left_alone()
    {
        List<WatchOrderEntry> guide =
        [
            .. Season("Arrow", 8, 8), .. Season("DC's Legends of Tomorrow", 5, [.. Enumerable.Range(1, 15)]), .. Season("Stargirl", 1, 10, 11, 12, 13)
        ];

        Assert.Equal(guide, ArrowverseSource.Build(guide).Entries);
    }

    [Fact]
    public void Stargirl_gets_its_skipped_episode_back_and_loses_the_repeats()
    {
        var list = ArrowverseSource.Build(Season("Stargirl", 1, 7, 8, 8, 9, 10, 12, 12, 13, 13));

        Assert.Equal([7, 8, 9, 10, 11, 12, 13], list.Entries.Select(e => e.Episode!.Value));
    }
}
