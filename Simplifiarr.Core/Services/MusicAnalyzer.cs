using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Works out what is wrong in a music library from its tracks and other
/// files. Pure: nothing is read or changed here.
/// </summary>
public static partial class MusicAnalyzer
{
    /// <summary>Rip and download leftovers nobody plays.</summary>
    private static readonly HashSet<string> JunkExtensions =
        new([".log", ".m3u", ".m3u8", ".nfo", ".sfv", ".md5", ".ffp", ".url", ".accurip", ".db", ".ini", ".ds_store", ".torrent", ".part", ".tmp"], StringComparer.OrdinalIgnoreCase);

    private const string VariousArtists = "various artists";

    // Folders that hold albums by many artists: an album there is where it belongs.
    private static readonly HashSet<string> CollectionFolders =
        new(["compilations", "compilation", "variousartists", "va", "soundtracks", "soundtrack", "ost", "singles", "mixes", "mixtapes"], StringComparer.Ordinal);

    // Folders that only wrap a library ("D:\music\Music"): Artist folders are inside them.
    private static readonly HashSet<string> WrapperFolders =
        new(["music", "musiclibrary", "library", "media", "audio", "albums", "artists", "flac", "mp3", "lossless"], StringComparer.Ordinal);

    /// <summary>
    /// The folder the Artist folders are really in. A library set to
    /// "D:\music" whose music is all in "D:\music\Music" is organised from there,
    /// so tidying never moves albums out of that folder.
    /// </summary>
    public static string EffectiveRoot(string root, IEnumerable<string> trackFolders)
    {
        var folders = trackFolders.ToList();
        var current = Path.TrimEndingDirectorySeparator(root);

        while (true)
        {
            if (folders.Count == 0 ||
                folders.Any(folder => string.Equals(Path.TrimEndingDirectorySeparator(folder), current, StringComparison.OrdinalIgnoreCase)))
            {
                return current;
            }

            var children =
                folders
                    .Where(folder => PathContainment.IsPathUnderRoot(folder, current))
                    .Select(folder => Path.GetRelativePath(current, folder).Split(Path.DirectorySeparatorChar)[0])
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

            if (children.Count != 1 || !WrapperFolders.Contains(Key(children[0])))
            {
                return current;
            }

            current = Path.Combine(current, children[0]);
        }
    }

    /// <summary>
    /// Whether a folder name means that album or artist, allowing for
    /// "Album (Deluxe Edition)" in the tags, names Windows cut short, and
    /// extra words like "[FLAC]" or "2019 -" in the folder.
    /// </summary>
    public static bool NameMatches(string folderName, string tagName)
    {
        var folder = Key(folderName);
        var tag = Key(tagName);

        if (tag.Length == 0 || folder.Length == 0)
        {
            return true;
        }

        if (folder.Contains(tag, StringComparison.Ordinal) ||
            (folder.Length >= 6 && tag.Contains(folder, StringComparison.Ordinal)))
        {
            return true;
        }

        // "Harbour Lights (Remastered) (Deluxe Edition)" is "Harbour Lights".
        var baseTitle = Key(EditionSuffix().Replace(tagName, string.Empty));

        if (baseTitle.Length >= 3 && folder.Contains(baseTitle, StringComparison.Ordinal))
        {
            return true;
        }

        // Most of the words in common: "Summer Mix 2021" and "Summer Mashup Mix 2021".
        var tagWords = Words(tagName);
        var folderWords = Words(folderName);

        return tagWords.Count > 0 && tagWords.Count(folderWords.Contains) >= Math.Ceiling(tagWords.Count * 0.7);
    }

    /// <summary>
    /// Whether a folder is the artist's own. A download's folder
    /// ("Low Tide - Harbour Lights (2019) [FLAC]") names the artist too, but
    /// it's a release, so its albums still go into an Artist folder.
    /// </summary>
    public static bool IsArtistFolder(string folderName, string artistName, MusicLayout layout)
    {
        var folder = Key(folderName);

        if (folder == Key(artistName) || folder == Key(layout.ArtistFolder(artistName)))
        {
            return true;
        }

        return !LooksLikeRelease(folderName) && NameMatches(folderName, artistName);
    }

    /// <summary>A download's folder name: a year, brackets, " - ", a format or dots for spaces.</summary>
    public static bool LooksLikeRelease(string folderName) => ReleaseFolder().IsMatch(folderName);

    /// <summary>"Album (Remastered) [Deluxe]" without the brackets at the end; the name itself when that's all it is.</summary>
    public static string WithoutEdition(string album)
    {
        var plain = album.Trim();

        while (TrailingBrackets().Match(plain) is { Success: true } match && match.Index > 0)
        {
            plain = plain[..match.Index].Trim();
        }

        return plain.Length == 0 ? album.Trim() : plain;
    }

    private static HashSet<string> Words(string text) =>
        WordSplit().Split(text.ToLowerInvariant()).Select(Key).Where(word => word.Length > 0).ToHashSet(StringComparer.Ordinal);

    public static List<MusicIssue> Analyze(
        IReadOnlyCollection<string> libraryRoots,
        IReadOnlyList<MusicTrack> tracks,
        IReadOnlyList<string> otherFiles,
        IReadOnlyList<string> emptyFolders,
        MusicLayout? layout = null)
    {
        layout ??= MusicLayout.Default;
        var issues = new List<MusicIssue>();

        // An album folder is the one holding the tracks, except that disc
        // folders ("CD1", "Disc 2") belong to the folder above them.
        var albums =
            tracks
                .GroupBy(track => AlbumFolder(track.Folder), StringComparer.OrdinalIgnoreCase)
                .ToList();

        foreach (var album in albums)
        {
            var root = album.First().LibraryRoot;
            var list = album.ToList();

            AddFolderIssues(issues, root, album.Key, list, layout);
            AddTagIssues(issues, album.Key, list);
            AddSameTracksTwice(issues, album.Key, list);
        }

        AddDuplicateAlbums(issues, albums, layout);
        AddJunk(issues, tracks, otherFiles, emptyFolders);
        AddBroken(issues, tracks);

        return issues;
    }

    // --------------------------------------------------------------- Folders

    private static void AddFolderIssues(List<MusicIssue> issues, string root, string folder, List<MusicTrack> tracks, MusicLayout layout)
    {
        var depth = Depth(root, folder);
        var named = tracks.Where(track => track.Tags.Album is not null).ToList();

        // By the album's name: tracks by different artists, or some without
        // an album artist, are still one album.
        var byAlbum = named.GroupBy(MusicAlbumGroups.AlbumKey).ToList();

        // Tracks straight in the library folder.
        if (depth == 0)
        {
            issues.Add(
                new MusicIssue
                {
                    Kind = MusicIssueKind.Folder,
                    Key = "loose|" + folder,
                    Title = $"{tracks.Count} track(s) not in any album folder",
                    Detail = "They're straight in the music library folder. Tidying moves each into an Artist\\Album folder from its tags.",
                    Folder = folder,
                    Paths = tracks.Select(track => track.Path).ToList(),
                    Bytes = tracks.Sum(track => track.SizeBytes),
                    Moves = MovesByTags(root, tracks, layout)
                });

            return;
        }

        // Many albums in one folder.
        var bigAlbums = byAlbum.Count(group => group.Count() >= 2);

        if (byAlbum.Count >= 3 || bigAlbums >= 2)
        {
            issues.Add(
                new MusicIssue
                {
                    Kind = MusicIssueKind.Folder,
                    Key = "mixed|" + folder,
                    Title = $"{byAlbum.Count} albums in one folder",
                    Detail = $"\"{Path.GetFileName(folder)}\" holds tracks from {string.Join(", ", byAlbum.Take(4).Select(group => group.First().Tags.Album))}{(byAlbum.Count > 4 ? " and more" : null)}. Tidying gives each album its own folder.",
                    Folder = folder,
                    Paths = tracks.Select(track => track.Path).ToList(),
                    Bytes = tracks.Sum(track => track.SizeBytes),
                    Moves = MovesByTags(root, tracks, layout)
                });

            return;
        }

        // One album: is its folder named the way the layout says?
        if (byAlbum.Count != 1 || named.Count < tracks.Count * 0.8)
        {
            return;
        }

        var sample = byAlbum[0].First();
        var albumName = sample.Tags.Album!;
        var artistName = MusicAlbumGroups.ArtistOf(named);
        var year = MusicAlbumGroups.YearOf(named);
        var folderName = Path.GetFileName(folder);
        var parent = Path.GetDirectoryName(folder) ?? root;
        var parentName = Path.GetFileName(parent);

        // An album beside its other discs ("Harbour Lights Disc 2") is named for the album, with that disc's folder in it.
        var discOfFolder = DiscInName(folder)?.Disc;
        var expected = layout.AlbumFolder(WithoutDisc(albumName), year, artistName);
        var folderSaysAlbum = discOfFolder is null && string.Equals(folderName, expected, StringComparison.OrdinalIgnoreCase);
        var folderNamesAlbum = NameMatches(folderName, albumName);

        var artistFits =
            artistName is null ||
            Key(artistName) == VariousArtists.Replace(" ", string.Empty) && depth >= 2 ||
            CollectionFolders.Contains(Key(parentName)) ||
            depth >= 2 && IsArtistFolder(parentName, artistName, layout);

        if (folderSaysAlbum && artistFits)
        {
            AddDiscIssue(issues, folder, tracks, albumName, layout);

            return;
        }

        // The album's tracks are straight in the artist's own folder.
        var inArtistFolder = artistName is not null && !folderNamesAlbum && IsArtistFolder(folderName, artistName, layout);

        // Renamed where it is when its artist folder is right (or a Compilations folder); else into its artist's folder.
        var target =
            inArtistFolder ? Path.Combine(folder, expected)
            : artistFits ? Path.Combine(parent, expected)
            : Path.Combine(root, layout.ArtistFolder(artistName ?? "Unknown Artist"), expected);

        if (discOfFolder is { } disc)
        {
            target = Path.Combine(target, layout.DiscFolder(disc));
        }

        if (string.Equals(Path.GetFullPath(target), Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var why =
            inArtistFolder ? $"The tracks of \"{albumName}\" are straight in the artist folder, not in an album folder of their own."
            : !folderNamesAlbum && !artistFits ? $"The folder doesn't name the album \"{albumName}\" or sit under its artist \"{artistName}\"."
            : !folderNamesAlbum ? $"The folder name doesn't say it's \"{albumName}\"."
            : !artistFits ? $"It isn't in a folder for its artist, \"{artistName}\"."
            : discOfFolder is not null ? $"It's one disc of \"{albumName}\" in a folder of its own; {layout.Source} puts each disc in a folder inside the album's."
            : $"It isn't named the way {layout.Source} names albums.";

        issues.Add(
            new MusicIssue
            {
                Kind = MusicIssueKind.Folder,
                // Only a folder that is the album moves whole; an artist folder keeps everything else in it.
                Key = (inArtistFolder ? "inartist|" : "named|") + folder,
                Title = inArtistFolder ? $"\"{albumName}\" is loose in the {folderName} folder" : $"\"{RelativeTo(root, folder)}\" is misnamed",
                Detail = $"{why} Tidying moves {(inArtistFolder ? "its tracks" : "it")} to \"{RelativeTo(root, target)}\".",
                Folder = folder,
                Paths = tracks.Select(track => track.Path).ToList(),
                Bytes = tracks.Sum(track => track.SizeBytes),
                Moves = tracks.Select(track => new MusicMove(track.Path, Path.Combine(target, Path.GetRelativePath(folder, track.Path)))).ToList()
            });
    }

    /// <summary>
    /// A rightly named album whose discs aren't laid out as the layout says:
    /// two or more discs go in "CD 01", "CD 02" folders inside it, and an
    /// album of one disc has its tracks in its own folder.
    /// </summary>
    private static void AddDiscIssue(List<MusicIssue> issues, string folder, List<MusicTrack> tracks, string albumName, MusicLayout layout)
    {
        int DiscOf(MusicTrack track) =>
            (string.Equals(track.Folder, folder, StringComparison.OrdinalIgnoreCase) ? null : DiscNumber(track.Folder)) ?? track.Tags.Disc ?? 1;

        var discs = tracks.Select(DiscOf).Distinct().Count();

        var moves =
            tracks
                .Select(track => new MusicMove(
                    track.Path,
                    discs > 1 ? Path.Combine(folder, layout.DiscFolder(DiscOf(track)), Path.GetFileName(track.Path)) : Path.Combine(folder, Path.GetFileName(track.Path))))
                .Where(move => !string.Equals(move.From, move.To, StringComparison.OrdinalIgnoreCase))
                .ToList();

        // Two tracks would end up with one name: left for a person to sort out.
        var landing = tracks.Select(track => moves.FirstOrDefault(move => move.From == track.Path)?.To ?? track.Path);

        if (moves.Count == 0 || landing.GroupBy(path => path, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
        {
            return;
        }

        issues.Add(
            new MusicIssue
            {
                Kind = MusicIssueKind.Folder,
                Key = "discs|" + folder,
                Title = discs > 1 ? $"The discs of \"{albumName}\" aren't in disc folders" : $"\"{albumName}\" has one disc but it's in a disc folder",
                Detail = discs > 1
                    ? $"{layout.Source} puts each disc in a folder of its own inside the album's (\"{layout.DiscFolder(1)}\", \"{layout.DiscFolder(2)}\"). Tidying moves {moves.Count} track(s) into them."
                    : $"Tidying moves its {moves.Count} track(s) up into \"{Path.GetFileName(folder)}\".",
                Folder = folder,
                Paths = tracks.Select(track => track.Path).ToList(),
                Bytes = tracks.Sum(track => track.SizeBytes),
                Moves = moves
            });
    }

    /// <summary>
    /// Where tracks go by their tags: Artist\Album (Year)\file. Each album
    /// goes to one folder, whatever its tracks' own artists and years are.
    /// </summary>
    public static List<MusicMove> MovesByTags(string root, IEnumerable<MusicTrack> tracks, MusicLayout layout) =>
        MusicAlbumGroups.Split(tracks)
            .SelectMany(album =>
            {
                var folder = AlbumHome(root, album, layout);
                var discs = album.Select(track => track.OnDisc).Distinct().Count() > 1;

                return album.Select(track => new MusicMove(
                    track.Path,
                    Path.Combine(discs ? Path.Combine(folder, layout.DiscFolder(track.OnDisc)) : folder, Path.GetFileName(track.Path))));
            })
            .Where(move => !string.Equals(move.From, move.To, StringComparison.OrdinalIgnoreCase))
            .ToList();

    private static string AlbumHome(string root, IReadOnlyCollection<MusicTrack> album, MusicLayout layout)
    {
        var artist = MusicAlbumGroups.ArtistOf(album);

        return Path.Combine(
            root,
            layout.ArtistFolder(artist ?? "Unknown Artist"),
            layout.AlbumFolder(album.First().Tags.Album!, MusicAlbumGroups.YearOf(album), artist));
    }

    // ------------------------------------------------------------------ Tags

    private static void AddTagIssues(List<MusicIssue> issues, string folder, List<MusicTrack> tracks)
    {
        var readable = tracks.Where(track => track.Tags.Problem is null).ToList();

        if (readable.Count == 0)
        {
            return;
        }

        var problems = new List<string>();

        void Missing(string what, Func<MusicTags, object?> value)
        {
            var count = readable.Count(track => value(track.Tags) is null);

            if (count > 0)
            {
                problems.Add(count == readable.Count ? $"no {what}" : $"{count} without {what}");
            }
        }

        Missing("title", tags => tags.Title);
        Missing("artist", tags => tags.Artist);
        Missing("album", tags => tags.Album);
        Missing("track number", tags => tags.Track);

        var albumArtists = readable.Select(track => track.Tags.AlbumArtist).Where(value => value is not null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var artists = readable.Select(track => track.Tags.Artist).Where(value => value is not null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var albumNames = readable.Select(track => track.Tags.Album).Where(value => value is not null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (albumNames.Count == 1)
        {
            if (albumArtists.Count > 1)
            {
                problems.Add($"{albumArtists.Count} different album artists");
            }
            else if (albumArtists.Count == 0 && artists.Count > 1)
            {
                problems.Add("several artists but no album artist, so players may split it into several albums");
            }

            var numbered = readable.Where(track => track.Tags.Track is not null).ToList();

            var twice =
                numbered
                    .GroupBy(track => (track.Tags.Disc ?? 1, track.Tags.Track!.Value))
                    .Where(group => group.Count() > 1)
                    .Select(group => group.Key.Item2)
                    .ToList();

            if (twice.Count > 0)
            {
                problems.Add($"track number {string.Join(", ", twice.Take(5))} used twice");
            }

            foreach (var disc in numbered.GroupBy(track => track.Tags.Disc ?? 1))
            {
                var have = disc.Select(track => track.Tags.Track!.Value).ToHashSet();
                var gaps = Enumerable.Range(1, have.Max()).Where(number => !have.Contains(number)).ToList();

                if (gaps.Count > 0 && gaps.Count <= 10)
                {
                    problems.Add($"track {string.Join(", ", gaps)} missing{(disc.Key > 1 ? $" on disc {disc.Key}" : null)}");
                }
            }
        }

        if (problems.Count == 0)
        {
            return;
        }

        issues.Add(
            new MusicIssue
            {
                Kind = MusicIssueKind.Tags,
                Key = "tags|" + folder,
                Title = AlbumLabel(folder, readable),
                Detail = Capitalize(string.Join("; ", problems)) + ".",
                Folder = folder,
                Paths = readable.Select(track => track.Path).ToList(),
                Bytes = readable.Sum(track => track.SizeBytes)
            });
    }

    // ------------------------------------------------------------ Duplicates

    // The same tracks in two formats in one folder (Song.flac and Song.mp3).
    private static void AddSameTracksTwice(List<MusicIssue> issues, string folder, List<MusicTrack> tracks)
    {
        var pairs =
            tracks
                .GroupBy(track => Key(Path.GetFileNameWithoutExtension(track.Path)))
                .Where(group => group.Select(track => track.Extension).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                .ToList();

        if (pairs.Count == 0)
        {
            return;
        }

        // Which one to keep is the user's call (the MP3s may be there because
        // the FLACs were converted). A track that isn't in the chosen format
        // has nothing to keep in its place, so it is left alone.
        var formats =
            pairs
                .SelectMany(group => group)
                .GroupBy(track => track.Extension, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(format => MusicFormats.IsLossless(format.Key))
                .ThenByDescending(format => format.Sum(track => track.SizeBytes))
                .Select(format =>
                {
                    var extra =
                        pairs
                            .Select(group => (Group: group, Kept: group.Where(track => track.Extension.Equals(format.Key, StringComparison.OrdinalIgnoreCase)).MaxBy(track => track.SizeBytes)))
                            .Where(pair => pair.Kept is not null)
                            .SelectMany(pair => pair.Group.Where(track => track != pair.Kept).Select(track => (Track: track, Kept: pair.Kept!)))
                            .ToList();

                    return new MusicFormatChoice(
                        format.Key.TrimStart('.').ToUpperInvariant(),
                        format.Count(),
                        format.Sum(track => track.SizeBytes),
                        extra.Select(item => new MusicExtra(item.Track.Path, item.Kept.Path)).ToList(),
                        extra.Sum(item => item.Track.SizeBytes));
                })
                .ToList();

        issues.Add(
            new MusicIssue
            {
                Kind = MusicIssueKind.Duplicate,
                Key = "twice|" + folder,
                Title = $"{pairs.Count} track(s) in two formats in one folder",
                Detail = $"They are there as {string.Join(" and ", formats.Select(format => format.Format))}. Pick the one to keep; the other copies go to Quarantine.",
                Folder = folder,
                Paths = pairs.SelectMany(group => group).Select(track => track.Path).ToList(),
                Formats = formats
            });
    }

    // One album in two folders.
    private static void AddDuplicateAlbums(List<MusicIssue> issues, List<IGrouping<string, MusicTrack>> albums, MusicLayout layout)
    {
        var byName =
            albums
                .Select(album => (Folder: album.Key, Tracks: album.ToList()))
                .Select(album => (album.Folder, album.Tracks, Name: MainAlbumKey(album.Tracks)))
                .Where(album => album.Name is not null)
                // Only within one library: merging copies on two drives would
                // copy files across, breaking their hardlinks to the downloads.
                .GroupBy(album => (Album: album.Name![..album.Name!.IndexOf('|')], Root: album.Tracks[0].LibraryRoot.ToLowerInvariant()))
                .SelectMany(group => Together(group.ToList()))
                .Where(group => group.Count > 1);

        foreach (var group in byName)
        {
            // Lossless first, then the most tracks, then the biggest.
            var ordered =
                group
                    .OrderByDescending(album => album.Tracks.Count(track => track.IsLossless) * 2 >= album.Tracks.Count)
                    .ThenByDescending(album => album.Tracks.Count)
                    .ThenByDescending(album => album.Tracks.Sum(track => track.SizeBytes))
                    .ToList();

            // Copies share more than half their tracks. Folders that don't are
            // parts of one album (a bonus disc, or tracks split in two).
            var main = ordered[0];
            var mainTitles = main.Tracks.Select(TrackKey).ToHashSet(StringComparer.Ordinal);

            var duplicates = ordered.Skip(1).Where(album => Overlap(album.Tracks, mainTitles, main.Tracks.Count) > 0.5).ToList();
            var parts = ordered.Skip(1).Except(duplicates).ToList();

            var sample = main.Tracks.First(track => track.Tags.Album is not null);
            var albumLabel = $"{(AlbumArtistOf(sample) is { } artist ? artist + " - " : null)}{sample.Tags.Album}";

            if (parts.Count > 0)
            {
                AddSplitAlbum(issues, main.Name!, albumLabel, main, parts, mainTitles, layout);
            }

            if (duplicates.Count == 0)
            {
                continue;
            }

            var copies =
                new[] { main }.Concat(duplicates)
                    .Select((album, index) => new MusicCopy(
                        album.Folder,
                        string.Join("/", album.Tracks.Select(track => track.Extension.TrimStart('.').ToUpperInvariant()).Distinct()),
                        album.Tracks.Count,
                        album.Tracks.Sum(track => track.SizeBytes),
                        index == 0,
                        album.Tracks.Select(track => track.Path).ToList()))
                    .ToList();

            issues.Add(
                new MusicIssue
                {
                    Kind = MusicIssueKind.Duplicate,
                    Key = $"album|{main.Name}|{main.Tracks[0].LibraryRoot}",
                    Title = $"{albumLabel} is here {copies.Count} times",
                    Detail = "These copies have mostly the same tracks. Keep the best (lossless, then the most tracks) and send the others to Quarantine.",
                    Folder = main.Folder,
                    Paths = copies.Skip(1).SelectMany(copy => copy.Paths).ToList(),
                    Bytes = copies.Skip(1).Sum(copy => copy.Bytes),
                    Copies = copies
                });
        }
    }

    /// <summary>
    /// For tracks about to go into a library: the ones whose place has to
    /// change for their album to be in one folder. Loose tracks came without
    /// folders, so their album is found by name alone; the others keep the
    /// folders they came in unless an album is spread over several artists'.
    /// </summary>
    public static List<MusicMove> AlbumsTogether(string root, IReadOnlyList<MusicTrack> tracks, IReadOnlySet<MusicTrack> loose)
    {
        var moves = new List<MusicMove>();

        void Gather(IReadOnlyList<MusicTrack> album, string folderName)
        {
            var home = Path.Combine(root, SafeName(MusicAlbumGroups.ArtistOf(album) ?? "Unknown Artist"), folderName);

            foreach (var track in album)
            {
                var to = Path.Combine(home, Path.GetRelativePath(AlbumFolder(track.Folder), track.Path));

                // Two tracks of one file name: the second stays where it was going.
                if (!string.Equals(to, track.Path, StringComparison.OrdinalIgnoreCase) && !moves.Any(move => string.Equals(move.To, to, StringComparison.OrdinalIgnoreCase)))
                {
                    moves.Add(new MusicMove(track.Path, to));
                }
            }
        }

        foreach (var album in MusicAlbumGroups.Split(loose).Where(album => MusicAlbumGroups.ArtistOf(album) is not null))
        {
            Gather(album, SafeName(album[0].Tags.Album!));
        }

        var spread =
            tracks
                .Where(track => !loose.Contains(track))
                .GroupBy(track => AlbumFolder(track.Folder), StringComparer.OrdinalIgnoreCase)
                .Select(folder => (Folder: folder.Key, Tracks: folder.ToList(), Name: MainAlbumKey(folder.ToList())))
                .Where(folder => folder.Name is not null)
                .GroupBy(folder => folder.Name![..folder.Name!.IndexOf('|')])
                .SelectMany(group => Together(group.ToList()))
                .Where(album => album.Select(folder => folder.Name).Distinct().Count() > 1);

        foreach (var album in spread)
        {
            Gather(album.SelectMany(folder => folder.Tracks).ToList(), Path.GetFileName(album.MaxBy(folder => folder.Tracks.Count).Folder));
        }

        return moves;
    }

    // Folders of one album name that are one album: under one artist, or
    // under several when their tracks fit together as one.
    private static List<List<(string Folder, List<MusicTrack> Tracks, string? Name)>> Together(List<(string Folder, List<MusicTrack> Tracks, string? Name)> folders)
    {
        var albums = folders.GroupBy(folder => folder.Name).Select(group => group.ToList()).ToList();

        for (var index = 0; index < albums.Count; index++)
        {
            for (var other = albums.Count - 1; other > index; other--)
            {
                if (MusicAlbumGroups.SameAlbum(albums[index].SelectMany(folder => folder.Tracks).ToList(), albums[other].SelectMany(folder => folder.Tracks).ToList()))
                {
                    albums[index].AddRange(albums[other]);
                    albums.RemoveAt(other);
                }
            }
        }

        return albums;
    }

    // One album whose tracks are spread over several folders: they move
    // into the main one, each other disc in a "CD n" folder of its own.
    // A track that's in both stays in the main folder; the extra copy
    // goes to Quarantine.
    private static void AddSplitAlbum(
        List<MusicIssue> issues,
        string albumKey,
        string albumLabel,
        (string Folder, List<MusicTrack> Tracks, string? Name) main,
        List<(string Folder, List<MusicTrack> Tracks, string? Name)> parts,
        HashSet<string> mainTitles,
        MusicLayout layout)
    {
        var mainDiscs = main.Tracks.Select(track => track.Tags.Disc ?? 1).ToHashSet();
        var moves = new List<MusicMove>();
        var extra = new List<string>();
        var home = main.Folder;

        // Spread over several artists' folders: it goes under the one artist
        // the whole album is by, so its main folder may move too.
        if (parts.Any(part => part.Name != main.Name))
        {
            var all = parts.SelectMany(part => part.Tracks).Concat(main.Tracks).ToList();
            var artist = MusicAlbumGroups.ArtistOf(all);

            if (artist is not null && !IsArtistFolder(Path.GetFileName(Path.GetDirectoryName(main.Folder) ?? string.Empty), artist, layout))
            {
                home = AlbumHome(main.Tracks[0].LibraryRoot, all.Where(track => track.Tags.Album is not null).ToList(), layout);
                moves.AddRange(main.Tracks.Select(track => new MusicMove(track.Path, Path.Combine(home, Path.GetRelativePath(main.Folder, track.Path)))));
            }
        }

        foreach (var part in parts)
        {
            foreach (var track in part.Tracks)
            {
                if (mainTitles.Contains(TrackKey(track)))
                {
                    extra.Add(track.Path);
                    continue;
                }

                var disc = track.Tags.Disc ?? 1;
                var into = mainDiscs.Contains(disc) ? home : Path.Combine(home, $"CD{disc}");

                moves.Add(new MusicMove(track.Path, Path.Combine(into, Path.GetFileName(track.Path))));
            }
        }

        string Describe((string Folder, List<MusicTrack> Tracks, string? Name) album)
        {
            var discs = album.Tracks.Select(track => track.Tags.Disc).Where(disc => disc is not null).Distinct().OrderBy(disc => disc).ToList();

            return $"\"{Path.GetFileName(album.Folder)}\" has {album.Tracks.Count} track(s){(discs.Count > 0 ? $" from disc {string.Join(", ", discs)}" : null)}";
        }

        issues.Add(
            new MusicIssue
            {
                Kind = MusicIssueKind.Folder,
                Key = $"split|{albumKey}|{main.Tracks[0].LibraryRoot}",
                Title = $"{albumLabel} is split across {parts.Count + 1} folders",
                Detail =
                    $"{string.Join("; ", new[] { main }.Concat(parts).Select(Describe))}. They're different tracks of one album, so tidying moves them into \"{RelativeTo(main.Tracks[0].LibraryRoot, home)}\"" +
                    (extra.Count > 0 ? $"; {extra.Count} track(s) in both go to Quarantine" : null) + ". Pictures go along; a second cover goes to Quarantine.",
                Folder = main.Folder,
                Paths = extra,
                Bytes = parts.Sum(part => part.Tracks.Sum(track => track.SizeBytes)),
                Moves = moves
            });
    }

    // How much of the smaller folder is also in the main one.
    private static double Overlap(List<MusicTrack> tracks, HashSet<string> mainTitles, int mainCount)
    {
        var shared = tracks.Count(track => mainTitles.Contains(TrackKey(track)));

        return shared / (double)Math.Max(1, Math.Min(tracks.Count, mainCount));
    }

    /// <summary>A track by its title ("[untitled]" and "(Untitled)" are the same), or its file name without the number.</summary>
    public static string TrackKey(MusicTrack track) =>
        Key(track.Tags.Title ?? TitleFromFileName(track.Path));

    /// <summary>
    /// A track's title from its file name, for one without tags:
    /// "01 - Pier", "01. Pier" and "01 - Low Tide - Pier" are all "Pier".
    /// </summary>
    public static string TitleFromFileName(string path)
    {
        var name = LeadingNumber().Replace(Path.GetFileNameWithoutExtension(path), string.Empty).Trim();
        var parts = name.Split(" - ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        return parts.Length >= 2 ? parts[^1] : name;
    }

    // --------------------------------------------------------- Junk, broken

    private static void AddJunk(List<MusicIssue> issues, IReadOnlyList<MusicTrack> tracks, IReadOnlyList<string> otherFiles, IReadOnlyList<string> emptyFolders)
    {
        var audioPerFolder =
            tracks.GroupBy(track => track.Folder, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

        foreach (var folder in otherFiles.GroupBy(file => Path.GetDirectoryName(file) ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            var audio = audioPerFolder.GetValueOrDefault(folder.Key);

            var junk =
                folder
                    .Where(file =>
                    {
                        var name = Path.GetFileName(file);
                        var extension = Path.GetExtension(file);

                        // A cue sheet is needed to play a whole-album rip.
                        if (extension.Equals(".cue", StringComparison.OrdinalIgnoreCase))
                        {
                            return audio > 2;
                        }

                        return JunkExtensions.Contains(extension) ||
                               name.StartsWith("._", StringComparison.Ordinal) ||
                               name.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase);
                    })
                    .ToList();

            if (junk.Count == 0)
            {
                continue;
            }

            issues.Add(
                new MusicIssue
                {
                    Kind = MusicIssueKind.Junk,
                    Key = "junk|" + folder.Key,
                    Title = Path.GetFileName(folder.Key),
                    Detail = $"{junk.Count} leftover file(s): {string.Join(", ", junk.Select(Path.GetExtension).Distinct(StringComparer.OrdinalIgnoreCase).Take(6))}",
                    Folder = folder.Key,
                    Paths = junk,
                    Bytes = junk.Sum(SizeOf)
                });
        }

        if (emptyFolders.Count > 0)
        {
            issues.Add(
                new MusicIssue
                {
                    Kind = MusicIssueKind.Junk,
                    Key = "empty",
                    Title = $"{emptyFolders.Count} empty folder(s)",
                    Detail = string.Join(", ", emptyFolders.Take(5).Select(Path.GetFileName)) + (emptyFolders.Count > 5 ? " and more" : null),
                    Folder = Path.GetDirectoryName(emptyFolders[0]) ?? string.Empty,
                    Paths = emptyFolders
                });
        }
    }

    private static void AddBroken(List<MusicIssue> issues, IReadOnlyList<MusicTrack> tracks)
    {
        foreach (var track in tracks.Where(track => track.Tags.Problem is not null))
        {
            issues.Add(
                new MusicIssue
                {
                    Kind = MusicIssueKind.Broken,
                    Key = "broken|" + track.Path,
                    Title = Path.GetFileName(track.Path),
                    Detail = track.Tags.Problem! + ".",
                    Folder = track.Folder,
                    Paths = [track.Path],
                    Bytes = track.SizeBytes
                });
        }
    }

    // --------------------------------------------------------------- Helpers

    /// <summary>The disc a disc folder is ("CD2" is 2); null for any other folder.</summary>
    public static int? DiscNumber(string folder)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));

        return DiscFolder().IsMatch(name) && int.TryParse(new string(name.Where(char.IsDigit).ToArray()), out var disc) && disc > 0 ? disc : null;
    }

    // "Disc One" is disc 1.
    private static readonly string[] DiscWords = ["", "one", "two", "three", "four", "five", "six"];

    /// <summary>
    /// An album folder named for one of its discs, beside the others:
    /// "Grey Tide (Deluxe) Disc 2", "Grey Tide [CD2]", "Grey Tide - Disc 2"
    /// is "Grey Tide (Deluxe)" (or "Grey Tide"), disc 2. Null for any other name.
    /// </summary>
    public static (string Album, int Disc)? DiscInName(string folder)
    {
        var match = DiscSuffix().Match(Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)));

        var word = Array.IndexOf(DiscWords, match.Groups["disc"].Value.ToLowerInvariant());

        return match.Success && (word > 0 ? word : int.TryParse(match.Groups["disc"].Value, out var number) ? number : 0) is > 0 and var disc && match.Groups["album"].Value.Trim(' ', '-', '_', '.') is { Length: > 0 } album
            ? (album, disc)
            : null;
    }

    /// <summary>An album's name without the disc a folder or tag puts after it ("Grey Tide Disc 1" is "Grey Tide").</summary>
    public static string WithoutDisc(string album) => DiscInName(album)?.Album ?? album;

    /// <summary>The disc a track's folder says it is on: a "CD2" folder, or an album folder named "… Disc 2".</summary>
    public static int? FolderDisc(string folder) =>
        string.IsNullOrEmpty(folder) ? null : DiscNumber(folder) ?? DiscInName(folder)?.Disc;

    /// <summary>The one folder an album's disc folders go into: "…\Grey Tide Disc 2" goes into "…\Grey Tide". Null when it isn't one.</summary>
    public static string? JoinedFolder(string folder) =>
        DiscInName(folder) is { } disc && Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder)) is { } parent
            ? Path.Combine(parent, disc.Album)
            : null;

    /// <summary>"…\Album\CD1" is part of "…\Album".</summary>
    public static string AlbumFolder(string folder) =>
        DiscFolder().IsMatch(Path.GetFileName(folder)) && Path.GetDirectoryName(folder) is { } parent
            ? parent
            : folder;

    /// <summary>
    /// Whether a track's folder belongs to this album: the album folder
    /// itself or one of its disc folders, never another album below it (an
    /// artist folder holds its albums, but they aren't part of it).
    /// </summary>
    public static bool InAlbum(string albumFolder, string trackFolder) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(AlbumFolder(Path.TrimEndingDirectorySeparator(trackFolder))),
            Path.TrimEndingDirectorySeparator(albumFolder),
            StringComparison.OrdinalIgnoreCase);

    private static string? AlbumArtistOf(MusicTrack track) =>
        track.Tags.AlbumArtist ?? track.Tags.Artist;

    // "album|artist" of the album the folder is mostly; null when it isn't mostly one.
    private static string? MainAlbumKey(List<MusicTrack> tracks)
    {
        var top =
            tracks
                .Where(track => track.Tags.Album is not null)
                .GroupBy(track => Key(track.Tags.Album!))
                .OrderByDescending(group => group.Count())
                .FirstOrDefault();

        // Only a folder that is mostly one album counts as a copy of it.
        return top is not null && top.Count() * 2 > tracks.Count ? $"{top.Key}|{Key(MusicAlbumGroups.ArtistOf(top.ToList()) ?? string.Empty)}" : null;
    }

    private static string AlbumLabel(string folder, List<MusicTrack> tracks)
    {
        var sample = tracks.FirstOrDefault(track => track.Tags.Album is not null);

        return sample is null
            ? Path.GetFileName(folder)
            : $"{(AlbumArtistOf(sample) is { } artist ? artist + " - " : null)}{sample.Tags.Album}";
    }

    public static string AlbumFolderName(string album, string? year) =>
        SafeName(year is null ? album : $"{album} ({year})");

    /// <summary>
    /// Takes out characters Windows won't allow in a folder name. A colon
    /// becomes a dash, as Lidarr writes it: "Pier: Live" is "Pier - Live".
    /// </summary>
    public static string SafeName(string name)
    {
        name = name.Replace(": ", " - ").Replace(':', '-');
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim().TrimEnd('.');

        return cleaned.Length == 0 ? "_" : cleaned;
    }

    /// <summary>Lower case letters and digits only, so names compare however they're written.</summary>
    public static string Key(string value)
    {
        var text = value.ToLowerInvariant().Replace("&", "and");

        if (text.StartsWith("the ", StringComparison.Ordinal))
        {
            text = text[4..];
        }

        var builder = new StringBuilder();

        foreach (var character in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark && char.IsLetterOrDigit(character))
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }

    private static int Depth(string root, string folder) =>
        PathContainment.IsPathUnderRoot(folder, root) || string.Equals(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase)
            ? Path.GetRelativePath(root, folder) is "." ? 0 : Path.GetRelativePath(root, folder).Split(Path.DirectorySeparatorChar).Length
            : 0;

    private static string RelativeTo(string root, string path) =>
        Path.GetRelativePath(root, path);

    private static long SizeOf(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static string Capitalize(string text) =>
        text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    [GeneratedRegex(@"(?<!\d)(19|20)\d\d(?!\d)|[\[\]\{\}]|\s-\s|\b(flac|mp3|aac|alac|wav|web|cd|vinyl|lossless|discography|24bit|16bit|320|v0)\b|\w\.\w+\.\w", RegexOptions.IgnoreCase)]
    private static partial Regex ReleaseFolder();

    [GeneratedRegex(@"\s*[\(\[].*$")]
    private static partial Regex EditionSuffix();

    [GeneratedRegex(@"[\s\-_.,:;!?/\\]+")]
    private static partial Regex WordSplit();

    [GeneratedRegex(@"\s*[\(\[][^\(\)\[\]]*[\)\]]\s*$")]
    private static partial Regex TrailingBrackets();

    [GeneratedRegex(@"^[\d\s.\-_]+")]
    private static partial Regex LeadingNumber();

    [GeneratedRegex(@"^(?:cd|disc|disk|digital media|vinyl)\s*\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex DiscFolder();

    [GeneratedRegex(@"^(?<album>.*?[^\s\(\[\-_.])[\s\-_.]*[\(\[]?\s*(?:cd|disc|disk)\s*(?<disc>\d{1,2}|one|two|three|four|five|six)\s*(?:of\s*\d{1,2}\s*)?[\)\]]?$", RegexOptions.IgnoreCase)]
    private static partial Regex DiscSuffix();
}
