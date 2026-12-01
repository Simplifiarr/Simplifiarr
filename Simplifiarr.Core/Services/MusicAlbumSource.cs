namespace Simplifiarr.Core.Services;

/// <summary>The names albums can be found on, as the review shows them.</summary>
public static class MusicAlbumSources
{
    public const string MusicBrainz = "MusicBrainz";

    public const string Apple = "Apple";

    public const string Deezer = "Deezer";
}

/// <summary>
/// How one lookup went: whether any of its requests got no answer (timed
/// out, "busy", a server error). Nothing found then means nothing; nothing
/// found while every request was answered means the source hasn't got it.
/// </summary>
public sealed class MusicLookupAnswer
{
    public bool Unanswered { get; set; }

    /// <summary>
    /// Wait out a source that's turning requests away, instead of giving up
    /// on it straight away: for going back over what it didn't answer.
    /// </summary>
    public bool Patient { get; init; }
}

/// <summary>A site albums can be looked up on, with their track lists.</summary>
public interface IMusicAlbumSource
{
    /// <summary>As the review shows it, one of <see cref="MusicAlbumSources"/>.</summary>
    string Name { get; }

    /// <summary>
    /// Releases that might be this album, best guesses first. Each one's
    /// track list is fetched only when it is reached, so stopping at the
    /// first that fits asks for no more.
    /// </summary>
    IAsyncEnumerable<MbRelease> FindReleasesAsync(
        string artist,
        string album,
        int trackCount,
        string? year,
        MusicLookupAnswer? answer = null,
        CancellationToken cancellationToken = default);
}
