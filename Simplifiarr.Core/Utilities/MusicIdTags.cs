using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Utilities;

/// <summary>
/// The MusicBrainz id tags, named as MusicBrainz Picard names them: Vorbis
/// comments (FLAC, Ogg, Opus) use the upper-case name, MP3 and M4A the
/// spelled-out one. Jellyfin and Lidarr read both.
/// </summary>
public static class MusicIdTags
{
    public sealed record IdTag(string Vorbis, string Named, Func<MusicTags, string?> Get, Action<MusicTags, string?> Set);

    public static readonly IReadOnlyList<IdTag> All =
    [
        new("MUSICBRAINZ_ALBUMID", "MusicBrainz Album Id", tags => tags.MbAlbumId, (tags, value) => tags.MbAlbumId = value),
        new("MUSICBRAINZ_RELEASEGROUPID", "MusicBrainz Release Group Id", tags => tags.MbReleaseGroupId, (tags, value) => tags.MbReleaseGroupId = value),
        new("MUSICBRAINZ_ALBUMARTISTID", "MusicBrainz Album Artist Id", tags => tags.MbAlbumArtistId, (tags, value) => tags.MbAlbumArtistId = value),
        new("MUSICBRAINZ_ARTISTID", "MusicBrainz Artist Id", tags => tags.MbArtistId, (tags, value) => tags.MbArtistId = value),
        new("MUSICBRAINZ_TRACKID", "MusicBrainz Track Id", tags => tags.MbRecordingId, (tags, value) => tags.MbRecordingId = value),
        new("MUSICBRAINZ_RELEASETRACKID", "MusicBrainz Release Track Id", tags => tags.MbReleaseTrackId, (tags, value) => tags.MbReleaseTrackId = value)
    ];

    /// <summary>The recording id: an MP3 keeps it in a UFID frame, which ffmpeg can't write.</summary>
    public static bool IsRecording(IdTag tag) => tag.Vorbis == "MUSICBRAINZ_TRACKID";

    /// <summary>
    /// Whether Simplifiarr can write the ids to this kind of file: ffmpeg
    /// keeps only the M4A tags it knows, so there they'd be dropped.
    /// </summary>
    public static bool CanWrite(string extension) =>
        extension.ToLowerInvariant() is ".flac" or ".ogg" or ".opus" or ".mp3";

    /// <summary>The ids worth writing to this kind of file.</summary>
    public static IEnumerable<IdTag> For(string extension) =>
        !CanWrite(extension)
            ? []
            : extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
                ? All.Where(tag => !IsRecording(tag))
                : All;

    public static bool IsVorbis(string extension) =>
        extension.ToLowerInvariant() is ".flac" or ".ogg" or ".opus";
}
