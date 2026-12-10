namespace Simplifiarr.Core.Models;

/// <summary>
/// A music playlist put together here and sent to Jellyfin: the tracks its
/// rules find, less the ones taken out by hand, plus the ones added by hand.
/// A playlist is only a list: no file is copied, moved or changed.
/// </summary>
public sealed class MusicPlaylist
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    /// <summary>Whether the rules pick tracks. Off: only the tracks added by hand.</summary>
    public bool UseRules { get; set; }

    public PlaylistRules Rules { get; set; } = new();

    /// <summary>Sent again after each scan, so new music the rules match joins it.</summary>
    public bool KeepUpdated { get; set; } = true;

    /// <summary>Tracks added by hand.</summary>
    public List<PlaylistTrackRef> Added { get; set; } = [];

    /// <summary>Tracks the rules match that were taken out by hand.</summary>
    public List<PlaylistTrackRef> Removed { get; set; } = [];

    public string? JellyfinPlaylistId { get; set; }

    /// <summary>The name it was last sent with, so a rename reaches Jellyfin.</summary>
    public string? SentName { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime? LastSentUtc { get; set; }

    public int LastSentCount { get; set; }

    /// <summary>
    /// The Jellyfin item ids it held after it was last sent, so a track added
    /// or taken out in Jellyfin since can be told apart and kept that way.
    /// </summary>
    public List<string>? LastSentIds { get; set; }

    /// <summary>What happened the last time it was sent, when that went wrong.</summary>
    public string? LastProblem { get; set; }
}

/// <summary>
/// What a track needs to have to be in a rules playlist. Every rule that's
/// filled in must hold; within one rule, any of its values will do.
/// </summary>
public sealed class PlaylistRules
{
    /// <summary>Any of these genres.</summary>
    public List<string> Genres { get; set; } = [];

    /// <summary>By any of these artists (the track's or the album's).</summary>
    public List<string> Artists { get; set; } = [];

    /// <summary>Any of these words in its title, album, artist, genre or folder ("lofi", "chill").</summary>
    public List<string> Words { get; set; } = [];

    /// <summary>None of these words anywhere in it ("live", "remix").</summary>
    public List<string> NotWords { get; set; } = [];

    public int? YearFrom { get; set; }

    public int? YearTo { get; set; }

    /// <summary>Added to the library within this many days.</summary>
    public int? AddedWithinDays { get; set; }

    /// <summary>At most this many of the tracks the rules find.</summary>
    public int? MaxTracks { get; set; }

    public PlaylistOrder Order { get; set; } = PlaylistOrder.ByAlbum;

    /// <summary>True when no rule is filled in, so the rules would pick nothing.</summary>
    public bool IsEmpty =>
        Genres.Count == 0 && Artists.Count == 0 && Words.Count == 0 &&
        YearFrom is null && YearTo is null && AddedWithinDays is null;
}

public enum PlaylistOrder
{
    ByAlbum,
    Shuffle,
    NewestFirst
}

/// <summary>
/// A track picked or left out by hand. Its path finds it; when the file has
/// moved since, its artist and title still can.
/// </summary>
public sealed record PlaylistTrackRef(string Path, string Artist, string Title);

/// <summary>What is kept on disk: the Jellyfin user the playlists belong to, and the playlists.</summary>
public sealed class PlaylistStore
{
    public string? UserId { get; set; }

    public string? UserName { get; set; }

    /// <summary>
    /// Sends the rules playlists that keep themselves up to date again every
    /// night at <see cref="NightlyTime"/>, without a Scan, so music added
    /// during the day joins them.
    /// </summary>
    public bool UpdateNightly { get; set; }

    /// <summary>Local time, "HH:mm".</summary>
    public string NightlyTime { get; set; } = "04:00";

    /// <summary>When the nightly update last ran, local time.</summary>
    public DateTime? LastNightlyLocal { get; set; }

    public List<MusicPlaylist> Playlists { get; set; } = [];
}
