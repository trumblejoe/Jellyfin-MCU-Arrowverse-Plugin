using System.Collections.Concurrent;
using Jellyfin.Plugin.WatchOrder.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WatchOrder.Sync;

/// <summary>
/// With "Start at my next unwatched item" on, keeps the playlists current between nightly syncs:
/// when a selected user finishes (or marks watched) an item, the watched items at the FRONT of
/// that user's own playlists are removed, so the first item is always the next unwatched one.
/// Items watched out of order further down stay put. Marking something unwatched queues a full
/// sync, which moves the starting point back if needed.
/// </summary>
public sealed class WatchedListener : IHostedService
{
    private readonly IUserDataManager _userDataManager;
    private readonly IUserManager _userManager;
    private readonly IPlaylistManager _playlistManager;
    private readonly ILibraryManager _libraryManager;
    private readonly ITaskManager _taskManager;
    private readonly ISessionManager _sessionManager;
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>How many times each user has had something marked watched: the wait that's the latest acts.</summary>
    private readonly ConcurrentDictionary<Guid, int> _latest = new();

    /// <summary>How long a watched mark has to stand before the item leaves the playlist.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(30);

    private readonly ILogger<WatchedListener> _logger;

    public WatchedListener(
        IUserDataManager userDataManager,
        IUserManager userManager,
        IPlaylistManager playlistManager,
        ILibraryManager libraryManager,
        ITaskManager taskManager,
        ISessionManager sessionManager,
        ILogger<WatchedListener> logger)
    {
        _userDataManager = userDataManager;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _playlistManager = playlistManager;
        _taskManager = taskManager;
        _sessionManager = sessionManager;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _userDataManager.UserDataSaved += OnUserDataSaved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _userDataManager.UserDataSaved -= OnUserDataSaved;
        _stopping.Cancel();
        return Task.CompletedTask;
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            if (!config.RemoveWatched || e.Item is null || e.UserData is null)
            {
                return;
            }

            if (!ManagedPlaylists.ResolveUsers(_userManager, config).Contains(e.UserId))
            {
                return;
            }

            if (!e.UserData.Played)
            {
                // Progress updates fire constantly; only an explicit "mark unwatched" matters.
                if (e.SaveReason == UserDataSaveReason.TogglePlayed)
                {
                    _taskManager.QueueIfNotRunning<SyncPlaylistsTask>();
                }

                return;
            }

            _ = RemoveWhenSettledAsync(e.UserId);
        }
        catch (Exception ex)
        {
            // Never let a playlist hiccup break playback reporting; the nightly sync will catch up.
            _logger.LogWarning(ex, "Watch Order: couldn't remove a watched item from the playlists.");
        }
    }

    /// <summary>
    /// Removes the user's watched items from the front of their playlists once nothing has been marked
    /// watched for <see cref="Settle"/>. Not at once: an app may put the mark back (Nitrate keeps
    /// what's watched from a playlist apart from the user's own marks, and undoes the mark as playback
    /// stops), and the item would be gone from the playlist until the next sync.
    /// </summary>
    private async Task RemoveWhenSettledAsync(Guid userId)
    {
        try
        {
            // Jellyfin marks an item watched during the credits and says so every few seconds: the last one counts.
            var mine = _latest.AddOrUpdate(userId, 1, (_, n) => n + 1);
            await Task.Delay(Settle, _stopping.Token).ConfigureAwait(false);
            if (_latest.GetValueOrDefault(userId) != mine || _userManager.GetUserById(userId) is not { } user)
            {
                return;
            }

            var playing = _sessionManager.Sessions
                .Where(s => s.UserId == userId || s.AdditionalUsers.Any(u => u.UserId == userId))
                .Select(s => s.NowPlayingItem?.Id)
                .OfType<Guid>()
                .ToHashSet();

            // Only this user's own copies; other users' playlists follow their own watched status.
            // Only the watched run at the FRONT is removed: something watched out of order further
            // down stays in its place until the user gets there.
            foreach (var playlist in ManagedPlaylists.OwnedBy(_playlistManager, userId).ToList())
            {
                var ids = playlist.LinkedChildren.Select(c => c.ItemId ?? Guid.Empty).ToList();
                var front = WatchProgress.WatchedAtFront(ids, id => !playing.Contains(id) && IsWatched(user, id));
                if (front.Count > 0)
                {
                    await _playlistManager.RemoveItemFromPlaylistAsync(
                            playlist.Id.ToString("N"),
                            front.Select(id => id.ToString("N")))
                        .ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The server is stopping; the next sync catches up.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Watch Order: couldn't remove a watched item from the playlists.");
        }
    }

    private bool IsWatched(Jellyfin.Database.Implementations.Entities.User user, Guid id) =>
        _libraryManager.GetItemById(id) is { } item && _userDataManager.GetUserData(user, item)?.Played == true;
}
