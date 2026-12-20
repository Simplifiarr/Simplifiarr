namespace Simplifiarr.Core.Models;

public class MusicMetadata
{
    public string Title { get; set; } =
        string.Empty;

    public string? Artist { get; set; }

    public string? Album { get; set; }

    /// <summary>The album's own artist, when the file has one: a guest's track keeps the album's.</summary>
    public string? AlbumArtist { get; set; }

    public double? TrackNumber { get; set; }

    public MusicMetadataSource Source { get; set; }
}
