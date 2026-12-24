namespace Jellyfin.Plugin.WatchOrder.Sources;

/// <summary>
/// One step in a watch order. Deliberately carries no episode titles or synopses:
/// episodes are identified by show + season + episode number only.
/// </summary>
/// <param name="SeriesName">Show name, or null for a movie/special.</param>
/// <param name="Season">Season number for episodes.</param>
/// <param name="Episode">Episode number for episodes.</param>
/// <param name="MovieTitle">Movie title, only set for non-episode entries.</param>
/// <param name="Year">Release/air year, used to tell apart same-named shows or movies.</param>
/// <param name="Ids">The movie's database ids, if its list gives them (a show's come from <see cref="IdStore"/>).</param>
/// <param name="MovieAltTitles">Other titles the movie is known by (e.g. regional titles).</param>
public sealed record WatchOrderEntry(
    string? SeriesName,
    int? Season,
    int? Episode,
    string? MovieTitle,
    int? Year,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? MovieAltTitles = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? SeriesYear = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    DatabaseIds? Ids = null)
{
    // SeriesYear: the show's premiere year, from a built-in list's "@ Show (2023)" line. Unlike
    // Year (a hint), it's strict: only a series that premiered that year matches, so e.g.
    // "Doctor Who (2023)" can never match "Doctor Who (2005)" and play the wrong episodes.

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEpisode => SeriesName is not null && Season is not null && Episode is not null;

    /// <summary>
    /// The list line this entry came from, when TheTVDB numbers it differently
    /// ("S01E01-E15 | tvdb: S01E01-E13"). See <c>LibraryMatcher.Resolve</c>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public TwoNumberings? Numberings { get; init; }

    /// <summary>The day it aired or came out, where the guide says (for working out breaks).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? Aired { get; init; }

    /// <summary>A few minutes long (a One-Shot, a web clip): it doesn't count towards how long someone's been watching.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsShort { get; init; }

    /// <summary>The recommended break after this entry, if any.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ListBreak? BreakAfter { get; init; }
}

/// <summary>
/// The same stretch of a watch order in both numberings. Lists follow the Nitrate database, where a
/// two-part episode is two episodes; TheTVDB's numbers are for libraries whose files use those.
/// A class, not a record: every entry of a line shares one, and that's how they're told apart.
/// </summary>
public sealed class TwoNumberings
{
    public IReadOnlyList<WatchOrderEntry> Nitrate { get; internal set; } = [];

    public IReadOnlyList<WatchOrderEntry> Tvdb { get; internal set; } = [];
}

/// <summary>A playlist to build: its name and its ordered entries.</summary>
public sealed record WatchOrderList(string PlaylistName, IReadOnlyList<WatchOrderEntry> Entries)
{
    /// <summary>Built-in lists only: true if the franchise has more coming, false if finished.</summary>
    public bool? Ongoing { get; init; }

    /// <summary>
    /// Spoiler-free description shown on the playlist in Jellyfin (its overview) and on the settings
    /// page: what the order is and who it's best for.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>Made on this server in the plugin's settings (see <see cref="OwnLists"/>).</summary>
    public bool Own { get; init; }
}
