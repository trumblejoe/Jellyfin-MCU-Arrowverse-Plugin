using System.Net.Mime;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.WatchOrder.Sources;
using Jellyfin.Plugin.WatchOrder.Sync;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.WatchOrder.Api;

/// <summary>Admin-only endpoints of the settings page's "Your own playlists" editor.</summary>
[ApiController]
[Route("WatchOrder/Own")]
[Authorize(Policy = Policies.RequiresElevation)]
[Produces(MediaTypeNames.Application.Json)]
public class OwnListsController(ILibraryManager libraryManager, IPlaylistManager playlistManager, ITaskManager taskManager) : ControllerBase
{
    private const int MaxFound = 20;

    /// <summary>A list as the editor shows it: its lines in the list files' format.</summary>
    [HttpGet("List")]
    public ActionResult<OwnList> GetList([FromQuery] string name)
    {
        if (OwnLists.Folder is not { } folder || OwnLists.Lines(folder, name) is not { } lines)
        {
            return NotFound();
        }

        var list = Find(folder, name);
        return new OwnList(list?.PlaylistName ?? name, list?.Description, lines);
    }

    /// <summary>Makes or changes a list, ticks it, and syncs so everyone's copy follows.</summary>
    [HttpPost("List")]
    public async Task<ActionResult<OwnListSaved>> SaveList([FromBody] OwnList list, [FromQuery] bool isNew, CancellationToken ct)
    {
        if (Plugin.Instance is not { } plugin || OwnLists.Folder is not { } folder)
        {
            return NotFound();
        }

        var name = (list.Name ?? string.Empty).Trim();
        var slug = PlaylistCovers.Slug(name);
        var clash = ManagedPlaylists.Names.FirstOrDefault(n => PlaylistCovers.Slug(n) == slug);
        if (clash is not null && (isNew || Find(folder, name) is null))
        {
            return new OwnListSaved(null, $"There is already a playlist called {clash}. Choose another name.");
        }

        WatchOrderList saved;
        try
        {
            saved = await OwnLists.SaveAsync(folder, name, list.Description, list.Lines ?? [], ct).ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            return new OwnListSaved(null, ex.Message);
        }

        var config = plugin.Configuration;
        if (isNew && !config.EnabledLists.Contains(saved.PlaylistName, StringComparer.OrdinalIgnoreCase))
        {
            config.EnabledLists = [.. config.EnabledLists, saved.PlaylistName];
            plugin.SaveConfiguration();
        }

        taskManager.QueueScheduledTask<SyncPlaylistsTask>();
        return new OwnListSaved(saved.PlaylistName, null);
    }

    /// <summary>Stops managing the list. The playlists already made from it stay, as ordinary playlists.</summary>
    [HttpDelete("List")]
    public ActionResult DeleteList([FromQuery] string name)
    {
        if (Plugin.Instance is not { } plugin || OwnLists.Folder is not { } folder || Find(folder, name) is not { } list)
        {
            return NotFound();
        }

        OwnLists.Delete(folder, name);
        bool Other(string n) => !string.Equals(n, list.PlaylistName, StringComparison.OrdinalIgnoreCase);
        var config = plugin.Configuration;
        config.EnabledLists = config.EnabledLists.Where(Other).ToArray();
        config.RecommendedPlaylists = config.RecommendedPlaylists.Where(Other).ToArray();
        config.HideMissingPlaylists = config.HideMissingPlaylists.Where(Other).ToArray();
        plugin.SaveConfiguration();
        return NoContent();
    }

    /// <summary>Shows and movies whose name has these words, ready to add.</summary>
    [HttpGet("Search")]
    public ActionResult<IEnumerable<Found>> Search([FromQuery] string term)
    {
        if (string.IsNullOrWhiteSpace(term))
        {
            return new List<Found>();
        }

        return libraryManager.GetItemList(new InternalItemsQuery
            {
                SearchTerm = term.Trim(),
                IncludeItemTypes = [BaseItemKind.Series, BaseItemKind.Movie],
                IsVirtualItem = false,
                Recursive = true,
                Limit = MaxFound
            })
            .Select(i => i switch
            {
                Series s => new Found(ListLines.Show(s), Seasons(s)),
                Movie m => new Found(ListLines.Movie(m), null),
                _ => null
            })
            .OfType<Found>()
            .DistinctBy(f => f.Line)
            .ToList();
    }

    /// <summary>The signed-in admin's playlists that the plugin doesn't manage, to start a list from.</summary>
    [HttpGet("Playlists")]
    public ActionResult<IEnumerable<OwnPlaylist>> Playlists()
    {
        var names = ManagedPlaylists.Names;
        return playlistManager.GetPlaylists(UserId)
            .Where(p => p.OwnerUserId == UserId && !names.Contains(p.Name))
            .Select(p => new OwnPlaylist(p.Id, p.Name))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>A playlist as a list, for the editor to open. Nothing is saved yet.</summary>
    [HttpGet("FromPlaylist")]
    public ActionResult<Imported> FromPlaylist([FromQuery] Guid id)
    {
        if (playlistManager.GetPlaylists(UserId).FirstOrDefault(p => p.Id == id && p.OwnerUserId == UserId) is not { } playlist)
        {
            return NotFound();
        }

        var items = playlist.LinkedChildren
            .Select(c => c.ItemId is { } item ? libraryManager.GetItemById(item) : null)
            .SelectMany(i => i switch
            {
                Series s => Episodes(s).Where(e => e.ParentIndexNumber > 0),
                Season s => Episodes(s),
                null => Enumerable.Empty<BaseItem>(),
                _ => [i]
            });
        var (lines, skipped) = ListLines.From(items, series => libraryManager.GetItemById(series) as Series);
        return new Imported(playlist.Name, playlist.Overview, lines, skipped);
    }

    private Guid UserId => Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) ? id : Guid.Empty;

    private static WatchOrderList? Find(string folder, string name) =>
        OwnLists.Load(folder).FirstOrDefault(l => string.Equals(l.PlaylistName, name, StringComparison.OrdinalIgnoreCase));

    private List<Episode> Episodes(BaseItem parent) =>
        libraryManager.GetItemList(new InternalItemsQuery
            {
                AncestorIds = [parent.Id],
                IncludeItemTypes = [BaseItemKind.Episode],
                IsVirtualItem = false,
                Recursive = true
            })
            .OfType<Episode>()
            .OrderBy(e => e.ParentIndexNumber)
            .ThenBy(e => e.IndexNumber)
            .ToList();

    private List<SeasonInfo> Seasons(Series series) =>
        Episodes(series)
            .Where(e => e.ParentIndexNumber is not null && e.IndexNumber is not null)
            .GroupBy(e => e.ParentIndexNumber!.Value)
            .Select(g => new SeasonInfo(g.Key, g.Min(e => e.IndexNumber!.Value), g.Max(e => e.IndexNumberEnd ?? e.IndexNumber!.Value)))
            .ToList();

    public sealed record OwnList(string Name, string? Description, IReadOnlyList<string> Lines);

    /// <param name="Error">What's wrong with it, for the page to show; null when it was saved.</param>
    public sealed record OwnListSaved(string? Name, string? Error);

    /// <param name="Line">Its line in a list file: "@ Some Show (2014)" or "movie: ...".</param>
    /// <param name="Seasons">A show's seasons; null for a movie.</param>
    public sealed record Found(string Line, IReadOnlyList<SeasonInfo>? Seasons);

    public sealed record SeasonInfo(int Number, int First, int Last);

    public sealed record OwnPlaylist(Guid Id, string Name);

    public sealed record Imported(string Name, string? Description, IReadOnlyList<string> Lines, int Skipped);
}
