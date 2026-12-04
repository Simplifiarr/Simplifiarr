using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services;

/// <summary>A tag change for one track.</summary>
public sealed record MusicTagChange(string Field, string? Before, string After);

/// <summary>How a track was lined up with a release's track.</summary>
public enum MusicTrackMatchedBy
{
    /// <summary>The same title (or the same apart from "Remastered").</summary>
    Title,

    /// <summary>The same title before its brackets: "Pier (A vs. B)" and "Pier (B vs. A)".</summary>
    MainTitle,

    /// <summary>
    /// The same disc and number on a release its other tracks proved right,
    /// though the titles differ: someone should say it's the same track.
    /// </summary>
    Number,

    /// <summary>Its sound: AcoustID heard it as this very recording, whatever its name says.</summary>
    Sound
}

/// <summary>What MusicBrainz would change on one track.</summary>
public sealed record MusicTrackProposal(string Path, MusicTags NewTags, IReadOnlyList<MusicTagChange> Changes, MusicTrackMatchedBy By = MusicTrackMatchedBy.Title)
{
    /// <summary>Its title in the file and on the release, for asking whether they're one track.</summary>
    public string? OldTitle { get; init; }
}

/// <summary>How well a release fits an album folder, and the tags it would write.</summary>
public sealed record MusicMatch(
    MbRelease Release,
    double Score,
    IReadOnlyList<MusicTrackProposal> Tracks,
    IReadOnlyList<string> Unmatched)
{
    public int Changing => Tracks.Count(track => track.Changes.Count > 0);

    /// <summary>
    /// Nearly every track is on this release. Writing a release that only
    /// fits part of a folder would give half the album a new name and
    /// split it in two in every player.
    /// </summary>
    public bool FitsWholeFolder => Unmatched.Count == 0 || Tracks.Count >= (Tracks.Count + Unmatched.Count) * 0.9;
}

/// <summary>
/// Lines a folder's tracks up with a MusicBrainz release: by title first,
/// then by disc and track number, then by the number in the file name.
/// Pure: nothing is read or written.
/// </summary>
public static partial class MusicBrainzMatcher
{
    /// <summary>
    /// Lines the tracks up with the release. <paramref name="heard"/>: the
    /// recordings each track was heard as (by its fingerprint), which line
    /// it up before any name does.
    /// </summary>
    public static MusicMatch Match(IReadOnlyList<MusicTrack> tracks, MbRelease release, bool chosen = false, IReadOnlyDictionary<string, IReadOnlySet<string>>? heard = null)
    {
        var all =
            release.Media
                .SelectMany(medium => medium.Tracks.Select(track => (Medium: medium.Position, Track: track)))
                .ToList();

        var used = new HashSet<(int, int)>();
        var found = new Dictionary<string, (int Medium, MbTrack Track)>(StringComparer.OrdinalIgnoreCase);
        var how = new Dictionary<string, MusicTrackMatchedBy>(StringComparer.OrdinalIgnoreCase);
        var multiDisc = release.Media.Count > 1;

        var ordered =
            tracks.OrderBy(track => track.Tags.Disc ?? 1).ThenBy(track => track.Tags.Track ?? int.MaxValue).ThenBy(track => track.Path).ToList();

        (int Medium, MbTrack Track)? Pick(MusicTrack track, Func<(int Medium, MbTrack Track), bool> fits)
        {
            var disc = track.Tags.Disc ?? 1;

            return all.Where(candidate => !used.Contains((candidate.Medium, candidate.Track.Position)) && fits(candidate))
                .OrderBy(candidate => candidate.Medium == disc ? 0 : 1)
                .ThenBy(candidate => Math.Abs(candidate.Track.Position - (track.Tags.Track ?? candidate.Track.Position)))
                .Cast<(int Medium, MbTrack Track)?>()
                .FirstOrDefault();
        }

        // Each pass only looks at tracks the earlier passes left, so an exact
        // title always wins over a looser one.
        var passes = new List<(MusicTrackMatchedBy By, Func<MusicTrack, (int Medium, MbTrack Track)?> Find)>
        {
            // 0. Its sound: the recording it was heard as.
            (MusicTrackMatchedBy.Sound, track => heard?.GetValueOrDefault(track.Path) is { Count: > 0 } recordings
                ? Pick(track, candidate => candidate.Track.RecordingId is { } id && recordings.Contains(id))
                : null),

            // 1. The same title.
            (MusicTrackMatchedBy.Title, track => Pick(track, candidate => MusicAnalyzer.Key(candidate.Track.Title) == MusicAnalyzer.TrackKey(track))),

            // 2. The same title apart from "Remastered" and the like - never
            //    "(Live)", "(Demo)", "(Writing Session)": those are other recordings.
            (MusicTrackMatchedBy.Title, track => Pick(track, candidate => Plain(candidate.Track.Title) == Plain(track.Tags.Title ?? MusicAnalyzer.TrackKey(track)) && Plain(candidate.Track.Title).Length > 0)),

            // 3. The same title before its brackets, at the same number: the
            //    credits in them are often written another way ("Gulls"
            //    or "The Gulls", in another order). A bracket can also make
            //    it another recording ("(Live)"), hence the number.
            (MusicTrackMatchedBy.MainTitle, track => track.Tags.Title is { } title && Main(title) is { Length: > 0 } main && (track.Tags.Track ?? NumberInName(track.Path)) is { } at
                ? Pick(track, candidate => candidate.Medium == (track.Tags.Disc ?? 1) && candidate.Track.Position == at && Main(candidate.Track.Title) == main && SameVersion(title, candidate.Track.Title))
                : null),

            // 4. The same title before its brackets and the same version, at
            //    another number: "(Album Version)" moved to the other side.
            (MusicTrackMatchedBy.MainTitle, track => track.Tags.Title is { } title && Main(title) is { Length: > 0 } main
                ? Pick(track, candidate => Main(candidate.Track.Title) == main && SameVersion(title, candidate.Track.Title))
                : null),

            // 5. The same disc and number. An untitled track takes it as it
            //    is; a titled one is asked about, since its title differs -
            //    never a live or demo one for the album's track.
            (MusicTrackMatchedBy.Number, track => (track.Tags.Track ?? NumberInName(track.Path)) is { } position
                ? Pick(track, candidate => candidate.Medium == (track.Tags.Disc ?? 1) && candidate.Track.Position == position && (track.Tags.Title is null || SameVersion(track.Tags.Title, candidate.Track.Title)))
                : null)
        };

        // 6. A release someone chose (typed in, picked, or already in the
        //    tags), just as big as the folder, with one track of a title
        //    left on each side: they're the same, however the version is
        //    written ("Acquiesce (Live at G-Mex)" and "Acquiesce"). Found
        //    by searching, a live track never takes the album's.
        if (chosen && all.Count == tracks.Count)
        {
            passes.Add((MusicTrackMatchedBy.MainTitle, track =>
            {
                if (track.Tags.Title is not { } title || Main(title) is not { Length: > 0 } main)
                {
                    return null;
                }

                var ours = ordered.Count(other => !found.ContainsKey(other.Path) && other.Tags.Title is { } its && Main(its) == main);
                var theirs = all.Where(candidate => !used.Contains((candidate.Medium, candidate.Track.Position)) && Main(candidate.Track.Title) == main).ToList();

                return ours == 1 && theirs.Count == 1 ? theirs[0] : null;
            }));
        }

        for (var index = 0; index < passes.Count; index++)
        {
            var (by, pass) = passes[index];

            // Lining tracks up by number is only safe once the titles have
            // shown this is the right release.
            if (by == MusicTrackMatchedBy.Number)
            {
                var titled = ordered.Count(track => track.Tags.Title is not null);

                if (titled > 0 && found.Count * 2 < titled)
                {
                    break;
                }
            }

            foreach (var track in ordered.Where(track => !found.ContainsKey(track.Path)))
            {
                if (pass(track) is { } match)
                {
                    used.Add((match.Medium, match.Track.Position));
                    found[track.Path] = match;
                    how[track.Path] = by == MusicTrackMatchedBy.Number && track.Tags.Title is null ? MusicTrackMatchedBy.Title : by;
                }
            }
        }


        var proposals = new List<MusicTrackProposal>();
        var unmatched = new List<string>();

        // Another site's ids aren't MusicBrainz's.
        var ids = release.Source == MusicAlbumSources.MusicBrainz;

        foreach (var track in ordered)
        {
            if (!found.TryGetValue(track.Path, out var match))
            {
                unmatched.Add(track.Path);
                continue;
            }

            var tags = new MusicTags
            {
                Title = match.Track.Title,
                Artist = match.Track.Artist,
                AlbumArtist = release.Artist,
                Album = release.Title,
                Track = match.Track.Position,
                Disc = multiDisc ? match.Medium : track.Tags.Disc,
                Year = release.Year ?? track.Tags.Year,
                MbAlbumId = ids && release.Id.Length > 0 ? release.Id : null,
                MbReleaseGroupId = ids ? release.ReleaseGroupId : null,
                MbAlbumArtistId = ids ? release.ArtistId : null,
                MbArtistId = ids ? match.Track.ArtistId : null,
                MbRecordingId = ids ? match.Track.RecordingId : null,
                MbReleaseTrackId = ids ? match.Track.Id : null
            };

            proposals.Add(new MusicTrackProposal(track.Path, tags, Changes(track.Tags, tags), how[track.Path]) { OldTitle = track.Tags.Title });
        }

        // Most of the folder matched, and the release isn't far bigger or smaller.
        var matched = proposals.Count / (double)Math.Max(1, tracks.Count);
        var sizeFit = Math.Min(tracks.Count, release.TrackCount) / (double)Math.Max(1, Math.Max(tracks.Count, release.TrackCount));

        return new MusicMatch(release, matched * 0.8 + sizeFit * 0.2, proposals, unmatched);
    }

    /// <summary>The best fit among the releases, if any fits at all.</summary>
    public static MusicMatch? Best(IReadOnlyList<MusicTrack> tracks, IEnumerable<MbRelease> releases) =>
        releases
            .Select(release => Match(tracks, release))
            .Where(match => match.Tracks.Count > 0)
            .OrderByDescending(match => match.Score)
            .FirstOrDefault();

    private static List<MusicTagChange> Changes(MusicTags before, MusicTags after)
    {
        var changes = new List<MusicTagChange>();

        void Compare(string field, string? old, string? value)
        {
            if (value is not null && !string.Equals(old?.Trim(), value.Trim(), StringComparison.Ordinal))
            {
                changes.Add(new MusicTagChange(field, old, value));
            }
        }

        Compare("Title", before.Title, after.Title);
        Compare("Artist", before.Artist, after.Artist);
        Compare("Album artist", before.AlbumArtist, after.AlbumArtist);
        Compare("Album", before.Album, after.Album);
        Compare("Track", before.Track?.ToString(), after.Track?.ToString());
        Compare("Disc", before.Disc?.ToString(), after.Disc?.ToString());
        Compare("Year", before.Year, after.Year);

        return changes;
    }

    // "Pier (Remastered)", "Pier - 2014 Remaster" and "Pier" are one recording.
    private static string Plain(string title) =>
        MusicAnalyzer.Key(Regex.Replace(title, @"\s*[\(\[-][^\)\]]*\bremaster(ed)?\b[^\)\]]*[\)\]]?\s*$", string.Empty, RegexOptions.IgnoreCase));

    // "Pier Lights (Gulls vs. Shore)" is "pierlights"; "feat. X" goes too.
    private static string Main(string title) =>
        MusicAnalyzer.Key(Regex.Replace(Regex.Replace(title, @"\s*[\(\[][^\)\]]*[\)\]]", " "), @"\s+(feat\.?|ft\.?|featuring)\s.*$", string.Empty, RegexOptions.IgnoreCase));

    // Words that make a title another recording or cut of a song.
    [GeneratedRegex(@"\b(live|demo|session|acoustic|unplugged|remix|mix|edit|version|instrumental|karaoke|rehearsal|reprise|take|mono|stereo|extended|radio|alternate|alt)\b", RegexOptions.IgnoreCase)]
    private static partial Regex VersionWord();

    // "Pier (Live)" and "Pier" aren't one recording; "Pier (A vs. B)" and "Pier (B vs. A)" are.
    private static bool SameVersion(string one, string other)
    {
        // "Album Version" is the album's own cut, and a "Radio Edit" is an edit.
        static string Plainer(string title) =>
            Regex.Replace(
                Regex.Replace(
                    Regex.Replace(title, @"\bremaster(ed)?\b", string.Empty, RegexOptions.IgnoreCase),
                    @"\b(album|lp|original)\s+version\b", string.Empty, RegexOptions.IgnoreCase),
                @"\b(radio|single)\s+(edit|version)\b", "edit", RegexOptions.IgnoreCase);

        static HashSet<string> Words(string title) =>
            Regex.Matches(Plainer(title), @"[\(\[][^\)\]]*[\)\]]|\s-\s.*$")
                .SelectMany(part => VersionWord().Matches(part.Value).Select(word => word.Value.ToLowerInvariant()))
                .ToHashSet();

        return Words(one).SetEquals(Words(other));
    }

    /// <summary>The track number a file name starts with ("03 - Pier" is 3); null when there's none.</summary>
    public static int? NumberInName(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var digits = new string(name.TakeWhile(char.IsDigit).ToArray());

        return digits.Length is > 0 and <= 3 && int.TryParse(digits, out var number) ? number : null;
    }
}
