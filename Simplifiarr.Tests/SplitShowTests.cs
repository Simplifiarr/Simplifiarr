using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

[TestClass]
public class SplitShowFindTests
{
    private static ShowFolderInfo Describe(string folder) =>
        new(folder, StoragePlanner.RootOf(folder), folder.Contains("Pier") ? 10 : 2, 1000, false);

    [TestMethod]
    public void A_show_on_two_drives_is_found_and_Sonarrs_folder_is_suggested()
    {
        var folders = new[] { @"M:\TV\Pier", @"N:\TV\Pier (2019)", @"N:\TV\Gulls (2019)", @"M:\TV\Gulls (1975)", @"M:\TV\Shore", @"M:\TV2\Shore" };
        var sonarr = new Dictionary<string, ArrItem>(StringComparer.OrdinalIgnoreCase) { [@"N:\TV\Pier (2019)"] = new("Sonarr", 4, "Pier", @"N:\TV\Pier (2019)") };

        var found = SeasonCleanupService.FindAcrossDrives(folders, sonarr, Describe);
        var pier = found.Single();

        Assert.AreEqual("Pier", pier.Show, "Gulls (2019) and Gulls (1975) are two shows; two Shores on one drive aren't split across drives.");
        CollectionAssert.AreEqual(new[] { @"M:\TV\Pier", @"N:\TV\Pier (2019)" }, pier.Folders.Select(folder => folder.Path).ToList());
        Assert.AreEqual(@"N:\TV\Pier (2019)", pier.Suggested.Path, "The folder Sonarr uses, so its next episode goes on being in the right place.");
    }

    [TestMethod]
    public void Without_Sonarr_the_folder_with_most_episodes_is_suggested()
    {
        var split =
            new SplitShow(
                "Pier",
                [new ShowFolderInfo(@"M:\TV\Pier", @"M:\", 3, 100, false), new ShowFolderInfo(@"N:\TV\Pier", @"N:\", 9, 50, false)],
                null);

        Assert.AreEqual(@"N:\TV\Pier", split.Suggested.Path);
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
