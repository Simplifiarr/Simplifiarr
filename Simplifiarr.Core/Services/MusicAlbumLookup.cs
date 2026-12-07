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

        // No tags: the folder's name says what it can ("Artist - Album (Year)").
        var (folderArtist, folderAlbum, folderYear) = FromFolderName(Path.GetFileName(albumFolder));

        // "Grey Tide Disc 2" is the album "Grey Tide".
        var album = Most(track => track.Tags.Album is { } tagged ? MusicAnalyzer.WithoutDisc(tagged) : null) ?? MusicAnalyzer.WithoutDisc(folderAlbum);
        var artist =
            Most(track => track.Tags.AlbumArtist) ??
            Most(track => track.Tags.Artist) ??
            folderArtist ??
            Path.GetFileName(Path.GetDirectoryName(albumFolder)) ??
            string.Empty;

        return (artist, album, Most(track => track.Tags.Year) ?? folderYear);
    }

    /// <summary>
    /// What an album folder's name says: "Low Tide - Harbour Lights (2019)"
    /// is the artist, the album and the year; "Harbour Lights [2019]" the
    /// album and year; anything else just the album.
    /// </summary>
    public static (string? Artist, string Album, string? Year) FromFolderName(string name)
    {
        var year = System.Text.RegularExpressions.Regex.Match(name, @"[\(\[]((?:19|20)\d\d)[\)\]]\s*$");
        var rest = year.Success ? name[..year.Index].Trim() : name.Trim();
        var parts = rest.Split(" - ", 2, StringSplitOptions.TrimEntries);

        return parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0
            ? (parts[0], parts[1], year.Success ? year.Groups[1].Value : null)
            : (null, rest.Length > 0 ? rest : name, year.Success ? year.Groups[1].Value : null);
    }

    /// <summary>
    /// The releases on this source the folder could be, best fit first.
    /// <paramref name="max"/>: the most track lists fetched for each name
    /// searched. <paramref name="firstFit"/>: stop at the first release that
    /// is exactly the folder (every track, no more), which usually takes one
    /// search and one track list; otherwise every candidate is fetched, for
    /// a choice to pick from. <paramref name="searchFor"/>: another artist,
    /// album and year to search by than the tags'.
    /// </summary>
    public static async Task<IReadOnlyList<MusicMatch>> FindAsync(
        IMusicAlbumSource source,
        IReadOnlyList<MusicTrack> tracks,
        string albumFolder,
        int max = 4,
        MusicLookupAnswer? answer = null,
        bool firstFit = false,
        CancellationToken cancellationToken = default,
        (string Artist, string Album, string? Year)? searchFor = null)
    {
        // What to search for: by default what the tags (or folder) agree on.
        var (artist, album, year) = searchFor ?? Guess(tracks, albumFolder);

        // "Album (Remastered) (Deluxe Edition)" is listed as "Album": only
        // brackets at the end are editions, "(Something)" at the
        // start is part of the name.
        var plain = MusicAnalyzer.WithoutEdition(album);
        var matches = new List<MusicMatch>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in new[] { album, plain }.Distinct(StringComparer.Ordinal))
        {
            // The plain name is only worth a search when the full one found nothing that fits.
            if (name != album && matches.Any(match => match.FitsWholeFolder))
            {
                break;
            }

            var fetched = 0;

            await foreach (var release in source.FindReleasesAsync(artist, name, tracks.Count, year, answer, cancellationToken))
            {
                if (!seen.Add(release.Id))
                {
                    continue;
                }

                // Only releases of this album, whatever edition; never another
                // album by the same artist. MusicBrainz is searched by artist
                // too, but a store's search isn't: a piano cover of the album
                // has its name, so the artist must be the album's as well.
                if ((MusicAnalyzer.NameMatches(release.Title, plain) || MusicAnalyzer.NameMatches(plain, release.Title)) &&
                    (source.Name == MusicAlbumSources.MusicBrainz || SameArtist(release.Artist, artist)))
                {
                    var match = MusicBrainzMatcher.Match(tracks, release);

                    // At least a third of the folder must be on it to be worth showing.
                    if (match.Tracks.Count * 3 >= tracks.Count)
                    {
                        matches.Add(match);

                        if (firstFit && IsExactly(match, tracks))
                        {
                            return [match];
                        }
                    }
                }

                if (++fetched >= max)
                {
                    break;
                }
            }
        }

        return matches
            .OrderByDescending(match => match.Score)
            .Take(max)
            .ToList();
    }

    // No artist to go by (or "Various Artists") lets any through.
    private static bool SameArtist(string found, string artist) =>
        artist.Length == 0 ||
        artist.Equals("Various Artists", StringComparison.OrdinalIgnoreCase) ||
        MusicAnalyzer.NameMatches(found, artist) ||
        MusicAnalyzer.NameMatches(artist, found);

    // Every track is on it and it has no others.
    private static bool IsExactly(MusicMatch match, IReadOnlyList<MusicTrack> tracks) =>
        match.Unmatched.Count == 0 && match.Release.TrackCount == tracks.Count;
}
