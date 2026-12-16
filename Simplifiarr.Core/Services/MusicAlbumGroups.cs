using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Which tracks are one album, and whose album it is. An album stays together
/// in one folder: a track with another artist, or without an album artist, is
/// still on the album its tags name. Pure: nothing is read or changed here.
/// </summary>
public static partial class MusicAlbumGroups
{
    public const string Various = "Various Artists";

    /// <summary>
    /// The one artist an album's folder is under: the album artist most of its
    /// tracks name, else the artist most are by ("Low Tide feat. Gulls" is by
    /// Low Tide), else Various Artists. Null when no track names anyone.
    /// </summary>
    public static string? ArtistOf(IReadOnlyCollection<MusicTrack> tracks)
    {
        var named = tracks.Select(track => Blank(track.Tags.AlbumArtist)).OfType<string>().ToList();

        // A few tracks' album artist only speaks for the rest when it isn't just a stray one.
        if (named.Count * 4 >= tracks.Count && Most(named, named.Count) is { } albumArtist)
        {
            return albumArtist;
        }

        var artists = tracks.Select(track => Blank(track.Tags.AlbumArtist) ?? Blank(track.Tags.Artist)).OfType<string>().ToList();

        return artists.Count == 0
            ? null
            : Most(artists, artists.Count) ?? Most(artists.Select(Lead).ToList(), artists.Count) ?? Various;
    }

    /// <summary>The year most of the album's tracks have, so one odd track doesn't name a second folder.</summary>
    public static string? YearOf(IEnumerable<MusicTrack> tracks) =>
        tracks.Select(track => Blank(track.Tags.Year)).OfType<string>().GroupBy(Year).OrderByDescending(group => group.Count()).FirstOrDefault()?.First();

    /// <summary>
    /// The albums among tracks lying together. The same album name is one
    /// album, unless its tracks can't all be on it: two artists' albums of
    /// one name ("Greatest Hits") both have a track 1.
    /// </summary>
    public static List<List<MusicTrack>> Split(IEnumerable<MusicTrack> tracks)
    {
        var albums = new List<List<MusicTrack>>();

        foreach (var album in tracks.Where(track => Blank(track.Tags.Album) is not null).GroupBy(AlbumKey))
        {
            var list = album.ToList();
            var byArtist = list.GroupBy(ArtistKey).Select(group => group.ToList()).ToList();

            var severalAlbums =
                byArtist.Count > 1 &&
                (list.All(track => Blank(track.Tags.AlbumArtist) is not null) || byArtist.All(group => group.Count > 1)) &&
                Clash(byArtist);

            albums.AddRange(severalAlbums ? byArtist : [list]);
        }

        return albums;
    }

    /// <summary>
    /// Whether two folders' tracks of one album name, under different
    /// artists, are parts of one album: the same MusicBrainz release, or
    /// track numbers that fit together, with one of them missing some, in the
    /// same year. Anything less sure is left apart.
    /// </summary>
    public static bool SameAlbum(IReadOnlyList<MusicTrack> one, IReadOnlyList<MusicTrack> other)
    {
        static HashSet<string> Set(IEnumerable<MusicTrack> tracks, Func<MusicTags, string?> value) =>
            tracks.Select(track => Blank(value(track.Tags))).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (Set(one, tags => tags.MbAlbumId).Overlaps(Set(other, tags => tags.MbAlbumId)))
        {
            return true;
        }

        var oneGroup = Set(one, tags => tags.MbReleaseGroupId);
        var otherGroup = Set(other, tags => tags.MbReleaseGroupId);
        var sameGroup = oneGroup.Overlaps(otherGroup);

        if (oneGroup.Count > 0 && otherGroup.Count > 0 && !sameGroup)
        {
            return false;
        }

        var oneYear = YearOf(one);
        var otherYear = YearOf(other);

        if (!sameGroup && (oneYear is null || otherYear is null || Year(oneYear) != Year(otherYear)))
        {
            return false;
        }

        return one.Concat(other).All(track => track.Tags.Track is > 0) &&
               !Clash([one, other]) &&
               (HasGaps(one) || HasGaps(other));
    }

    public static string AlbumKey(MusicTrack track) =>
        MusicAnalyzer.Key(MusicAnalyzer.WithoutDisc(track.Tags.Album ?? string.Empty)) is { Length: > 0 } key ? key : (track.Tags.Album ?? string.Empty).Trim();

    // The same place on the album, taken by tracks of two of the groups.
    private static bool Clash(IEnumerable<IReadOnlyList<MusicTrack>> groups) =>
        groups
            .SelectMany(group => group.Where(track => track.Tags.Track is > 0).Select(track => (track.OnDisc, track.Tags.Track)).Distinct())
            .GroupBy(place => place)
            .Any(place => place.Count() > 1);

    private static bool HasGaps(IReadOnlyList<MusicTrack> tracks) =>
        tracks.GroupBy(track => track.OnDisc).Any(disc => disc.Max(track => track.Tags.Track) > disc.Select(track => track.Tags.Track).Distinct().Count());

    private static string ArtistKey(MusicTrack track) =>
        MusicAnalyzer.Key(Blank(track.Tags.AlbumArtist) ?? Blank(track.Tags.Artist) ?? string.Empty);

    // The name more than half have; null when none does.
    private static string? Most(IReadOnlyCollection<string> names, int of) =>
        names.GroupBy(MusicAnalyzer.Key).OrderByDescending(group => group.Count()).FirstOrDefault() is { } top && top.Count() * 2 > of
            ? top.GroupBy(name => name).OrderByDescending(group => group.Count()).First().Key
            : null;

    private static string Lead(string artist) =>
        Guests().Split(artist, 2)[0].Trim() is { Length: > 0 } lead ? lead : artist;

    private static string Year(string year) => year.Length >= 4 ? year[..4] : year;

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    [GeneratedRegex(@"\s*[\(\[]?\b(?:feat|ft|featuring)\b\.?\s*|\s*[;×]\s*|,\s+|\s+(?:&|x|with|and)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex Guests();
}
