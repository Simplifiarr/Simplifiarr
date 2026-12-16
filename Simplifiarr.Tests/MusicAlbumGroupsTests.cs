using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

[TestClass]
public class MusicAlbumGroupsTests
{
    private const string Root = @"M:\Music";

    private static MusicTrack Track(string relative, string album, string artist, int? track = null, string? albumArtist = null, string? year = null, int? disc = null, string? release = null)
    {
        var path = Path.Combine(Root, relative);

        return new MusicTrack
        {
            Path = path,
            Folder = Path.GetDirectoryName(path)!,
            Extension = Path.GetExtension(path),
            SizeBytes = 5_000_000,
            LibraryRoot = Root,
            Tags = new MusicTags { Title = Path.GetFileNameWithoutExtension(path), Artist = artist, AlbumArtist = albumArtist, Album = album, Track = track, Year = year, Disc = disc, MbAlbumId = release }
        };
    }

    private static List<MusicIssue> Folders(params MusicTrack[] tracks) =>
        MusicAnalyzer.Analyze([Root], tracks, [], []).Where(issue => issue.Kind == MusicIssueKind.Folder).ToList();

    private static string[] TargetFolders(IEnumerable<MusicMove> moves) =>
        moves.Select(move => Path.GetRelativePath(Root, Path.GetDirectoryName(move.To)!)).Distinct().ToArray();

    [TestMethod]
    public void A_compilation_without_album_artists_stays_in_its_folder()
    {
        Assert.IsEmpty(Folders(
            Track(@"Various Artists\Night Shift (2020)\Pier.mp3", "Night Shift", "Low Tide", 1, year: "2020"),
            Track(@"Various Artists\Night Shift (2020)\Gulls.mp3", "Night Shift", "Night Pier", 2, year: "2020"),
            Track(@"Various Artists\Night Shift (2020)\Lamp.mp3", "Night Shift", "Lantern Bay", 3, year: "2020")));
    }

    [TestMethod]
    public void Several_album_artists_in_one_album_folder_dont_split_it()
    {
        Assert.IsEmpty(Folders(
            Track(@"Low Tide\Night Shift (2020)\CD 01\1.mp3", "Night Shift", "Low Tide", 1, "Low Tide", "2020", 1),
            Track(@"Low Tide\Night Shift (2020)\CD 01\2.mp3", "Night Shift", "Low Tide", 2, "Low Tide", "2020", 1),
            Track(@"Low Tide\Night Shift (2020)\CD 01\3.mp3", "Night Shift", "Low Tide", 3, "Low Tide", "2020", 1),
            Track(@"Low Tide\Night Shift (2020)\CD 02\1.mp3", "Night Shift", "Night Pier", 1, "Night Pier", "2020", 2),
            Track(@"Low Tide\Night Shift (2020)\CD 02\2.mp3", "Night Shift", "Lantern Bay", 2, "Lantern Bay", "2020", 2)));
    }

    [TestMethod]
    public void Loose_tracks_of_one_album_go_to_one_folder()
    {
        var guests = Folders(
            Track("Pier.mp3", "Harbour Lights", "Low Tide", 1, year: "2019"),
            Track("Gulls.mp3", "Harbour Lights", "Low Tide feat. Night Pier", 2, year: "2019"),
            Track("Lamp.mp3", "Harbour Lights", "Low Tide & Lantern Bay", 3, year: "2020")).Single();

        CollectionAssert.AreEqual(new[] { @"Low Tide\Harbour Lights (2019)" }, TargetFolders(guests.Moves));

        var compilation = Folders(
            Track("Pier.mp3", "Night Shift", "Low Tide", 1),
            Track("Gulls.mp3", "Night Shift", "Night Pier", 2),
            Track("Lamp.mp3", "Night Shift", "Lantern Bay", 3)).Single();

        CollectionAssert.AreEqual(new[] { @"Various Artists\Night Shift" }, TargetFolders(compilation.Moves));
    }

    [TestMethod]
    public void Two_artists_albums_of_one_name_stay_two_albums()
    {
        var loose = Folders(
            Track("a1.mp3", "Greatest Hits", "Low Tide", 1),
            Track("a2.mp3", "Greatest Hits", "Low Tide", 2),
            Track("b1.mp3", "Greatest Hits", "Night Pier", 1),
            Track("b2.mp3", "Greatest Hits", "Night Pier", 2)).Single();

        CollectionAssert.AreEquivalent(new[] { @"Low Tide\Greatest Hits", @"Night Pier\Greatest Hits" }, TargetFolders(loose.Moves));

        Assert.IsEmpty(Folders(
            Track(@"Low Tide\Greatest Hits (2019)\1.mp3", "Greatest Hits", "Low Tide", 1, year: "2019"),
            Track(@"Low Tide\Greatest Hits (2019)\3.mp3", "Greatest Hits", "Low Tide", 3, year: "2019"),
            Track(@"Night Pier\Greatest Hits (2019)\1.mp3", "Greatest Hits", "Night Pier", 1, year: "2019"),
            Track(@"Lantern Bay\Greatest Hits (2005)\2.mp3", "Greatest Hits", "Lantern Bay", 2, year: "2005")));
    }

    [TestMethod]
    public void A_compilation_spread_over_artist_folders_is_brought_together()
    {
        var split = Folders(
            Track(@"Low Tide\Night Shift (2020)\Pier.mp3", "Night Shift", "Low Tide", 3, "Low Tide", "2020"),
            Track(@"Night Pier\Night Shift (2020)\Gulls.mp3", "Night Shift", "Night Pier", 10, "Night Pier", "2020"),
            Track(@"Lantern Bay\Night Shift (2020)\Lamp.mp3", "Night Shift", "Lantern Bay", 32, "Lantern Bay", "2020")).Single();

        Assert.StartsWith("split|", split.Key);
        Assert.HasCount(3, split.Moves);
        CollectionAssert.AreEqual(new[] { @"Various Artists\Night Shift (2020)" }, TargetFolders(split.Moves));
    }

    [TestMethod]
    public void The_same_release_is_one_album_whatever_its_years_say()
    {
        var one = Track(@"Low Tide\Night Shift\1.mp3", "Night Shift", "Low Tide", 1, release: "r1");
        var other = Track(@"Night Pier\Night Shift\2.mp3", "Night Shift", "Night Pier", 2, year: "2020", release: "r1");

        Assert.IsTrue(MusicAlbumGroups.SameAlbum([one], [other]));

        other.Tags.MbAlbumId = null;

        Assert.IsFalse(MusicAlbumGroups.SameAlbum([one], [other]), "Not sure enough without it.");
    }

    [TestMethod]
    public void Downloads_made_per_track_artist_go_to_one_album_folder()
    {
        var tracks = new[]
        {
            Track(@"Low Tide\Night Shift\Pier.mp3", "Night Shift", "Low Tide", 3, year: "2020"),
            Track(@"Night Pier\Night Shift\Gulls.mp3", "Night Shift", "Night Pier", 10, year: "2020"),
            Track(@"Low Tide\Harbour Lights [FLAC]\1.mp3", "Harbour Lights", "Low Tide", 1, year: "2019")
        };

        var loose = new[]
        {
            Track(@"Low Tide\Lantern Bay\01 - a.mp3", "Lantern Bay", "Low Tide", 1),
            Track(@"Night Pier\Lantern Bay\02 - b.mp3", "Lantern Bay", "Night Pier", 2)
        };

        var moves = MusicAnalyzer.AlbumsTogether(Root, [.. tracks, .. loose], loose.ToHashSet());

        CollectionAssert.AreEquivalent(new[] { @"Various Artists\Night Shift", @"Various Artists\Lantern Bay" }, TargetFolders(moves));
        Assert.HasCount(4, moves, "The album that came in one folder keeps it.");
    }

    [TestMethod]
    public void Discs_numbered_in_words_are_one_album()
    {
        Assert.AreEqual(("Night Shift", 2), MusicAnalyzer.DiscInName("Night Shift (Disc Two)"));

        Assert.IsEmpty(Folders(
            Track(@"Low Tide\Night Shift\CD 01\1.mp3", "Night Shift (Disc One)", "Low Tide", 1),
            Track(@"Low Tide\Night Shift\CD 01\2.mp3", "Night Shift (Disc One)", "Low Tide", 2),
            Track(@"Low Tide\Night Shift\CD 02\1.mp3", "Night Shift (Disc Two)", "Low Tide", 1),
            Track(@"Low Tide\Night Shift\CD 02\2.mp3", "Night Shift (Disc Two)", "Low Tide", 2)));
    }
}

[TestClass]
public class MusicAlbumFilesTests : TempFolderTest
{
    [TestMethod]
    public async Task Bringing_an_album_together_takes_its_pictures_and_leaves_no_folders()
    {
        var root = Path.Combine(Folder, "Music");

        string Put(string relative, byte[] content)
        {
            var path = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, content);
            return path;
        }

        foreach (var (artist, track) in new[] { ("Low Tide", 3), ("Night Pier", 10) })
        {
            Put($@"{artist}\Night Shift\{track}.flac", MusicFileTests.Flac($"TITLE=Song {track}", $"ARTIST={artist}", "ALBUM=Night Shift", $"TRACKNUMBER={track}", "DATE=2020"));
            Put($@"{artist}\Night Shift\cover.jpg", [1]);
        }

        var artistPicture = Put(@"Low Tide\folder.jpg", [2]);
        var settings = new DriveSettings(new SimplifiarrSettings { DriveProfiles = [new DriveProfile { Name = "D", Enabled = true, MusicLibraryPath = root }] });
        var quarantine = new FakeQuarantine();
        var service = new MusicCleanupService(settings, quarantine, new HistoryService(settings)) { UndoFile = Path.Combine(Folder, "undo.json") };

        await service.ScanAsync();

        var message = await service.TidyAllAsync(service.Result!.Issues.Where(issue => issue.Key.StartsWith("split|")).ToList());
        var album = Path.Combine(root, "Various Artists", "Night Shift (2020)");

        CollectionAssert.AreEquivalent(new[] { "3.flac", "10.flac", "cover.jpg" }, Directory.GetFiles(album).Select(Path.GetFileName).ToArray(), message);
        Assert.HasCount(1, quarantine.Files, "The second cover.");
        Assert.IsTrue(File.Exists(artistPicture), "The artist's own picture stays.");
        Assert.IsFalse(Directory.Exists(Path.Combine(root, "Night Pier")));
        Assert.IsFalse(Directory.Exists(Path.Combine(root, "Low Tide", "Night Shift")));

        await service.UndoTidyAllAsync();
        Assert.IsTrue(File.Exists(Path.Combine(root, "Night Pier", "Night Shift", "10.flac")));
        Assert.IsTrue(File.Exists(Path.Combine(root, "Low Tide", "Night Shift", "3.flac")));
    }
}
