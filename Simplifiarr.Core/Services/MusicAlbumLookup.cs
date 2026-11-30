using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services;

/// <summary>Finds the MusicBrainz releases an album folder could be, best fit first.</summary>
public static class MusicAlbumLookup
{
    /// <summary>The album, artist and year the tracks agree on most; the folder names when there are no tags.</summary>
    public static (string Artist, string Album, string? Year) Guess(IReadOnlyList<MusicTrack> tracks, string albumFolder)
    {
        string? Most(Func<MusicTrack, string?> pick) =>
            tracks.Select(pick)
                .Where(value => value is not null)
                .GroupBy(value => value!, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(group => group.Count())
                .FirstOrDefault()?.Key;

        var album = Most(track => track.Tags.Album) ?? Path.GetFileName(albumFolder);
        var artist = Most(track => track.Tags.AlbumArtist) ?? Most(track => track.Tags.Artist) ?? Path.GetFileName(Path.GetDirectoryName(albumFolder)) ?? string.Empty;

        return (artist, album, Most(track => track.Tags.Year));
    }

    public static async Task<IReadOnlyList<MusicMatch>> FindAsync(IMusicBrainzClient musicBrainz, IReadOnlyList<MusicTrack> tracks, string albumFolder, int max = 4)
    {
        var (artist, album, year) = Guess(tracks, albumFolder);

        // "Album (Remastered) (Deluxe Edition)" is listed as "Album": only
        // brackets at the end are editions, "(Something)" at the
        // start is part of the name.
        var plain = MusicAnalyzer.WithoutEdition(album);

        var releases = await musicBrainz.FindReleasesAsync(artist, album, tracks.Count, year);

        if (plain != album)
        {
            releases = releases.Concat(await musicBrainz.FindReleasesAsync(artist, plain, tracks.Count, year)).DistinctBy(release => release.Id).ToList();
        }

        return releases
            // Only releases of this album, whatever edition; never another album by the same artist.
            .Where(release => MusicAnalyzer.NameMatches(release.Title, plain) || MusicAnalyzer.NameMatches(plain, release.Title))
            .Select(release => MusicBrainzMatcher.Match(tracks, release))
            // At least a third of the folder must be on it to be worth showing.
            .Where(match => match.Tracks.Count * 3 >= tracks.Count)
            .OrderByDescending(match => match.Score)
            .Take(max)
            .ToList();
    }
}
