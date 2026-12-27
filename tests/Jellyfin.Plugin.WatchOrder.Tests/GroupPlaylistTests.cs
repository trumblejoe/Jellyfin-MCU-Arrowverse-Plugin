using Jellyfin.Plugin.WatchOrder.Sources;
using Jellyfin.Plugin.WatchOrder.Sync;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.WatchOrder.Tests;

public class GroupPlaylistTests
{
    private static Playlist Marked(string? list, string? group)
    {
        var playlist = new Playlist { Name = "Sample Order" };
        if (list is not null)
        {
            playlist.SetProviderId(GroupPlaylists.ListKey, list);
        }

        if (group is not null)
        {
            playlist.SetProviderId(GroupPlaylists.GroupKey, group);
        }

        return playlist;
    }

    [Fact]
    public void Only_a_playlist_with_both_marks_is_a_groups_copy()
    {
        Assert.True(GroupPlaylists.IsGroupCopy(Marked("Sample Order", "0a1b")));

        // A user's own, one made by hand, and one another plugin gave a group.
        Assert.False(GroupPlaylists.IsGroupCopy(Marked("Sample Order", null)));
        Assert.False(GroupPlaylists.IsGroupCopy(Marked(null, null)));
        Assert.False(GroupPlaylists.IsGroupCopy(Marked(null, "0a1b")));
        Assert.False(GroupPlaylists.IsGroupCopy(new Movie()));
        Assert.False(GroupPlaylists.IsGroupCopy(null));
    }

    [Fact]
    public void The_marks_are_the_ones_Nitrate_Companion_reads_and_writes()
    {
        Assert.Equal("WatchOrderList", GroupPlaylists.ListKey);
        Assert.Equal("NitrateGroup", GroupPlaylists.GroupKey);
    }

    [Fact]
    public void A_copy_follows_its_list_by_name_and_one_turned_off_has_none()
    {
        var lists = new[] { BuiltInLists.Parse("playlist: Sample Order\n@ Sample Show\nS01E01\n") };
        Assert.Same(lists[0], GroupPlaylists.ListFor(lists, "sample order"));
        Assert.Null(GroupPlaylists.ListFor(lists, "Another Order"));
    }
}
