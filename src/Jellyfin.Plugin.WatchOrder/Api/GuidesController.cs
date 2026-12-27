using System.Net.Mime;
using Jellyfin.Plugin.WatchOrder.Configuration;
using Jellyfin.Plugin.WatchOrder.Sync;
using MediaBrowser.Controller.Playlists;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.WatchOrder.Api;

/// <summary>
/// What Jellyfin's playlists can't hold, for apps that show it (Nitrate): which of the playlists the
/// signed-in user can see are Recommended, the breaks in them and, for admins, how many items they lack.
/// Holds ids and counts only, no titles.
/// </summary>
[ApiController]
[Route("WatchOrder")]
[Authorize]
public class GuidesController(IPlaylistManager playlistManager) : ControllerBase
{
    /// <summary>
    /// The playlists this plugin keeps that the signed-in user can see: their own copies, and one
    /// shared with them (a Nitrate watch group's own copy, <see cref="GroupPlaylists"/>).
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
            breaks,
            User.IsInRole("Administrator") ? new MissingCountStore(plugin.DataFolderPath).Load() : null);
    }

    /// <param name="missing">Missing items by playlist name; null for anyone but an admin, who isn't told.</param>
    internal static List<PlaylistGuide> Build(
        IEnumerable<(Guid Id, string Name)> playlists,
        PluginConfiguration config,
        IReadOnlyDictionary<Guid, List<PlacedBreak>> breaks,
        IReadOnlyDictionary<string, int>? missing = null) =>
        playlists.Select(p => new PlaylistGuide(
            p.Id,
            (config.RecommendedPlaylists ?? []).Contains(p.Name, StringComparer.OrdinalIgnoreCase),
            breaks.GetValueOrDefault(p.Id) ?? [],
            (config.HideMissingPlaylists ?? []).Contains(p.Name, StringComparer.OrdinalIgnoreCase) ? 0 : missing?.GetValueOrDefault(p.Name) ?? 0)).ToList();

    /// <param name="Missing">Items not in the library as of the last sync; 0 when there are none, the label is turned off, or the user isn't an admin.</param>
    public sealed record PlaylistGuide(Guid PlaylistId, bool Recommended, IReadOnlyList<PlacedBreak> Breaks, int Missing);
}
