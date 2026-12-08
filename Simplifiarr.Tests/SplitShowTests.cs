using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

[TestClass]
public class SplitShowFindTests
{
    private static TitleFolderInfo Describe(string folder) =>
        new(folder, StoragePlanner.RootOf(folder), folder.Contains("Pier") ? 10 : 2, 1000, false);

    [TestMethod]
    public void A_show_on_two_drives_is_found_and_Sonarrs_folder_is_suggested()
    {
        var folders = new[] { @"M:\TV\Pier", @"N:\TV\Pier (2019)", @"N:\TV\Gulls (2019)", @"M:\TV\Gulls (1975)", @"M:\TV\Shore", @"M:\TV2\Shore" };
        var sonarr = new Dictionary<string, ArrItem>(StringComparer.OrdinalIgnoreCase) { [@"N:\TV\Pier (2019)"] = new("Sonarr", 4, "Pier", @"N:\TV\Pier (2019)") };

        var found = SeasonCleanupService.FindAcrossDrives(StorageKinds.Tv, folders, sonarr, Describe);
        var pier = found.Single();

        Assert.AreEqual(StorageKinds.Tv, pier.Kind);
        Assert.AreEqual("Pier", pier.Name, "Gulls (2019) and Gulls (1975) are two shows; two Shores on one drive aren't split across drives.");
        CollectionAssert.AreEqual(new[] { @"M:\TV\Pier", @"N:\TV\Pier (2019)" }, pier.Folders.Select(folder => folder.Path).ToList());
        Assert.AreEqual(@"N:\TV\Pier (2019)", pier.Suggested.Path, "The folder Sonarr uses, so its next episode goes on being in the right place.");
    }

    [TestMethod]
    public void Without_Sonarr_the_folder_with_most_episodes_is_suggested()
    {
        var split =
            new SplitTitle(
                StorageKinds.Music,
                "Pier",
                [new TitleFolderInfo(@"M:\Music\Pier", @"M:\", 3, 100, false), new TitleFolderInfo(@"N:\Music\Pier", @"N:\", 9, 50, false)],
                null);

        Assert.AreEqual(@"N:\Music\Pier", split.Suggested.Path, "The artist's folder with the most tracks.");
    }

    [TestMethod]
    [DataRow(20, 20, 503, 40, true, DisplayName = "One folder all seeding: nothing of it can move")]
    [DataRow(11, 11, 29, 29, true, DisplayName = "Both folders all seeding")]
    [DataRow(20, 5, 503, 40, false, DisplayName = "Both folders have tracks a merge can move")]
    [DataRow(20, 0, 503, 0, false, DisplayName = "Nothing seeding")]
    public void A_title_split_only_by_seeding_is_held_apart(int firstTracks, int firstSeeding, int secondTracks, int secondSeeding, bool held)
    {
        var split =
            new SplitTitle(
                StorageKinds.Music,
                "Pier",
                [
                    new TitleFolderInfo(@"M:\Music\Pier", @"M:\", firstTracks, 100, false, firstSeeding),
                    new TitleFolderInfo(@"N:\Music\Pier", @"N:\", secondTracks, 50, false, secondSeeding)
                ],
                null);

        Assert.AreEqual(held, split.HeldBySeeding);
    }

    [TestMethod]
    public void What_counts_as_a_librarys_media()
    {
        Assert.IsTrue(SeasonCleanupService.IsMedia(StorageKinds.Movies, ".mkv"));
        Assert.IsFalse(SeasonCleanupService.IsMedia(StorageKinds.Movies, ".nfo"));
        Assert.IsTrue(SeasonCleanupService.IsMedia(StorageKinds.Music, ".flac"));
        Assert.IsFalse(SeasonCleanupService.IsMedia(StorageKinds.Music, ".jpg"));
        Assert.IsTrue(SeasonCleanupService.IsMedia(StorageKinds.Books, ".epub"));
        Assert.IsTrue(SeasonCleanupService.IsMedia(StorageKinds.Audiobooks, ".m4b"));
        Assert.IsTrue(SeasonCleanupService.IsMedia(StorageKinds.Comics, ".cbz"));
    }

    [TestMethod]
    public void A_folders_year_is_read_off_its_name()
    {
        Assert.AreEqual(2019, SeasonFolders.YearOf("Pier (2019)"));
        Assert.AreEqual(2019, SeasonFolders.YearOf("Pier [2019]"));
        Assert.IsNull(SeasonFolders.YearOf("Pier 2019 Special"));
        Assert.AreEqual("Pier", SeasonFolders.WithoutYear("Pier (2019)"));
    }
}

[TestClass]
public class SplitShowMoveTests : TempFolderTest
{
    private string _kept = default!;
    private string _other = default!;
    private FakeArrPaths _arr = default!;
    private FakeQuarantine _quarantine = default!;
    private StorageMoveService _mover = default!;

    [TestInitialize]
    public void Build()
    {
        _kept = Path.Combine(Folder, "second", "TV", "Pier");
        _other = Path.Combine(Folder, "first", "TV", "Pier");

        Directory.CreateDirectory(Path.Combine(_kept, "Season 01"));
        Directory.CreateDirectory(Path.Combine(_other, "Season 01"));
        Directory.CreateDirectory(Path.Combine(_other, "Season 02"));

        var settings =
            new DriveSettings(
                new SimplifiarrSettings
                {
                    DriveProfiles =
                    [
                        new DriveProfile { Name = "First", TvLibraryPath = Path.GetDirectoryName(_other)! },
                        new DriveProfile { Name = "Second", TvLibraryPath = Path.GetDirectoryName(_kept)! }
                    ]
                });

        _arr = new FakeArrPaths();
        _quarantine = new FakeQuarantine();
        _mover =
            new StorageMoveService(
                _arr,
                new StorageService(settings, new FileInventoryCacheService(new FileScannerService())),
                new HistoryService(settings),
                new IdleScans(),
                quarantine: _quarantine)
            {
                PauseBetweenTitles = TimeSpan.Zero
            };
    }

    private StorageMoveRequest Request() =>
        new(
            new StorageTitle { Kind = StorageKinds.Tv, Name = "Pier", FolderPath = _other, LibraryPath = Path.GetDirectoryName(_other)!, SizeBytes = 100 },
            Path.GetDirectoryName(_kept)!,
            MergeInto: _kept);

    [TestMethod]
    public async Task The_other_folders_files_move_into_the_kept_one_and_Sonarr_follows()
    {
        await File.WriteAllTextAsync(Path.Combine(_kept, "Season 01", "Pier S01E01.mkv"), "one");
        await File.WriteAllTextAsync(Path.Combine(_other, "Season 01", "Pier S01E01.mkv"), "one");
        await File.WriteAllTextAsync(Path.Combine(_other, "Season 01", "Pier S01E02.mkv"), "two");
        await File.WriteAllTextAsync(Path.Combine(_other, "Season 02", "Pier S02E01.mkv"), "three");
        _arr.KnownFolder = _other;

        var result = await _mover.MoveAsync(Request());

        Assert.IsTrue(result.Succeeded, result.Message);
        Assert.AreEqual("two", await File.ReadAllTextAsync(Path.Combine(_kept, "Season 01", "Pier S01E02.mkv")));
        Assert.AreEqual("three", await File.ReadAllTextAsync(Path.Combine(_kept, "Season 02", "Pier S02E01.mkv")));
        Assert.IsFalse(Directory.Exists(_other), "Everything moved or was already there, so the old folder is gone.");
        Assert.AreEqual(_kept, _arr.Moves.Single().Folder, "Sonarr had the folder that went, so it's pointed at the kept one.");
    }

    [TestMethod]
    public async Task The_kept_folders_own_version_wins_and_the_other_goes_to_Quarantine_so_one_folder_is_left()
    {
        await File.WriteAllTextAsync(Path.Combine(_kept, "tvshow.nfo"), "the kept one");
        await File.WriteAllTextAsync(Path.Combine(_other, "tvshow.nfo"), "another one");
        await File.WriteAllTextAsync(Path.Combine(_other, "Season 02", "Pier S02E01.mkv"), "three");

        var result = await _mover.MoveAsync(Request());

        Assert.IsTrue(result.Succeeded, result.Message);
        StringAssert.Contains(result.Message, "1 the kept folder has its own version of");
        StringAssert.Contains(result.Message, "The old folder is gone.");
        Assert.AreEqual("the kept one", await File.ReadAllTextAsync(Path.Combine(_kept, "tvshow.nfo")), "The kept folder's file is never replaced.");
        Assert.AreEqual(Path.Combine(_other, "tvshow.nfo"), _quarantine.Files.Single(), "The other version can be put back from Quarantine.");
        Assert.IsTrue(File.Exists(Path.Combine(_kept, "Season 02", "Pier S02E01.mkv")), "The rest moved.");
        Assert.IsFalse(Directory.Exists(_other), "One folder is left.");
        Assert.IsEmpty(_arr.Moves, "Sonarr wasn't using either folder here.");
    }

    [TestMethod]
    public async Task When_Sonarr_refuses_what_was_copied_is_taken_away_and_the_kept_folder_is_untouched()
    {
        await File.WriteAllTextAsync(Path.Combine(_kept, "Season 01", "Pier S01E01.mkv"), "one");
        await File.WriteAllTextAsync(Path.Combine(_other, "Season 02", "Pier S02E01.mkv"), "three");
        _arr.KnownFolder = _other;
        _arr.Refusal = "Sonarr said no.";

        var result = await _mover.MoveAsync(Request());

        Assert.IsFalse(result.Succeeded);
        Assert.IsFalse(File.Exists(Path.Combine(_kept, "Season 02", "Pier S02E01.mkv")), "The copy was taken away again.");
        Assert.IsTrue(File.Exists(Path.Combine(_kept, "Season 01", "Pier S01E01.mkv")), "What the kept folder had stays.");
        Assert.IsTrue(File.Exists(Path.Combine(_other, "Season 02", "Pier S02E01.mkv")), "Nothing left the other folder.");
    }
}

[TestClass]
public class LeftoverFolderTests : TempFolderTest
{
    private SeasonCleanupService Service(FakeArrPaths arr, FakeQuarantine quarantine)
    {
        var settings =
            new DriveSettings(
                new SimplifiarrSettings
                {
                    DriveProfiles =
                    [
                        new DriveProfile
                        {
                            Name = "D",
                            MovieLibraryPath = Path.Combine(Folder, "Movies"),
                            MusicLibraryPath = Path.Combine(Folder, "Music"),
                            BookLibraryPath = Path.Combine(Folder, "Books")
                        }
                    ]
                });

        return new SeasonCleanupService(settings, arr, new FakeSonarr(), new FakeTorrentClient(), new JellyfinClient(new HttpClient(), settings), quarantine, new HistoryService(settings));
    }

    private void Write(string relative, string text = "x")
    {
        var path = Path.Combine(Folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [TestMethod]
    public async Task A_folder_with_only_pictures_is_listed_and_goes_to_Quarantine_but_not_one_an_app_uses_or_a_Calibre_library()
    {
        Write(@"Movies\Night Pier (2019)\poster.jpg");
        Write(@"Movies\Night Pier (2019)\movie.nfo");
        Write(@"Movies\Harbour (2020)\Harbour (2020).mkv");
        Write(@"Movies\Gulls (2021)\poster.jpg");
        Write(@"Music\Low Tide\artist.jpg");
        Write(@"Music\Shore\Album\01 Pier.flac");
        Write(@"Music\Gulls\cover.jpg");
        Write(@"Music\Gulls\notes.json");
        Write(@"Movies\Shore Art Book\poster.jpg");
        Write(@"Movies\Shore Art Book\Shore Art Book.cbr");
        Write(@"Books\metadata.db");
        Write(@"Books\Low Tide\Pier (1)\cover.jpg");

        var arr = new FakeArrPaths();
        arr.All.Add(new ArrItem("Radarr", 9, "Gulls", Path.Combine(Folder, "Movies", "Gulls (2021)")));

        var quarantine = new FakeQuarantine();
        var service = Service(arr, quarantine);

        var found = await service.FindAcrossDrivesAsync();

        CollectionAssert.AreEquivalent(
            new[] { Path.Combine(Folder, "Movies", "Night Pier (2019)"), Path.Combine(Folder, "Music", "Low Tide") },
            found.Leftovers.Select(folder => folder.Path).ToList(),
            "Only pictures and info files: not with a film, a track, a comic or a file of another kind in it; not one Radarr is waiting to fill; nothing in a Calibre library.");
        Assert.IsEmpty(found.Split, "One drive: nothing is split across drives.");

        var nightPier = found.Leftovers.Single(folder => folder.Kind == StorageKinds.Movies);

        Assert.IsNull(await service.QuarantineFolderAsync(nightPier));
        Assert.HasCount(2, quarantine.Files);
        Assert.IsFalse(Directory.Exists(nightPier.Path), "The folder is gone.");
    }

    [TestMethod]
    public async Task A_folder_that_got_something_to_play_since_is_left()
    {
        Write(@"Movies\Night Pier (2019)\poster.jpg");

        var quarantine = new FakeQuarantine();
        var service = Service(new FakeArrPaths(), quarantine);
        var found = (await service.FindAcrossDrivesAsync()).Leftovers.Single();

        Write(@"Movies\Night Pier (2019)\Night Pier (2019).mkv");

        StringAssert.Contains(await service.QuarantineFolderAsync(found), "was left");
        Assert.IsEmpty(quarantine.Files);
    }
}
