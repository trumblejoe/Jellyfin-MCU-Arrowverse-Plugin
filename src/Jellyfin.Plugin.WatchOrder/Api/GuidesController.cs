using System.Net.Mime;
using Jellyfin.Plugin.WatchOrder.Configuration;
using Jellyfin.Plugin.WatchOrder.Sync;
using MediaBrowser.Controller.Playlists;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.WatchOrder.Api;

/// <summary>
/// What Jellyfin's playlists can't hold, for apps that show it (Nitrate): which of the playlists the
/// signed-in user can see are Recommended, and the breaks in them. Holds ids only, no titles.
/// </summary>
[ApiController]
[Route("WatchOrder")]
[Authorize]
public class GuidesController(IPlaylistManager playlistManager) : ControllerBase
{
    /// <summary>
    /// The playlists this plugin keeps that the signed-in user can see: their own copies, and one
    /// somebody shared with them (a Nitrate watch group watches one member's copy).
    /// </summary>
    [HttpGet("Guides")]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<IEnumerable<PlaylistGuide>> GetGuides()
    {
        if (Plugin.Instance is not { } plugin || !Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId) || userId == Guid.Empty)
        {
            return new List<PlaylistGuide>();
        }

        // Every playlist a sync made or kept is in the store, with or without breaks.
        var breaks = new PlaylistBreakStore(plugin.DataFolderPath).Load();
        var names = ManagedPlaylists.Names;
        return Build(
            playlistManager.GetPlaylists(userId).Where(p => breaks.ContainsKey(p.Id) && names.Contains(p.Name)).Select(p => (p.Id, p.Name)),
            plugin.Configuration,
            breaks);
    }

    internal static List<PlaylistGuide> Build(IEnumerable<(Guid Id, string Name)> playlists, PluginConfiguration config, IReadOnlyDictionary<Guid, List<PlacedBreak>> breaks) =>
        playlists.Select(p => new PlaylistGuide(
            p.Id,
            (config.RecommendedPlaylists ?? []).Contains(p.Name, StringComparer.OrdinalIgnoreCase),
            breaks.GetValueOrDefault(p.Id) ?? [])).ToList();

    public sealed record PlaylistGuide(Guid PlaylistId, bool Recommended, IReadOnlyList<PlacedBreak> Breaks);
}
