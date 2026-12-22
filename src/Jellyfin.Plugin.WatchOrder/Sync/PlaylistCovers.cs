using System.Globalization;
using System.Text;
using Jellyfin.Plugin.WatchOrder.Sources;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;

namespace Jellyfin.Plugin.WatchOrder.Sync;

/// <summary>
/// Gives each playlist its own cover (made by <c>tools/lists/covers.py</c>: text and shapes only, no
/// artwork, so nothing is spoiled) instead of Jellyfin's collage of posters. A cover is set once per
/// playlist; whatever the user does with the image afterwards is left alone.
///
/// The image is kept in the plugin's data folder, one copy per playlist, because Jellyfin replaces
/// images in a playlist's own metadata folder with a new collage on every refresh. (Approach learned
/// from the Doomsday plugin, github.com/tjklint/jellyfin-doomsday, GPL-3.0.)
/// </summary>
public sealed class PlaylistCovers(ILibraryManager libraryManager, IFileSystem fileSystem, string dataFolder)
{
    private readonly string _folder = Path.Combine(dataFolder, "covers");

    /// <summary>The cover's file name for a playlist: "Fast &amp; Furious Release" → "fast-furious-release".</summary>
    public static string Slug(string playlistName)
    {
        var sb = new StringBuilder(playlistName.Length);
        foreach (var c in playlistName.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                sb.Append(c);
            }
            else if (c != '\'' && sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }
        }

        return sb.ToString().Trim('-');
    }

    /// <summary>Whether the plugin ships a cover for this playlist.</summary>
    public static bool IsShipped(string playlistName) =>
        typeof(PlaylistCovers).Assembly.GetManifestResourceInfo(Resource(playlistName)) is not null;

    private static string Resource(string playlistName) => $"covers/{Slug(playlistName)}.jpg";

    /// <summary>The shipped cover, or one downloaded with a newer list, or null.</summary>
    private static Stream? Open(string playlistName)
    {
        if (typeof(PlaylistCovers).Assembly.GetManifestResourceStream(Resource(playlistName)) is { } shipped)
        {
            return shipped;
        }

        var downloaded = BuiltInLists.DownloadFolder is { } lists ? ListDownloader.CoverPath(lists, playlistName) : null;
        return downloaded is not null && File.Exists(downloaded) ? File.OpenRead(downloaded) : null;
    }

    private string MarkerFor(Guid playlistId) => Path.Combine(_folder, Id(playlistId) + ".set");

    private string ImageFor(Guid playlistId) => Path.Combine(_folder, Id(playlistId) + ".jpg");

    private static string Id(Guid playlistId) => playlistId.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>Whether this playlist still needs its cover and there is one for it.</summary>
    public bool IsDue(Playlist playlist, string playlistName)
    {
        if (File.Exists(MarkerFor(playlist.Id)))
        {
            return false;
        }

        using var cover = Open(playlistName);
        return cover is not null;
    }

    /// <summary>Sets the cover. An image the user chose (one Jellyfin didn't generate) is kept.</summary>
    public async Task ApplyAsync(Playlist playlist, string playlistName, CancellationToken ct)
    {
        // The cached instance: a refresh Jellyfin has queued saves that one, and would undo the change otherwise.
        var item = libraryManager.GetItemById(playlist.Id) ?? playlist;
        var current = item.GetImageInfo(ImageType.Primary, 0);
        var generated = current is null
            || (current.IsLocalFile && fileSystem.ContainsSubPath(item.GetInternalMetadataPath(), current.Path));

        Directory.CreateDirectory(_folder);
        if (generated)
        {
            var path = ImageFor(playlist.Id);
            using (var cover = Open(playlistName) ?? throw new FileNotFoundException("No cover for this playlist."))
            {
                var file = File.Create(path);
                await using (file.ConfigureAwait(false))
                {
                    await cover.CopyToAsync(file, ct).ConfigureAwait(false);
                }
            }

            // Jellyfin would find an old collage in the metadata folder again and put it back.
            if (current is not null && File.Exists(current.Path))
            {
                File.Delete(current.Path);
            }

            item.SetImagePath(ImageType.Primary, 0, fileSystem.GetFileInfo(path));
            await item.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, ct).ConfigureAwait(false);
        }

        await File.WriteAllTextAsync(MarkerFor(playlist.Id), string.Empty, ct).ConfigureAwait(false);
    }

    /// <summary>Removes a deleted playlist's copy of its cover.</summary>
    public void Forget(Guid playlistId)
    {
        File.Delete(ImageFor(playlistId));
        File.Delete(MarkerFor(playlistId));
    }
}
