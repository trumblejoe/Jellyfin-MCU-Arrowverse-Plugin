using Jellyfin.Data.Enums;
using Jellyfin.Plugin.WatchOrder.Configuration;
using Jellyfin.Plugin.WatchOrder.Sources;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Playlists;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WatchOrder.Sync;

/// <summary>
/// Scheduled task (Dashboard → Scheduled Tasks → Watch Order Playlists) that downloads the
/// guides, matches them to the library, and creates/reorders each selected user's private playlists.
///
/// If a guide can't be downloaded (or looks broken), the newest backup is used instead: the
/// copy saved on this server, or the copy the GitHub workflow keeps on the repo's data branch.
///
/// Spoiler policy: logs only counts, show names, and season/episode codes — never
/// episode titles, movie titles, or synopses.
/// </summary>
public class SyncPlaylistsTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly IPlaylistManager _playlistManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IFileSystem _fileSystem;
    private readonly ILogger<SyncPlaylistsTask> _logger;

    public SyncPlaylistsTask(
        ILibraryManager libraryManager,
        IPlaylistManager playlistManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        IHttpClientFactory httpClientFactory,
        IFileSystem fileSystem,
        ILogger<SyncPlaylistsTask> logger)
    {
        _libraryManager = libraryManager;
        _playlistManager = playlistManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _httpClientFactory = httpClientFactory;
        _fileSystem = fileSystem;
        _logger = logger;
    }

    public string Name => "Sync watch-order playlists";

    public string Key => "WatchOrderPlaylistsSync";

    public string Description => "Updates the Arrowverse and MCU playlists from arrowverse.info and aaronperris.com/mcu.";

    public string Category => "Watch Order Playlists";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
    [
        new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks },
        new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger }
    ];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance;
        var config = plugin?.Configuration ?? new PluginConfiguration();
        var users = ManagedPlaylists.ResolveUsers(_userManager, config);
        if (users.Count == 0)
        {
            _logger.LogError("Watch Order: no users selected. Tick at least one user on the plugin settings page.");
            return;
        }

        var store = new GuideSnapshotStore(plugin?.DataFolderPath ?? Path.GetTempPath());
        var lists = await GetListsAsync(config, store, cancellationToken).ConfigureAwait(false);
        progress.Report(30);

        var ids = IdStore.Load(BuiltInLists.DownloadFolder);
        var footer = config.RemoveWatched ? " Starts at your next unwatched item." : string.Empty;
        var covers = plugin is null ? null : new PlaylistCovers(_libraryManager, _fileSystem, plugin.DataFolderPath);
        HashSet<string>? missingSeries = null;
        var breakStore = plugin is null ? null : new PlaylistBreakStore(plugin.DataFolderPath);
        var breaks = breakStore?.Load() ?? [];

        var steps = Math.Max(1, users.Count * lists.Count);
        var done = 0;
        foreach (var userId in users)
        {
            await RenameLegacyPlaylistsAsync(config, userId).ConfigureAwait(false);
            var mine = ManagedPlaylists.NamesFor(config, userId);

            // Each user's own view of the library: an item they can't see (parental controls, no
            // access to that library) could never be watched, and would hold up their playlist.
            var matcher = new LibraryMatcher(_libraryManager, config.SeriesAliases, ids, _userManager.GetUserById(userId));
            foreach (var list in lists)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (mine.Contains(list.PlaylistName))
                {
                    var (found, pauses) = MatchAndLog(matcher.Resolve(list), matcher, userId);
                    var desired = config.RemoveWatched ? FromNextUnwatched(found, userId) : found;
                    var description = list.Description is null ? null : list.Description + footer;
                    await SyncOneAsync(list.PlaylistName, description, desired, userId, config.UseCovers ? covers : null, cancellationToken).ConfigureAwait(false);
                    if (ManagedPlaylists.Find(_playlistManager, userId, list.PlaylistName) is { } playlist)
                    {
                        breaks[playlist.Id] = pauses;
                        await GroupPlaylists.MarkAsync(playlist, list.PlaylistName, _libraryManager, cancellationToken).ConfigureAwait(false);
                    }
                }

                progress.Report(30 + (70.0 * ++done / steps));
            }

            // Only shows no user has are missing from the library; others are just hidden from someone.
            missingSeries ??= new HashSet<string>(matcher.MissingSeries, StringComparer.OrdinalIgnoreCase);
            missingSeries.IntersectWith(matcher.MissingSeries);
        }

        await SyncGroupCopiesAsync(config, lists, ids, config.UseCovers ? covers : null, breaks, cancellationToken).ConfigureAwait(false);

        if (config.DeleteTurnedOff)
        {
            DeleteTurnedOffPlaylists(config, users, covers);
        }

        foreach (var gone in breaks.Keys.Where(id => _libraryManager.GetItemById(id) is null).ToList())
        {
            breaks.Remove(gone);
        }

        breakStore?.Save(breaks);

        if (plugin is not null)
        {
            // Against the whole library, not one user's view of it: an item hidden from someone isn't missing.
            var library = new LibraryMatcher(_libraryManager, config.SeriesAliases, ids);
            new MissingCountStore(plugin.DataFolderPath).Update(
                MissingReport.Build(lists.Select(library.Resolve).ToList(), library.Match, library.HasSeries, null, null).Playlists);
        }

        if (missingSeries is { Count: > 0 })
        {
            _logger.LogInformation(
                "Watch Order: these shows from the guides aren't in your library (add a Series Alias if one is there under a different name): {Shows}",
                string.Join(", ", missingSeries.Order()));
        }
    }

    /// <summary>
    /// The copies Nitrate's watch groups have: always the whole list, never cut to what someone has watched,
    /// from the whole library (each member sees what they may). One whose list is turned off stays as it is.
    /// </summary>
    private async Task SyncGroupCopiesAsync(
        PluginConfiguration config,
        List<WatchOrderList> lists,
        IdStore ids,
        PlaylistCovers? covers,
        Dictionary<Guid, List<PlacedBreak>> breaks,
        CancellationToken ct)
    {
        var copies = GroupPlaylists.All(_libraryManager);
        if (copies.Count == 0)
        {
            return;
        }

        var matcher = new LibraryMatcher(_libraryManager, config.SeriesAliases, ids);
        foreach (var (playlist, name) in copies)
        {
            ct.ThrowIfCancellationRequested();
            if (GroupPlaylists.ListFor(lists, name) is not { } list)
            {
                continue;
            }

            var (found, pauses) = MatchAndLog(matcher.Resolve(list), matcher, Guid.Empty);
            await SetCoverAsync(covers, playlist, list.PlaylistName, ct).ConfigureAwait(false);
            if (await GroupPlaylists.FillAsync(playlist, found, _libraryManager, ct).ConfigureAwait(false))
            {
                _logger.LogInformation("Watch Order: updated a watch group's {Playlist} ({Count} items).", list.PlaylistName, found.Count);
            }

            if (list.Description is not null)
            {
                await SetDescriptionAsync(playlist, list.Description, ct).ConfigureAwait(false);
            }

            breaks[playlist.Id] = pauses;
        }
    }

    private async Task<List<WatchOrderList>> GetListsAsync(PluginConfiguration config, GuideSnapshotStore store, CancellationToken ct)
    {
        var lists = new List<WatchOrderList>();
        var http = _httpClientFactory.CreateClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyfin-WatchOrderPlaylists/1.3");

        if (config.EnableArrowverse)
        {
            var result = await GuideDownloader.ArrowverseAsync(http, store, config.BackupDataUrl, ct).ConfigureAwait(false);
            LogOutcome("arrowverse.info", result.Outcome, result.SavedUtc, result.FreshCount, result.Error);
            if (result.Items is not null)
            {
                lists.Add(GuideBreaks.Apply(ArrowverseSource.Build(result.Items), BuiltInLists.DownloadFolder));
            }
        }

        // Pick up list updates published by the weekly workflow (only with a Backup data URL).
        if (BuiltInLists.DownloadFolder is { } listFolder)
        {
            var refreshed = await ListDownloader.RefreshAsync(http, config.BackupDataUrl, listFolder, ct).ConfigureAwait(false);
            if (refreshed.Error is not null)
            {
                _logger.LogWarning("Watch Order: couldn't check for list updates ({Error}); using the lists already on this server.", refreshed.Error);
            }
            else if (refreshed.Updated > 0 || refreshed.Rejected > 0)
            {
                _logger.LogInformation(
                    "Watch Order: list updates: {Updated} updated, {Rejected} rejected (kept the previous copy).",
                    refreshed.Updated,
                    refreshed.Rejected);
            }
        }

        lists.AddRange(EnabledBuiltInLists(config));

        var mcuPlaylists = EnabledMcuPlaylists(config);
        if (mcuPlaylists.Count > 0)
        {
            var result = await GuideDownloader.McuAsync(http, store, config.BackupDataUrl, ct).ConfigureAwait(false);
            LogOutcome("the MCU guide", result.Outcome, result.SavedUtc, result.FreshCount, result.Error);
            if (result.Items is not null)
            {
                var today = DateOnly.FromDateTime(DateTime.Now);
                lists.AddRange(mcuPlaylists.Select(p => GuideBreaks.Apply(McuSource.Build(result.Items, p.Order, p.Extended, today), BuiltInLists.DownloadFolder)));
            }
        }

        return lists;
    }

    /// <summary>
    /// Deletes this plugin's playlists that are turned off: lists unticked, users unticked, or a
    /// user's opt-outs. Decided from the settings alone (not from what downloaded this run), and
    /// only playlists the plugin manages, owned by that user, are touched.
    /// </summary>
    private void DeleteTurnedOffPlaylists(PluginConfiguration config, IReadOnlyList<Guid> users, PlaylistCovers? covers)
    {
        foreach (var user in _userManager.GetUsers())
        {
            var keep = users.Contains(user.Id) ? ManagedPlaylists.NamesFor(config, user.Id) : new HashSet<string>();
            foreach (var playlist in ManagedPlaylists.OwnedBy(_playlistManager, user.Id).Where(p => !keep.Contains(p.Name)).ToList())
            {
                _libraryManager.DeleteItem(playlist, new DeleteOptions { DeleteFileLocation = true }, true);
                covers?.Forget(playlist.Id);
                _logger.LogInformation("Watch Order: deleted turned-off playlist {Playlist} for user {UserId}.", playlist.Name, user.Id);
            }
        }
    }

    /// <summary>The built-in lists ticked in settings.</summary>
    internal static IEnumerable<WatchOrderList> EnabledBuiltInLists(PluginConfiguration config) =>
        BuiltInLists.All.Where(l => (config.EnabledLists ?? []).Contains(l.PlaylistName, StringComparer.OrdinalIgnoreCase));

    /// <summary>The MCU playlists ticked in settings, as (order, extended) pairs.</summary>
    internal static List<(McuOrder Order, bool Extended)> EnabledMcuPlaylists(PluginConfiguration config)
    {
        var all = new (McuOrder Order, bool Extended, bool Enabled)[]
        {
            (McuOrder.Release, false, config.EnableMcuRelease),
            (McuOrder.Release, true, config.EnableMcuReleaseExtended),
            (McuOrder.Chronological, false, config.EnableMcuChronological),
            (McuOrder.Chronological, true, config.EnableMcuChronologicalExtended),
            (McuOrder.SacredTimeline, false, config.EnableMcuSacredTimeline),
            (McuOrder.SacredTimeline, true, config.EnableMcuSacredTimelineExtended),
            (McuOrder.Hybrid, false, config.EnableMcuHybrid),
            (McuOrder.Hybrid, true, config.EnableMcuHybridExtended),
        };
        return all.Where(p => p.Enabled).Select(p => (p.Order, p.Extended)).ToList();
    }

    /// <summary>
    /// Pre-1.2 playlists ("MCU - Release Order", ...) are renamed to their new name, so the
    /// user keeps the same playlist instead of getting a duplicate. If only the Extended
    /// playlist is ticked for that order, it becomes the Extended one; otherwise the canon one.
    /// </summary>
    private async Task RenameLegacyPlaylistsAsync(PluginConfiguration config, Guid userId)
    {
        var enabled = EnabledMcuPlaylists(config);
        foreach (var order in Enum.GetValues<McuOrder>())
        {
            if (McuSource.LegacyPlaylistName(order) is not { } legacyName)
            {
                continue; // orders added after 1.2 never had an old name
            }

            var legacy = ManagedPlaylists.Find(_playlistManager, userId, legacyName);
            if (legacy is null)
            {
                continue;
            }

            var onlyExtended = enabled.Contains((order, true)) && !enabled.Contains((order, false));
            var newName = McuSource.PlaylistName(order, extended: onlyExtended);
            if (ManagedPlaylists.Find(_playlistManager, userId, newName) is not null)
            {
                _logger.LogWarning("Watch Order: left old playlist {Old} alone because {New} already exists; delete it if you don't need it.", legacy.Name, newName);
                continue;
            }

            await _playlistManager.UpdatePlaylist(new PlaylistUpdateRequest
            {
                Id = legacy.Id,
                UserId = userId,
                Name = newName
            }).ConfigureAwait(false);
            _logger.LogInformation("Watch Order: renamed playlist {Old} to {New} for user {UserId}.", legacy.Name, newName, userId);
        }
    }

    private void LogOutcome(string source, SnapshotOutcome outcome, DateTime? savedUtc, int? freshCount, string? error)
    {
        switch (outcome)
        {
            case SnapshotOutcome.UsedSavedCopy:
                _logger.LogWarning("Watch Order: couldn't read {Source} ({Error}); using the saved copy from {Saved:u}.", source, error, savedUtc);
                break;
            case SnapshotOutcome.UsedGitHubCopy:
                _logger.LogWarning("Watch Order: couldn't read {Source} ({Error}); using the GitHub backup copy from {Saved:u}.", source, error, savedUtc);
                break;
            case SnapshotOutcome.RejectedShrunkDownload:
                _logger.LogWarning(
                    "Watch Order: {Source} returned only {Count} entries, far fewer than the backup; it may be broken. Using the backup from {Saved:u}.",
                    source,
                    freshCount,
                    savedUtc);
                break;
            case SnapshotOutcome.Unavailable:
                _logger.LogWarning("Watch Order: couldn't read {Source} ({Error}) and there's no backup copy; its playlists were left as they are.", source, error);
                break;
        }
    }

    private (List<Guid> Ids, List<PlacedBreak> Breaks) MatchAndLog(WatchOrderList list, LibraryMatcher matcher, Guid userId)
    {
        var missingEpisodes = 0;
        var missingMovies = 0;
        var (ids, breaks) = PlaylistBreakStore.Place(list.Entries, entry =>
        {
            var id = matcher.Match(entry);
            if (id is null)
            {
                _ = entry.IsEpisode ? missingEpisodes++ : missingMovies++;
            }

            return id;
        });

        _logger.LogInformation(
            "Watch Order: {Playlist} for user {UserId}: {Found} of {Total} in library ({MissingEp} episodes, {MissingMovies} movies/specials not found).",
            list.PlaylistName,
            userId,
            ids.Count,
            list.Entries.Count,
            missingEpisodes,
            missingMovies);
        return (ids, breaks);
    }

    private async Task SyncOneAsync(string playlistName, string? description, List<Guid> desired, Guid userId, PlaylistCovers? covers, CancellationToken ct)
    {
        var existing = ManagedPlaylists.Find(_playlistManager, userId, playlistName);
        if (existing is null)
        {
            if (desired.Count == 0)
            {
                return;
            }

            await _playlistManager.CreatePlaylist(new PlaylistCreationRequest
            {
                Name = playlistName,

                // With a cover on the way, start empty: Jellyfin would begin a collage of the items.
                ItemIdList = covers is null ? desired : [],
                MediaType = MediaType.Video,
                UserId = userId,
                Public = false
            }).ConfigureAwait(false);
            _logger.LogInformation("Watch Order: created {Playlist} for user {UserId}.", playlistName, userId);
            existing = ManagedPlaylists.Find(_playlistManager, userId, playlistName);
        }

        if (existing is not null)
        {
            // Before anything else: Jellyfin refreshes a playlist after each change, and saves what it read before.
            await GroupPlaylists.MarkAsync(existing, playlistName, _libraryManager, ct).ConfigureAwait(false);
            await SetCoverAsync(covers, existing, playlistName, ct).ConfigureAwait(false);
            var current = existing.LinkedChildren.Select(c => c.ItemId ?? Guid.Empty).ToList();
            var orderChanged = !current.SequenceEqual(desired);

            // Each user has their own copy now, so a shared (pre-1.1) playlist is made private.
            if (orderChanged || existing.OpenAccess)
            {
                await _playlistManager.UpdatePlaylist(new PlaylistUpdateRequest
                {
                    Id = existing.Id,
                    UserId = userId,
                    Ids = orderChanged ? desired : null,
                    Public = false
                }).ConfigureAwait(false);
                _logger.LogInformation("Watch Order: updated {Playlist} for user {UserId} ({Count} items).", playlistName, userId, desired.Count);
            }
        }

        if (description is not null && ManagedPlaylists.Find(_playlistManager, userId, playlistName) is { } playlist)
        {
            await SetDescriptionAsync(playlist, description, ct).ConfigureAwait(false);
        }
    }

    private async Task SetCoverAsync(PlaylistCovers? covers, Playlist playlist, string playlistName, CancellationToken ct)
    {
        try
        {
            if (covers?.IsDue(playlist, playlistName) == true)
            {
                await covers.ApplyAsync(playlist, playlistName, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a picture: never hold up the playlist for it.
            _logger.LogWarning("Watch Order: couldn't set the cover of {Playlist} ({Error}).", playlistName, ex.Message);
        }
    }

    /// <summary>
    /// Shows what the order is and who it suits on the playlist's page in Jellyfin (its overview),
    /// locked so a metadata refresh can't clear it.
    /// </summary>
    private static async Task SetDescriptionAsync(Playlist playlist, string text, CancellationToken ct)
    {
        var locked = playlist.LockedFields.Contains(MetadataField.Overview);
        if (playlist.Overview == text && locked)
        {
            return;
        }

        playlist.Overview = text;
        if (!locked)
        {
            playlist.LockedFields = [.. playlist.LockedFields, MetadataField.Overview];
        }

        await playlist.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
    }

    /// <summary>The playlist from the user's next unwatched item onward (see <see cref="WatchProgress"/>).</summary>
    private List<Guid> FromNextUnwatched(List<Guid> ids, Guid userId)
    {
        var user = _userManager.GetUserById(userId);
        if (user is null || ids.Count == 0)
        {
            return ids;
        }

        var items = ids.Select(_libraryManager.GetItemById).OfType<BaseItem>().ToList();
        var userData = _userDataManager.GetUserDataBatch(items, user);
        var watched = items
            .Where(i => userData.TryGetValue(i.Id, out var d) && d.Played)
            .Select(i => i.Id)
            .ToHashSet();
        return WatchProgress.FromNextUnwatched(ids, watched.Contains);
    }
}
