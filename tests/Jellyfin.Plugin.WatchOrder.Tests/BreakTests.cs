using Jellyfin.Plugin.WatchOrder.Api;
using Jellyfin.Plugin.WatchOrder.Configuration;
using Jellyfin.Plugin.WatchOrder.Sources;
using Jellyfin.Plugin.WatchOrder.Sync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.WatchOrder.Tests;

// Sample data is made up.
public sealed class BreakTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "watchorder-breaks-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("1 week", 1, BreakUnit.Week, 7)]
    [InlineData("3 days", 3, BreakUnit.Day, 3)]
    [InlineData("3 Months", 3, BreakUnit.Month, 90)]
    [InlineData("", 0, BreakUnit.Day, 0)]
    public void Lengths(string text, int amount, BreakUnit unit, int days)
    {
        var b = ListBreak.Parse(text);
        Assert.Equal(new ListBreak(amount, unit), b);
        Assert.Equal(days, b!.Days);
    }

    [Theory]
    [InlineData("soon")]
    [InlineData("0 days")]
    [InlineData("999 days")]
    [InlineData("1 year")]
    public void Not_a_length(string text) => Assert.Null(ListBreak.Parse(text));

    [Fact]
    public void A_break_follows_the_entry_above_it()
    {
        var list = BuiltInLists.Parse("playlist: P\nbreaks: 2026-12-24\n@ Show A\nS01E01-E02\nbreak: 1 week\nmovie: Movie B (2001)\n");

        Assert.Equal([null, new ListBreak(1, BreakUnit.Week), null], list.Entries.Select(e => e.BreakAfter));
    }

    [Theory]
    [InlineData("break: 1 week\nmovie: Movie B (2001)")]
    [InlineData("movie: Movie B (2001)\nbreak: a while")]
    [InlineData("breaks: soon")]
    public void Bad_breaks_are_refused(string lines) =>
        Assert.Throws<InvalidDataException>(() => BuiltInLists.Parse("playlist: P\n" + lines));

    [Fact]
    public void A_break_stays_after_its_line_in_TheTVDBs_numbering()
    {
        var show = new Series { Id = Guid.NewGuid(), Name = "Show A" };
        Episode Ep(int n) => new() { Id = Guid.NewGuid(), SeriesId = show.Id, ParentIndexNumber = 1, IndexNumber = n, Name = "x" };
        var matcher = new LibraryMatcher([show], [Ep(1), Ep(2)], [], "");
        var list = matcher.Resolve(BuiltInLists.Parse("playlist: P\n@ Show A\nS01E01-E03 | tvdb: S01E01-E02\nbreak: 3 days\nmovie: Movie B (2001)\n"));

        Assert.Equal([null, new ListBreak(3, BreakUnit.Day), null], list.Entries.Select(e => e.BreakAfter));
    }

    [Fact]
    public void Breaks_move_back_over_what_isnt_in_the_library()
    {
        var list = BuiltInLists.Parse(
            "playlist: P\nmovie: Gone (2000)\nbreak: 1 month\nmovie: One (2001)\nbreak: 3 days\nmovie: Gone Too (2002)\nbreak: 1 week\nmovie: Two (2003)\nbreak: 1 week\nmovie: Gone Last (2004)\n");
        var library = new Dictionary<string, Guid> { ["One"] = Guid.NewGuid(), ["Two"] = Guid.NewGuid() };

        var (ids, breaks) = PlaylistBreakStore.Place(list.Entries, e => library.TryGetValue(e.MovieTitle!, out var id) ? id : null);

        Assert.Equal([library["One"], library["Two"]], ids);
        Assert.Equal([new PlacedBreak(library["One"], 1, "Week")], breaks);
    }

    [Fact]
    public void Guide_breaks_name_episodes_and_hashed_movies()
    {
        var list = new WatchOrderList("P", [new("Show A", 1, 13, null, 2001), new(null, null, null, "Movie B", 2001), new("Show A", 2, 1, null, 2002)]);
        var breaks = GuideBreaks.Parse($"# note\nbreaks: 2026-12-24\nafter Show A S01E13: 1 week\nafter movie {IdStore.MovieKey("Movie B", 2001)}: 1 month\n");

        Assert.Equal([new ListBreak(1, BreakUnit.Week), new ListBreak(1, BreakUnit.Month), null], GuideBreaks.Apply(list, breaks).Entries.Select(e => e.BreakAfter));
        Assert.Throws<InvalidDataException>(() => GuideBreaks.Parse("after Show A S01E13: a while"));
    }

    [Fact]
    public void Every_guide_playlist_ships_breaks_that_parse()
    {
        foreach (var key in GuideBreaks.Keys)
        {
            using var stream = typeof(GuideBreaks).Assembly.GetManifestResourceStream($"breaks/{key}.txt");
            Assert.True(stream is not null, key);
            using var reader = new StreamReader(stream!);
            Assert.NotEmpty(GuideBreaks.Parse(reader.ReadToEnd()));
        }
    }

    [Fact]
    public void Apps_are_told_what_is_recommended_and_where_the_breaks_are()
    {
        var (a, b, after) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var store = new PlaylistBreakStore(_dir);
        store.Save(new() { [a] = [new PlacedBreak(after, 1, "Week")] });

        var guides = GuidesController.Build([(a, "MCU Hybrid"), (b, "Mine")], new PluginConfiguration { RecommendedPlaylists = ["mcu hybrid"] }, store.Load());

        Assert.True(guides[0].Recommended);
        Assert.Equal([new PlacedBreak(after, 1, "Week")], guides[0].Breaks);
        Assert.False(guides[1].Recommended);
        Assert.Empty(guides[1].Breaks);
    }

    [Fact]
    public async Task Own_lists_are_saved_read_back_and_checked()
    {
        var saved = await OwnLists.SaveAsync(_dir, "Our Family Order", "For\nSundays", ["@ Show A", "S01E01-E03", "break: 1 week", "movie: Movie B (2001)"], CancellationToken.None);

        Assert.True(saved.Own);
        var read = Assert.Single(OwnLists.Load(_dir));
        Assert.Equal(("Our Family Order", "For Sundays", 4), (read.PlaylistName, read.Description, read.Entries.Count));
        Assert.Equal(["@ Show A", "S01E01-E03", "break: 1 week", "movie: Movie B (2001)"], OwnLists.Lines(_dir, "Our Family Order"));

        await Assert.ThrowsAsync<InvalidDataException>(() => OwnLists.SaveAsync(_dir, "Empty", null, [], CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => OwnLists.SaveAsync(_dir, "../..", null, ["movie: Movie B (2001)"], CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => OwnLists.SaveAsync(_dir, "Sneaky", null, ["playlist: MCU Release", "movie: Movie B (2001)"], CancellationToken.None));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public void A_playlist_becomes_lines_that_match_the_same_items()
    {
        var show = new Series { Id = Guid.NewGuid(), Name = "Show A (2014)", ProductionYear = 2014 };
        Episode Ep(int s, int n) => new() { Id = Guid.NewGuid(), SeriesId = show.Id, ParentIndexNumber = s, IndexNumber = n, Name = "x" };
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Movie | B", ProductionYear = 2001 };
        movie.SetProviderId("Tmdb", "123");
        BaseItem[] items = [Ep(1, 1), Ep(1, 2), Ep(2, 1), movie, Ep(2, 2), new Video { Id = Guid.NewGuid(), Name = "Home video" }];

        var (lines, skipped) = ListLines.From(items, id => id == show.Id ? show : null);

        Assert.Equal(["@ Show A (2014)", "S01E01-E02", "S02E01", "movie: Movie B (2001) | tmdb:123", "@ Show A (2014)", "S02E02"], lines.Select(l => l.Replace("   ", " ")));
        Assert.Equal(1, skipped);
        var matcher = new LibraryMatcher([show], items.OfType<Episode>(), [movie], "");
        var (ids, _) = PlaylistBreakStore.Place(BuiltInLists.Parse("playlist: P\n" + string.Join('\n', lines)).Entries, matcher.Match);
        Assert.Equal(items.SkipLast(1).Select(i => i.Id), ids);
    }
}
