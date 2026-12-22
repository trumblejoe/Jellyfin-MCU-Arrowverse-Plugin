using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.WatchOrder.Sync;

namespace Jellyfin.Plugin.WatchOrder.Sources;

/// <summary>A show's or movie's ids in the databases Jellyfin identifies libraries with.</summary>
public sealed record DatabaseIds(
    [property: JsonPropertyName("tmdb")] int? Tmdb = null,
    [property: JsonPropertyName("imdb")] string? Imdb = null,
    [property: JsonPropertyName("tvdb")] int? Tvdb = null,
    [property: JsonPropertyName("nitrate")] string? Nitrate = null)
{
    /// <summary>
    /// The provider name of the Nitrate Metadata DB plugin (github.com/trumblejoe/nitrate-metadata-db),
    /// whose ids look like "tv-0a1b2c3d" and "mv-0a1b2c3d".
    /// </summary>
    public const string NitrateProvider = "NitrateDb";

    [JsonIgnore]
    public bool IsEmpty => Tmdb is null && Imdb is null && Tvdb is null && Nitrate is null;
}

/// <summary>
/// The ids for shows and for the MCU guide's movies (<c>Lists/ids.json</c>, written by
/// <c>tools/lists/ids.py</c>). Movies in the built-in lists carry theirs on the "movie:" line.
/// Like the lists, a newer copy is downloaded when a Backup data URL is set.
/// </summary>
public sealed partial class IdStore
{
    public const string FileName = "ids.json";

    private readonly Dictionary<string, List<(int Year, DatabaseIds Ids)>> _shows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DatabaseIds> _movies;

    private IdStore(IdFile file)
    {
        foreach (var (key, ids) in file.Shows ?? [])
        {
            if (KeyYear().Match(key) is not { Success: true } m || ids is null || ids.IsEmpty)
            {
                continue;
            }

            var name = LibraryMatcher.Normalize(key);
            if (!_shows.TryGetValue(name, out var list))
            {
                _shows[name] = list = [];
            }

            list.Add((int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), ids));
        }

        _movies = file.Movies ?? [];
    }

    public int Count => _shows.Count + _movies.Count;

    public static IdStore Empty { get; } = new(new IdFile(null, null));

    /// <exception cref="JsonException">The text isn't an id file.</exception>
    public static IdStore Parse(string json) =>
        new(JsonSerializer.Deserialize<IdFile>(json) ?? throw new JsonException("Empty id file."));

    /// <summary>The downloaded copy if there's a good one, else the one shipped with the plugin.</summary>
    public static IdStore Load(string? downloadFolder)
    {
        try
        {
            if (downloadFolder is not null && Path.Combine(downloadFolder, FileName) is var path && File.Exists(path))
            {
                return Parse(File.ReadAllText(path));
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Fall through to the shipped copy.
        }

        return Shipped.Value;
    }

    private static readonly Lazy<IdStore> Shipped = new(() =>
    {
        using var stream = typeof(IdStore).Assembly.GetManifestResourceStream(FileName);
        if (stream is null)
        {
            return Empty;
        }

        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    });

    /// <summary>
    /// The ids of a list's or guide's show. With a strict premiere year ("@ Doctor Who (2023)"), the
    /// show that premiered nearest to it; else the newest one that had started by the air year.
    /// </summary>
    public DatabaseIds? Show(string name, int? premiered, int? aired)
    {
        if (!_shows.TryGetValue(LibraryMatcher.Normalize(name), out var candidates))
        {
            return null;
        }

        if (premiered is { } year)
        {
            var best = candidates.MinBy(c => Math.Abs(c.Year - year));
            return Math.Abs(best.Year - year) <= 1 ? best.Ids : null;
        }

        // A name shared by several shows says nothing without a year.
        return candidates.Count == 1
            ? candidates[0].Ids
            : candidates.Where(c => aired is not null && c.Year <= aired).OrderByDescending(c => c.Year).Select(c => c.Ids).FirstOrDefault();
    }

    /// <summary>The ids of a movie on the MCU guide.</summary>
    public DatabaseIds? Movie(string title, int? year) =>
        year is { } y ? _movies.GetValueOrDefault(MovieKey(title, y)) : null;

    /// <summary>A hash of the title and year, so the file never holds a title from the guide.</summary>
    public static string MovieKey(string title, int year) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            LibraryMatcher.Normalize(title) + "|" + year.ToString(CultureInfo.InvariantCulture))))[..16];

    [GeneratedRegex(@"\((\d{4})\)$")]
    private static partial Regex KeyYear();

    private sealed record IdFile(
        [property: JsonPropertyName("shows")] Dictionary<string, DatabaseIds>? Shows,
        [property: JsonPropertyName("movies")] Dictionary<string, DatabaseIds>? Movies);
}
