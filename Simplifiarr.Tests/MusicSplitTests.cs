using System.Diagnostics;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Services.Metadata;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

[TestClass]
public class MusicSplitPlannerTests
{
    private const string Root = @"M:\Music";
    private const string Folder = @"M:\Music\Low Tide\Harbour Lights";

    private static MusicTrack Track(string file, string title, int number, string album = "Harbour Lights") =>
        new()
        {
            Path = Path.Combine(Folder, file),
            Folder = Folder,
            Extension = ".flac",
            LibraryRoot = Root,
            Tags = new MusicTags { Title = title, Artist = "Low Tide", Album = album, Track = number }
        };

    private static MbRelease Release(string id, string title, string? type, string year, params (string Title, string Recording, int Seconds)[] tracks) =>
        new(id, title, "Low Tide", year, "XW", null,
            [new MbMedium(1, "Digital Media", tracks.Select((track, index) => new MbTrack(index + 1, track.Title, "Low Tide") { RecordingId = track.Recording, LengthMs = track.Seconds * 1000 }).ToList())])
        {
            PrimaryType = type,
            ReleaseGroupId = "group-" + id,
            Status = "Official"
        };

    private static readonly MbRelease Main = Release("main", "Harbour Lights", "Album", "2024", ("Pier", "rec-pier", 200), ("Gulls", "rec-gulls", 180));

    private static List<MusicTrack> Folder4() =>
    [
        Track("01 Pier.flac", "Pier", 1),
        Track("02 Gulls.flac", "Gulls", 2),
        Track("03 Yesterday.flac", "Yesterday", 3),
        Track("04 Still So Far.flac", "Still So Far", 4)
    ];

    private static MusicSplit Plan(
        List<MusicTrack> tracks,
        IReadOnlyList<MbRelease> candidates,
        Dictionary<string, IReadOnlySet<string>>? heard = null,
        Dictionary<string, int>? lengths = null,
        IReadOnlySet<string>? unwritable = null,
        Func<string, bool>? exists = null) =>
        MusicSplitPlanner.Plan(
            Folder, Root, tracks, unwritable ?? new HashSet<string>(), Main, candidates,
            heard ?? [], lengths ?? [], new MetadataKindRules(), exists ?? (_ => false));

    [TestMethod]
    public void A_track_heard_on_a_single_goes_to_the_singles_folder_and_one_found_nowhere_goes_to_Sort()
    {
        var tracks = Folder4();
        var single = Release("single", "Yesterday", "Single", "2023", ("Yesterday", "rec-yesterday", 210), ("Yesterday (Acoustic)", "rec-y2", 200));

        var split = Plan(tracks, [single], heard: new() { [tracks[2].Path] = new HashSet<string> { "rec-yesterday" } });

        Assert.HasCount(2, split.Releases);

        var stays = split.Releases[0];
        Assert.IsTrue(stays.Stays);
        Assert.HasCount(2, stays.Tracks);
        Assert.IsTrue(stays.Tracks.All(track => !track.Moves));

        var moved = split.Releases[1];
        Assert.AreEqual(@"M:\Music\Low Tide\Yesterday (2023)", moved.Folder);
        Assert.AreEqual(@"M:\Music\Low Tide\Yesterday (2023)\03 Yesterday.flac", moved.Tracks.Single().NewPath);
        Assert.AreEqual(MusicTrackMatchedBy.Sound, moved.Tracks.Single().By);
        Assert.AreEqual("Yesterday", moved.Tracks.Single().New.Album, "A moved track gets its release's album, whatever the rules, or it'd still show on the old one.");
        Assert.AreEqual(1, moved.Tracks.Single().New.Track);

        var sort = split.ToSort.Single();
        Assert.AreEqual(tracks[3].Path, sort.Path);
        Assert.AreEqual(@"M:\Music Sort\Low Tide\Harbour Lights\04 Still So Far.flac", sort.NewPath);
        Assert.IsTrue(split.AnythingToDo);
    }

    [TestMethod]
    public void By_title_a_track_must_also_be_as_long_as_the_releases()
    {
        var tracks = Folder4();
        var single = Release("single", "Yesterday", "Single", "2023", ("Yesterday", "rec-yesterday", 210));
        var ep = Release("ep", "Still So Far", "EP", "2022", ("Still So Far", "rec-ssf", 240));

        var split = Plan(tracks, [single, ep], lengths: new() { [tracks[2].Path] = 212, [tracks[3].Path] = 300 });

        Assert.AreEqual("Yesterday", split.Releases.Single(release => !release.Stays).Release.Title, "Two seconds off is the same track.");
        StringAssert.Contains(split.ToSort.Single().Why, "5:00 long and that one is 4:00");

        var unknown = Plan(tracks, [single]);
        Assert.HasCount(2, unknown.ToSort, "Without its length, a title alone isn't enough.");
        StringAssert.Contains(unknown.ToSort.Single(track => track.Path == tracks[2].Path).Why, "couldn't be compared");
    }

    [TestMethod]
    public void The_album_is_chosen_over_a_single_with_the_same_track_and_seeding_tracks_stay()
    {
        var tracks = Folder4();
        var heard = new Dictionary<string, IReadOnlySet<string>> { [tracks[2].Path] = new HashSet<string> { "rec-yesterday" } };
        var single = Release("single", "Yesterday", "Single", "2023", ("Yesterday", "rec-yesterday", 210));
        var album = Release("album", "Other Shores", "Album", "2023", ("Sea", "rec-sea", 100), ("Yesterday", "rec-yesterday", 210));
        var compilation = Release("best", "Best Of", "Album", "2025", ("Yesterday", "rec-yesterday", 210)) with { SecondaryTypes = ["Compilation"] };

        var split = Plan(tracks, [single, compilation, album], heard: heard, unwritable: new HashSet<string> { tracks[3].Path });

        Assert.AreEqual("Other Shores", split.Releases[1].Release.Title);
        Assert.AreEqual(2, split.Releases[1].Tracks.Single().New.Track);
        Assert.IsEmpty(split.ToSort, "The seeding track isn't sent to Sort either.");
        CollectionAssert.AreEqual(new[] { tracks[3].Path }, split.Seeding.ToList());
    }

    [TestMethod]
    public void A_track_whose_name_is_already_in_the_releases_folder_goes_to_Sort()
    {
        var tracks = Folder4();
        var single = Release("single", "Yesterday", "Single", "2023", ("Yesterday", "rec-yesterday", 210));

        var split = Plan(tracks, [single],
            heard: new() { [tracks[2].Path] = new HashSet<string> { "rec-yesterday" } },
            exists: path => path.EndsWith(@"Yesterday (2023)\03 Yesterday.flac", StringComparison.OrdinalIgnoreCase));

        Assert.HasCount(1, split.Releases);
        StringAssert.Contains(split.ToSort.Single(track => track.Path == tracks[2].Path).Why, "already in that album's folder");
    }
}

[TestClass]
public class MusicSplitServiceTests : TempFolderTest
{
    private async Task<string> MakeTrack(string folder, string name, string title, int track)
    {
        if (FfprobeLocator.FindFfmpeg() is not { } ffmpeg)
        {
            Assert.Inconclusive("ffmpeg isn't installed here.");

            return string.Empty;
        }

        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);

        using var make = Process.Start(new ProcessStartInfo
        {
            FileName = ffmpeg,
            ArgumentList =
            {
                "-v", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=3",
                "-metadata", $"title={title}", "-metadata", "artist=Low Tide", "-metadata", "album=Harbour Lights",
                "-metadata", $"track={track}", "-metadata", "date=2024", path
            },
            UseShellExecute = false,
            CreateNoWindow = true
        })!;

        await make.WaitForExitAsync();

        return path;
    }

    private static MbRelease Release(string id, string title, string year, params string[] titles) =>
        new(id, title, "Low Tide", year, null, null,
            [new MbMedium(1, null, titles.Select((name, index) => new MbTrack(index + 1, name, "Low Tide") { RecordingId = $"rec-{name}" }).ToList())])
        {
            ReleaseGroupId = "group-" + id,
            PrimaryType = "Album"
        };

    private (MetadataFixerService Fixer, JellyfinSettings Settings, string Library) Fixer(MetadataMusicServiceTests.FakeMusicBrainz musicBrainz)
    {
        var library = Path.Combine(Folder, "music");
        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];

        var http = new HttpClient(new FakeMetadataWeb());

        var fixer = new MetadataFixerService(
            new JellyfinClient(http, settings), settings, new HistoryService(settings), http, [new MusicBrainzSource()], Path.Combine(Folder, "data"),
            musicBrainz: musicBrainz);

        return (fixer, settings, library);
    }

    [TestMethod]
    public async Task An_edition_with_every_track_is_used_instead_of_one_with_only_some()
    {
        var musicBrainz = new MetadataMusicServiceTests.FakeMusicBrainz(Release("standard", "Harbour Lights", "2024", "Pier", "Gulls") with { ReleaseGroupId = "g" });
        musicBrainz.Editions.Add(Release("deluxe", "Harbour Lights", "2024", "Pier", "Gulls", "Tide", "Sea") with { ReleaseGroupId = "g", Disambiguation = "deluxe" });

        var (fixer, _, library) = Fixer(musicBrainz);
        var album = Path.Combine(library, "Low Tide", "Harbour Lights");
        await MakeTrack(album, "01 Pier.flac", "Pier", 1);
        await MakeTrack(album, "02 Gulls.flac", "Gulls", 2);
        await MakeTrack(album, "03 Tide.flac", "Tide", 3);

        await fixer.ScanAsync(MetadataKind.Music);

        var review = fixer.State(MetadataKind.Music).Reviews.Single();
        Assert.AreEqual("deluxe", review.MatchId);
        Assert.IsFalse(review.Partial);
    }

    [TestMethod]
    public async Task An_albums_disc_folders_are_one_card_and_applying_puts_them_in_one_folder()
    {
        var release =
            new MbRelease("two", "Harbour Lights", "Low Tide", "2024", null, null,
            [
                new MbMedium(1, "CD", [new MbTrack(1, "Pier", "Low Tide") { RecordingId = "rec-1" }, new MbTrack(2, "Gulls", "Low Tide") { RecordingId = "rec-2" }]),
                new MbMedium(2, "CD", [new MbTrack(1, "Pier (demo)", "Low Tide") { RecordingId = "rec-3" }, new MbTrack(2, "Gulls (demo)", "Low Tide") { RecordingId = "rec-4" }])
            ]) { ReleaseGroupId = "group-two", PrimaryType = "Album" };

        var (fixer, settings, library) = Fixer(new MetadataMusicServiceTests.FakeMusicBrainz(release));
        settings.Settings.MusicTagsInFiles = true; // This test is about the files themselves.

        var artist = Path.Combine(library, "Low Tide");
        var one = Path.Combine(artist, "Harbour Lights Disc 1");
        var two = Path.Combine(artist, "Harbour Lights Disc 2");
        await MakeTrack(one, "01 Pier.flac", "Pier", 1);
        await MakeTrack(one, "02 Gulls.flac", "Gulls", 2);
        await MakeTrack(two, "01 Pier (demo).flac", "Pier (demo)", 1);
        await MakeTrack(two, "02 Gulls (demo).flac", "Gulls (demo)", 2);
        await File.WriteAllTextAsync(Path.Combine(two, "notes.txt"), "rip log");

        await fixer.ScanAsync(MetadataKind.Music);

        var review = fixer.State(MetadataKind.Music).Reviews.Single();
        Assert.AreEqual(one, review.Item.Path, "Both discs are one card, under the first disc's folder.");
        Assert.AreEqual(MetadataFields.DiscFolders, review.Changes[0].Field);

        var result = await fixer.ApplyAsync(MetadataKind.Music, [new MetadataApply(review, review.Changes.Select(change => change.Field).ToList())]);

        Assert.IsEmpty(result.Problems, string.Join("; ", result.Problems));

        var joined = Path.Combine(artist, "Harbour Lights");
        Assert.IsFalse(Directory.Exists(one));
        Assert.IsFalse(Directory.Exists(two), "Emptied, its folder is gone.");
        Assert.IsTrue(File.Exists(Path.Combine(joined, "notes.txt")), "What else was in it went too.");
        Assert.AreEqual(2, MusicTagReader.Read(Path.Combine(joined, "CD 02", "01 Pier (demo).flac")).Disc);
        Assert.AreEqual(1, MusicTagReader.Read(Path.Combine(joined, "CD 01", "01 Pier.flac")).Disc);
        Assert.AreEqual("Harbour Lights", MusicTagReader.Read(Path.Combine(joined, "CD 02", "02 Gulls (demo).flac")).Album);

        var undo = fixer.Undos(MetadataKind.Music).Single();
        var (done, message) = await fixer.UndoAsync(undo.Id);

        Assert.IsTrue(done, message);
        Assert.IsTrue(File.Exists(Path.Combine(two, "01 Pier (demo).flac")));
        Assert.IsTrue(File.Exists(Path.Combine(two, "notes.txt")));
        Assert.IsNull(MusicTagReader.Read(Path.Combine(two, "01 Pier (demo).flac")).Disc);
        Assert.IsFalse(Directory.Exists(joined), "The folder it made is gone again.");
    }

    [TestMethod]
    public async Task A_split_moves_the_tracks_tags_them_and_undo_puts_everything_back()
    {
        var main = Release("main", "Harbour Lights", "2024", "Pier", "Gulls");
        var single = Release("single", "Yesterday", "2023", "Yesterday");
        var musicBrainz = new MetadataMusicServiceTests.FakeMusicBrainz(main, single);

        var (fixer, settings, library) = Fixer(musicBrainz);
        settings.Settings.MusicTagsInFiles = true; // This test is about writing the files themselves.
        var album = Path.Combine(library, "Low Tide", "Harbour Lights");
        await MakeTrack(album, "01 Pier.flac", "Pier", 1);
        await MakeTrack(album, "02 Gulls.flac", "Gulls", 2);
        var yesterday = await MakeTrack(album, "03 Yesterday.flac", "Yesterday", 3);
        var odd = await MakeTrack(album, "04 Odd.flac", "Odd", 4);

        var tracks = new[] { "01 Pier.flac", "02 Gulls.flac", "03 Yesterday.flac", "04 Odd.flac" }
            .Select(name => new MusicTrack { Path = Path.Combine(album, name), Folder = album, Extension = ".flac", LibraryRoot = library, Tags = MusicTagReader.Read(Path.Combine(album, name)) })
            .ToList();

        var split = MusicSplitPlanner.Plan(album, library, tracks, new HashSet<string>(), main, [single],
            new Dictionary<string, IReadOnlySet<string>> { [yesterday] = new HashSet<string> { "rec-Yesterday" } }, new Dictionary<string, int>(), new MetadataKindRules(), File.Exists);

        var review = new MetadataReview { Item = MusicAlbumPlanner.Item(album, tracks), Match = MetadataMatch.Unsure, MatchSource = MusicAlbumSources.MusicBrainz, MatchId = "main", Partial = true };
        var result = await fixer.ApplySplitAsync(review, split);

        Assert.IsEmpty(result.Problems, string.Join("; ", result.Problems));

        var movedTo = Path.Combine(library, "Low Tide", "Yesterday (2023)", "03 Yesterday.flac");
        var sorted = Path.Combine(library + " Sort", "Low Tide", "Harbour Lights", "04 Odd.flac");

        Assert.IsTrue(File.Exists(movedTo));
        Assert.IsTrue(File.Exists(sorted));
        Assert.IsFalse(File.Exists(yesterday));
        Assert.AreEqual("Yesterday", MusicTagReader.Read(movedTo).Album);
        Assert.AreEqual(1, MusicTagReader.Read(movedTo).Track);

        var undo = fixer.Undos(MetadataKind.Music).Single();
        var (done, message) = await fixer.UndoAsync(undo.Id);

        Assert.IsTrue(done, message);
        Assert.IsTrue(File.Exists(yesterday));
        Assert.IsTrue(File.Exists(odd));
        Assert.AreEqual("Harbour Lights", MusicTagReader.Read(yesterday).Album);
        Assert.AreEqual(3, MusicTagReader.Read(yesterday).Track);
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(movedTo)), "The folder it made is gone again.");
        Assert.IsFalse(Directory.Exists(library + " Sort"), "So is the Sort folder, emptied.");
        Assert.IsTrue(Directory.Exists(Path.Combine(library, "Low Tide")), "The artist's folder still has the album in it.");
    }
}
