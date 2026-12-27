using System.Text.Json.Serialization;

namespace Simplifiarr.Core.Models;

/// <summary>Whose watching starts the "days after watched" clock.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MovieWatcher>))]
public enum MovieWatcher
{
    /// <summary>The person who asked for it in Seerr; anyone, when nobody asked.</summary>
    Requester,

    /// <summary>Anyone at all.</summary>
    Anyone,

    /// <summary>Every one of <see cref="RollingMovieRule.WatchedByUsers"/>.</summary>
    People
}

/// <summary>
/// Which movies a rule covers, and when they go. A movie is covered when it
/// matches any of the "which" choices, and goes when any of the "when"
/// choices says so. Favorites, kept movies and the keep tag always stay.
/// </summary>
public sealed class RollingMovieRule
{
    public Guid Id { get; set; } = Guid.NewGuid();

    // ------------------------------------------------------------ Which

    /// <summary>Radarr tags (by name).</summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>Anything requested in Seerr, by anyone.</summary>
    public bool AnyRequest { get; set; }

    /// <summary>Requested in Seerr by one of these people.</summary>
    public List<string> RequestedBy { get; set; } = [];

    /// <summary>Movies whose folder is inside one of these.</summary>
    public List<string> Folders { get; set; } = [];

    /// <summary>Picked one by one: Radarr ids.</summary>
    public List<int> MovieIds { get; set; } = [];

    /// <summary>Names for <see cref="MovieIds"/>, so the page can show them without Radarr.</summary>
    public Dictionary<int, string> MovieNames { get; set; } = [];

    /// <summary>Picked one by one, for movies Radarr doesn't have: Jellyfin ids, and their names.</summary>
    public Dictionary<string, string> JellyfinMovies { get; set; } = [];

    /// <summary>
    /// The folder and Seerr choices also cover movies Radarr doesn't have.
    /// Off unless asked for, so a rule never starts deleting more by itself.
    /// </summary>
    public bool IncludeJellyfinOnly { get; set; }

    // ------------------------------------------------------------- When

    /// <summary>Goes this many days after it has been watched.</summary>
    public int? DaysAfterWatched { get; set; }

    public MovieWatcher WatchedBy { get; set; } = MovieWatcher.Requester;

    /// <summary>For <see cref="MovieWatcher.People"/>: all of them must have watched.</summary>
    public List<string> WatchedByUsers { get; set; } = [];

    /// <summary>Goes when nobody has watched it in this many months since it arrived.</summary>
    public int? UnwatchedMonths { get; set; }

    /// <summary>Goes this many days after it arrived, watched or not.</summary>
    public int? DaysAfterAdded { get; set; }

    /// <summary>
    /// Goes when its drive is over its full limit: longest since watched
    /// first, then the longest unwatched, until the drive is under.
    /// </summary>
    public bool WhenDriveFull { get; set; }

    // ------------------------------------------------------------ How

    /// <summary>Delete for good instead of sending to the Recycle Bin.</summary>
    public bool Permanent { get; set; }

    /// <summary>For a deleted movie still seeding: remove its torrent after this many days.</summary>
    public int? SeedDays { get; set; } = 7;

    /// <summary>Or once it reaches this ratio, whichever comes first.</summary>
    public double? SeedRatio { get; set; }

    public bool IsOn { get; set; }

    public DateTime? LastRunUtc { get; set; }

    public string LastRunMessage { get; set; } = string.Empty;

    [JsonIgnore]
    public bool HasAnyMovies =>
        Tags.Count > 0 || AnyRequest || RequestedBy.Count > 0 || Folders.Count > 0 || MovieIds.Count > 0 || JellyfinMovies.Count > 0;

    /// <summary>Whether it can't be worked out without Jellyfin's list.</summary>
    [JsonIgnore]
    public bool NeedsJellyfin => JellyfinMovies.Count > 0 || IncludeJellyfinOnly;

    [JsonIgnore]
    public bool HasAnyTrigger =>
        DaysAfterWatched is > 0 || UnwatchedMonths is > 0 || DaysAfterAdded is > 0 || WhenDriveFull;
}

/// <summary>A movie with a file, in Radarr or (with a Jellyfin id) only in Jellyfin.</summary>
public sealed record RollingMovie(
    int Id,
    string Title,
    int? Year,
    string FolderPath,
    long SizeBytes,
    DateTime? AddedUtc,
    IReadOnlyList<string> Tags)
{
    public string Name => Year is { } year ? $"{Title} ({year})" : Title;

    /// <summary>Set when Radarr doesn't have it.</summary>
    public string JellyfinId { get; init; } = string.Empty;

    /// <summary>The file Jellyfin plays, which its watch history goes by.</summary>
    public string JellyfinPath { get; init; } = string.Empty;

    /// <summary>
    /// Its own files, when its folder holds other things too: only these go.
    /// Empty: the whole folder goes.
    /// </summary>
    public IReadOnlyList<string> Files { get; init; } = [];

    public bool IsJellyfinOnly => JellyfinId.Length > 0;

    public string Key => IsJellyfinOnly ? JellyfinId : Id.ToString();

    /// <summary>What goes when it's deleted.</summary>
    public IReadOnlyList<string> Targets =>
        Files.Count > 0 ? Files : [Path.TrimEndingDirectorySeparator(FolderPath.Replace('/', '\\'))];
}

/// <summary>Whether Jellyfin could say who watched a movie and whose favorite it is.</summary>
public enum MovieWatchKnowledge
{
    Known,

    /// <summary>Jellyfin is set up but its watch history doesn't have this movie.</summary>
    NotInHistory,

    /// <summary>Jellyfin isn't set up, so there are no favorites and no watches to know of.</summary>
    NoJellyfin
}

/// <summary>A movie with what is known about it from Jellyfin, Seerr and the disk.</summary>
public sealed record RollingMovieFacts(
    RollingMovie Movie,
    string? RequestedBy,
    IReadOnlyDictionary<string, DateTime?> WatchedOn,
    DateTime? RequesterWatchedUtc,
    bool AnyoneStarted,
    bool Favorite,
    bool Kept,
    bool Seeding,
    string DriveRoot,
    int SeerrMediaId,
    MovieWatchKnowledge WatchKnowledge = MovieWatchKnowledge.Known);

/// <summary>A movie a rule would delete, and why.</summary>
public sealed record MovieDeletion(
    RollingMovieFacts Facts,
    string Reason);

/// <summary>
/// What a rule would delete right now. <paramref name="NotInHistory"/> counts
/// the matching movies left alone because Jellyfin's watch history doesn't
/// have them.
/// </summary>
public sealed record MoviePlan(
    List<MovieDeletion> Deletions,
    int Matched,
    int Protected,
    int NotInHistory = 0);
