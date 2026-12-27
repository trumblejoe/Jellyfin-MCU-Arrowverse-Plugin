using System.Collections.Concurrent;
using Jellyfin.Plugin.WatchOrder.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.WatchOrder.Sync;

/// <summary>
/// Notices a watch group's new copy of a list (<see cref="GroupPlaylists"/>) and queues a sync, so the
/// group has the whole list, its cover and its breaks in a moment instead of after the nightly sync.
/// </summary>
public sealed class GroupPlaylistListener(ILibraryManager libraryManager, ITaskManager taskManager) : IHostedService
{
    /// <summary>The copies a sync was already queued for: filling one says "updated" again.</summary>
    private readonly ConcurrentDictionary<Guid, bool> _asked = new();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Those there already are filled by the sync every start runs.
        libraryManager.ItemUpdated += OnItemUpdated;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        libraryManager.ItemUpdated -= OnItemUpdated;
        return Task.CompletedTask;
    }

    private void OnItemUpdated(object? sender, ItemChangeEventArgs e)
    {
        if (!GroupPlaylists.IsGroupCopy(e.Item) || Plugin.Instance is not { } plugin
            || !ManagedPlaylists.EnabledNames(plugin.Configuration).Contains(e.Item.GetProviderId(GroupPlaylists.ListKey)!)
            || new PlaylistBreakStore(plugin.DataFolderPath).Load().ContainsKey(e.Item.Id)
            || !_asked.TryAdd(e.Item.Id, true))
        {
            return;
        }

        taskManager.QueueScheduledTask<SyncPlaylistsTask>();
    }
}
