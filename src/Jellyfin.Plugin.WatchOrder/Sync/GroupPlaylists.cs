using Jellyfin.Data.Enums;
using Jellyfin.Plugin.WatchOrder.Sources;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.WatchOrder.Sync;

/// <summary>
/// The marks on playlists that this plugin and Nitrate Companion know each other's by, and the copies
/// Nitrate's watch groups have. The Companion makes a group's copy of a playlist marked <see cref="ListKey"/>
/// as the title joins the group, shares it with the members and deletes it when the title or the group goes;
/// nobody owns it. This plugin only fills it: the whole list, whatever anyone has watched.
/// The marks are database ids no provider has, which Jellyfin keeps with the item and shows nowhere.
/// </summary>
public static class GroupPlaylists
{
    /// <summary>On every playlist this plugin keeps: the list's name. Read by Nitrate Companion; never rename.</summary>
    public const string ListKey = "WatchOrderList";

    /// <summary>On a watch group's copy: the group's id. Set by Nitrate Companion; never rename.</summary>
    public const string GroupKey = "NitrateGroup";

    /// <summary>Whether the item is a watch group's copy of one of the lists.</summary>
    public static bool IsGroupCopy(BaseItem? item) =>
        item is Playlist && !string.IsNullOrEmpty(item.GetProviderId(GroupKey)) && !string.IsNullOrEmpty(item.GetProviderId(ListKey));

    /// <summary>Every watch group's copy, with its list's name.</summary>
    public static IReadOnlyList<(Playlist Playlist, string List)> All(ILibraryManager library) =>
        library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Playlist], Recursive = true })
            .OfType<Playlist>()
            .Where(IsGroupCopy)
            .Select(p => library.GetItemById(p.Id)) // The library's own instance, which others change too.
            .OfType<Playlist>()
            .Select(p => (p, p.GetProviderId(ListKey)!))
            .ToList();

    /// <summary>
    /// Marks a user's playlist as <paramref name="listName"/>'s, where what's saved doesn't say so
    /// (<paramref name="saved"/>: as just read). Set on the library's own instance, which Jellyfin's refreshes save.
    /// </summary>
    public static async Task MarkAsync(Playlist saved, string listName, ILibraryManager library, CancellationToken ct)
    {
        if (string.Equals(saved.GetProviderId(ListKey), listName, StringComparison.Ordinal))
        {
            return;
        }

        saved.SetProviderId(ListKey, listName);
        var kept = library.GetItemById(saved.Id) ?? saved;
        kept.SetProviderId(ListKey, listName);
        await kept.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
    }

    /// <summary>The list with that name, if it is one of those synced now.</summary>
    internal static WatchOrderList? ListFor(IEnumerable<WatchOrderList> lists, string name) =>
        lists.FirstOrDefault(l => string.Equals(l.PlaylistName, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Fills a group's copy with exactly these items, in order. Set on the playlist itself: Jellyfin's own
    /// call works as one user, and would leave out what that one user can't see.
    /// </summary>
    public static async Task<bool> FillAsync(Playlist playlist, IReadOnlyList<Guid> items, ILibraryManager library, CancellationToken ct)
    {
        if (items.Count == 0 || playlist.LinkedChildren.Select(c => c.ItemId ?? Guid.Empty).SequenceEqual(items))
        {
            return false;
        }

        playlist.LinkedChildren = items.Select(library.GetItemById).OfType<BaseItem>().Select(LinkedChild.Create).ToArray();
        playlist.DateLastMediaAdded = DateTime.UtcNow;
        await playlist.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
        return true;
    }
}
