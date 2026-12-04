using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>One track of a split: where it goes and the tags it gets.</summary>
public sealed record MusicSplitTrack(string Path, string NewPath, MusicTags Now, MusicTags New, IReadOnlyList<string> Fields, MusicTrackMatchedBy By)
{
    public bool Moves => !string.Equals(Path, NewPath, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A release the folder's tracks belong to, and the folder they go to.</summary>
public sealed record MusicSplitRelease(MbRelease Release, string Folder, bool Stays, IReadOnlyList<MusicSplitTrack> Tracks)
{
    public string FoundAs => MusicAlbumPlanner.FoundAs(Release);
}

/// <summary>A track no release could be verified for: it goes to the Sort folder.</summary>
public sealed record MusicSplitLeftover(string Path, string NewPath, string Why);

/// <summary>What splitting a folder into its releases would do. Nothing is done until it's applied.</summary>
public sealed record MusicSplit(
    string Folder,
    IReadOnlyList<MusicSplitRelease> Releases,
    IReadOnlyList<MusicSplitLeftover> ToSort,
    IReadOnlyList<string> Seeding,
    IReadOnlyList<string> Notes)
{
    /// <summary>Anything to do: a track that moves, or tags to write.</summary>
    public bool AnythingToDo =>
        ToSort.Count > 0 || Releases.Any(release => release.Tracks.Any(track => track.Moves || track.Fields.Count > 0));
}

/// <summary>
/// Splits a folder holding tracks of more than one release: the tracks on
/// the release it matched stay, each other track goes to the release it was
/// verified on (by its sound, or by its title, artist and length), and a
/// track no release could be verified for goes to the Sort folder beside the
/// library, to be sorted by hand. Pure: nothing is read or written.
/// </summary>
public static class MusicSplitPlanner
{
    /// <summary>How far a track's length may be from the release's and still be the same track.</summary>
    public const int LengthSlackSeconds = 3;

    /// <summary>The fields a moved track always gets, or it would still say it's on the old album.</summary>
    private static readonly string[] Identity =
        [MetadataFields.Title, MetadataFields.AlbumArtist, MetadataFields.Year, MetadataFields.TrackNumbers, MetadataFields.Ids];

    /// <summary>"I:\Music" sorts into "I:\Music Sort": beside the library, so the media server doesn't show half-tagged tracks.</summary>
    public static string SortRoot(string libraryRoot) => Path.TrimEndingDirectorySeparator(libraryRoot) + " Sort";

    public static MusicSplit Plan(
        string folder,
        string libraryRoot,
        IReadOnlyList<MusicTrack> tracks,
        IReadOnlySet<string> unwritable,
        MbRelease main,
        IReadOnlyList<MbRelease> candidates,
        IReadOnlyDictionary<string, IReadOnlySet<string>> heard,
        IReadOnlyDictionary<string, int> lengths,
        MetadataKindRules rules,
        Func<string, bool> fileExists)
    {
        var notes = new List<string>();
        var mainMatch = MusicBrainzMatcher.Match(tracks, main, heard: heard);
        var byPath = tracks.ToDictionary(track => track.Path, StringComparer.OrdinalIgnoreCase);

        var seeding = mainMatch.Unmatched.Where(unwritable.Contains).ToList();
        var leftovers = mainMatch.Unmatched.Where(path => !unwritable.Contains(path)).Select(path => byPath[path]).ToList();

        // Each leftover's releases it's verified on, and the best reason it isn't when it's on none.
        var options = new Dictionary<string, List<MbRelease>>(StringComparer.OrdinalIgnoreCase);
        var whyNot = new Dictionary<string, List<(MbRelease Release, string Why)>>(StringComparer.OrdinalIgnoreCase);
        var others = candidates.Where(release => !string.Equals(release.Id, main.Id, StringComparison.OrdinalIgnoreCase)).DistinctBy(release => release.Id).ToList();

        foreach (var track in leftovers)
        {
            options[track.Path] = [];

            foreach (var release in others)
            {
                switch (Verify(track, release, main, heard, lengths))
                {
                    case null:
                        options[track.Path].Add(release);
                        break;
                    case { Length: > 0 } why:
                        if (!whyNot.TryGetValue(track.Path, out var reasons))
                        {
                            whyNot[track.Path] = reasons = [];
                        }

                        reasons.Add((release, why));
                        break;
                }
            }
        }

        // The release that takes the most of what's left, the likeliest first, until none takes any.
        var groups = new List<(MbRelease Release, List<MusicTrack> Tracks)>();
        var left = leftovers.Where(track => options[track.Path].Count > 0).ToList();

        while (left.Count > 0)
        {
            var pick =
                left.SelectMany(track => options[track.Path])
                    .DistinctBy(release => release.Id)
                    .Select(release => (Release: release, Takes: left.Where(track => options[track.Path].Any(option => option.Id == release.Id)).ToList()))
                    .OrderByDescending(entry => entry.Takes.Count)
                    .ThenBy(entry => Rank(entry.Release, main))
                    .First();

            groups.Add((pick.Release, pick.Takes));
            left = left.Except(pick.Takes).ToList();
        }

        var releases = new List<MusicSplitRelease>();
        var toSort = new List<MusicSplitLeftover>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // The tracks on the release it matched stay where they are. One lined
        // up by its number only isn't written: its title says otherwise.
        var stays = tracks.Where(track => !mainMatch.Unmatched.Contains(track.Path, StringComparer.OrdinalIgnoreCase)).ToList();
        releases.Add(new MusicSplitRelease(main, folder, true, Tracks(stays, main, mainMatch, unwritable, rules, track => track.Path, onlyIdentity: false)));

        if (mainMatch.Tracks.Any(track => track.By == MusicTrackMatchedBy.Number && track.OldTitle is not null))
        {
            notes.Add("Tracks lined up with the release by their number only keep their tags; check them on the card afterwards.");
        }

        foreach (var (release, groupTracks) in groups)
        {
            var target = Path.Combine(libraryRoot, MusicAnalyzer.SafeName(Blank(release.Artist) ?? "Unknown Artist"), MusicAnalyzer.AlbumFolderName(release.Title, release.Year));
            var match = MusicBrainzMatcher.Match(groupTracks, release, heard: heard);
            var multiDisc = release.Media.Count > 1;
            var moving = new List<MusicTrack>();
            var into = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var track in groupTracks)
            {
                var disc = match.Tracks.FirstOrDefault(proposal => proposal.Path == track.Path)?.NewTags.Disc;
                var to = Path.Combine(multiDisc && disc > 1 ? Path.Combine(target, $"CD{disc}") : target, Path.GetFileName(track.Path));

                if (fileExists(to) || !taken.Add(to))
                {
                    toSort.Add(new MusicSplitLeftover(track.Path, SortPath(libraryRoot, track.Path), $"It's on {MusicAlbumPlanner.FoundAs(release)}, but a file of its name is already in that album's folder."));

                    continue;
                }

                moving.Add(track);
                into[track.Path] = to;
            }

            if (moving.Count > 0)
            {
                releases.Add(new MusicSplitRelease(release, target, false, Tracks(moving, release, match, unwritable, rules, track => into[track.Path], onlyIdentity: true)));
            }
        }

        foreach (var track in leftovers.Where(track => options[track.Path].Count == 0))
        {
            toSort.Add(new MusicSplitLeftover(
                track.Path,
                SortPath(libraryRoot, track.Path),
                // Said of the likeliest release, not of a bootleg that happens to have its title.
                whyNot.GetValueOrDefault(track.Path)?.OrderBy(reason => Rank(reason.Release, main)).First().Why ??
                (heard.ContainsKey(track.Path)
                    ? "Heard by its sound, but not on another release that could be checked."
                    : "Not found on another release by its sound or by its title and length.")));
        }

        if (seeding.Count > 0)
        {
            notes.Add(seeding.Count == 1
                ? "One track that isn't on the release is seeding, so it stays where it is: moving it would break the torrent."
                : $"{seeding.Count} tracks that aren't on the release are seeding, so they stay where they are: moving them would break the torrent.");
        }

        if (heard.Count == 0)
        {
            notes.Add("No track was listened to (an AcoustID key in Settings lets it), so tracks were checked by title, artist and length only.");
        }

        return new MusicSplit(folder, releases, toSort, seeding, notes);
    }

    /// <summary>
    /// Null when the track is surely on the release: heard as one of its
    /// recordings, or the same title, by the same artist, and as long.
    /// Otherwise why not, when that's worth saying; empty when it's just not on it.
    /// </summary>
    private static string? Verify(MusicTrack track, MbRelease release, MbRelease main, IReadOnlyDictionary<string, IReadOnlySet<string>> heard, IReadOnlyDictionary<string, int> lengths)
    {
        var proposal = MusicBrainzMatcher.Match([track], release, heard: heard).Tracks.FirstOrDefault();

        if (proposal is null)
        {
            return string.Empty;
        }

        if (proposal.By == MusicTrackMatchedBy.Sound)
        {
            return null;
        }

        if (proposal.By != MusicTrackMatchedBy.Title)
        {
            return string.Empty;
        }

        var artist = track.Tags.AlbumArtist ?? track.Tags.Artist ?? main.Artist;

        if (!SameArtist(release.Artist, artist) && !SameArtist(release.Artist, track.Tags.Artist) && !SameArtist(release.Artist, main.Artist))
        {
            return string.Empty;
        }

        var theirs =
            release.Media
                .Where(medium => !(release.Media.Count > 1) || medium.Position == (proposal.NewTags.Disc ?? 1))
                .SelectMany(medium => medium.Tracks)
                .FirstOrDefault(candidate => candidate.Position == proposal.NewTags.Track)?.LengthMs;

        if (!lengths.TryGetValue(track.Path, out var seconds) || theirs is null)
        {
            return $"Its title is on {MusicAlbumPlanner.FoundAs(release)}, but its length couldn't be compared, so it isn't sure.";
        }

        return Math.Abs(seconds - theirs.Value / 1000.0) <= LengthSlackSeconds
            ? null
            : $"Its title is on {MusicAlbumPlanner.FoundAs(release)}, but it's {Minutes(seconds)} long and that one is {Minutes(theirs.Value / 1000)}.";
    }

    private static bool SameArtist(string? one, string? other) =>
        !string.IsNullOrWhiteSpace(one) && !string.IsNullOrWhiteSpace(other) &&
        (MusicAnalyzer.NameMatches(one, other) || MusicAnalyzer.NameMatches(other, one));

    /// <summary>The likeliest home first: the same artist, an album before an EP before a single, not a compilation or live, official.</summary>
    private static (int, int, int, int, string) Rank(MbRelease release, MbRelease main) =>
        (SameArtist(release.Artist, main.Artist) ? 0 : 1,
         release.PrimaryType switch { "Album" => 0, "EP" => 1, "Single" => 2, _ => 3 },
         release.SecondaryTypes.Count,
         release.Status is null or "Official" ? 0 : 1,
         release.Year ?? "9999");

    private static List<MusicSplitTrack> Tracks(
        IReadOnlyList<MusicTrack> tracks,
        MbRelease release,
        MusicMatch match,
        IReadOnlySet<string> unwritable,
        MetadataKindRules rules,
        Func<MusicTrack, string> newPath,
        bool onlyIdentity)
    {
        // A moved track always gets the release's album, artist, year and
        // numbers, whatever the tab's rules: with the old ones it would
        // still show on the old album.
        var forMoved = new MetadataKindRules
        {
            Overwrite = true,
            Off = rules.Off.Where(field => !Identity.Contains(field)).ToList()
        };

        var proposals = match.Tracks.Where(proposal => tracks.Any(track => track.Path == proposal.Path)).ToList();
        var plan = MusicAlbumPlanner.Plan(
            MusicAlbumPlanner.Item(Path.GetDirectoryName(tracks[0].Path) ?? string.Empty, tracks),
            tracks,
            unwritable,
            new MusicMatch(release, 1, proposals, []),
            [],
            onlyIdentity ? forMoved : rules,
            byId: false);

        var asked = plan.Questions.Select(question => question.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var planned = (plan.Album?.Tracks ?? []).ToDictionary(entry => entry.Path, StringComparer.OrdinalIgnoreCase);

        return tracks
            .Select(track =>
            {
                var proposal = proposals.FirstOrDefault(entry => entry.Path == track.Path);
                var entry = planned.GetValueOrDefault(track.Path);
                var write = entry is not null && !asked.Contains(track.Path) && !unwritable.Contains(track.Path);

                return new MusicSplitTrack(
                    track.Path,
                    unwritable.Contains(track.Path) ? track.Path : newPath(track),
                    track.Tags,
                    write ? entry!.New : track.Tags,
                    write ? entry!.Fields.ToList() : [],
                    proposal?.By ?? MusicTrackMatchedBy.Number);
            })
            .OrderBy(track => track.New.Disc ?? 1)
            .ThenBy(track => track.New.Track ?? int.MaxValue)
            .ToList();
    }

    private static string SortPath(string libraryRoot, string path)
    {
        var folder = Path.GetDirectoryName(path) ?? libraryRoot;
        var relative = PathContainment.IsPathUnderRoot(folder, libraryRoot) ? Path.GetRelativePath(libraryRoot, folder) : Path.GetFileName(folder);

        return Path.Combine(SortRoot(libraryRoot), relative == "." ? string.Empty : relative, Path.GetFileName(path));
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static string Minutes(int seconds) => $"{seconds / 60}:{seconds % 60:00}";
}
