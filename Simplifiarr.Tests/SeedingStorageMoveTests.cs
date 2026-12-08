using System.Text;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

/// <summary>
/// Moving a title that's still seeding: the torrent client moves the
/// torrent, and the library on the new drive is linked to the moved files.
/// One real drive stands in for two: "c" and "h" folders.
/// </summary>
[TestClass]
public class SeedingStorageMoveTests : TempFolderTest
{
    private const string Hash = "abc123";
    private const string Release = "Night.Pier.2021.1080p";

    private static readonly byte[] FilmBytes = Encoding.UTF8.GetBytes("the film, every byte");

    private string _oldMovies = string.Empty;
    private string _newMovies = string.Empty;
    private string _oldTorrents = string.Empty;
    private string _newTorrents = string.Empty;
    private string _quarantine = string.Empty;

    private FakeTorrentClient _client = default!;
    private FakeArrPaths _arr = default!;
    private StorageMoveService _mover = default!;
    private SimplifiarrSettings _settings = default!;

    [TestInitialize]
    public void Build()
    {
        _oldMovies = Path.Combine(Folder, "c", "Movies");
        _newMovies = Path.Combine(Folder, "h", "Movies");
        _oldTorrents = Path.Combine(Folder, "c", "Torrents");
        _newTorrents = Path.Combine(Folder, "h", "Torrents");
        _quarantine = Path.Combine(Folder, "quarantine");

        foreach (var folder in new[] { _oldMovies, _newMovies, _oldTorrents, _newTorrents, _quarantine })
        {
            Directory.CreateDirectory(folder);
        }

        _settings =
            new SimplifiarrSettings
            {
                DriveProfiles =
                [
                    new DriveProfile { Name = "C", DownloadPath = _oldTorrents, MovieLibraryPath = _oldMovies },
                    new DriveProfile { Name = "H", DownloadPath = _newTorrents, MovieLibraryPath = _newMovies }
                ]
            };

        var settings = new DriveSettings(_settings);

        _client = new FakeTorrentClient();
        _arr = new FakeArrPaths();

        _mover =
            new StorageMoveService(
                _arr,
                new StorageService(settings, new FileInventoryCacheService(new FileScannerService())),
                new HistoryService(settings),
                new IdleScans(),
                settings: settings,
                client: _client)
            {
                RequireOtherDrive = false,
                PauseBetweenTitles = TimeSpan.Zero,
                TorrentPollInterval = TimeSpan.FromMilliseconds(1),
                RemoveOldFolder = folder =>
                {
                    Directory.Move(folder, Path.Combine(_quarantine, Path.GetFileName(folder)));

                    return true;
                }
            };
    }

    /// <summary>A film in the library, a hardlink of a torrent's file, with subtitles that aren't the torrent's.</summary>
    private (StorageTitle Title, string Film) SeedingFilm()
    {
        var seed = Path.Combine(_oldTorrents, Release, Release + ".mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(seed)!);
        File.WriteAllBytes(seed, FilmBytes);

        var folder = Path.Combine(_oldMovies, "Night Pier (2021)");
        Directory.CreateDirectory(folder);

        var film = Path.Combine(folder, "Night Pier (2021).mkv");
        Assert.IsNull(NativeHardlinks.CreateHardlink(seed, film));
        File.WriteAllText(Path.Combine(folder, "Night Pier (2021).en.srt"), "subtitles");

        var torrent = new TorrentRecord
        {
            TorrentHash = Hash,
            Name = Release,
            SavePath = _oldTorrents,
            ContentPath = Path.GetDirectoryName(seed)!,
            SizeBytes = FilmBytes.Length,
            Progress = 1,
            State = "uploading",
            Status = QbittorrentClient.MapState("uploading")
        };

        _client.Torrents.Add(torrent);
        _client.Files[Hash] = [(new TorrentContentFile(Path.Combine(Release, Release + ".mkv"), FilmBytes.Length), FilmBytes)];

        return (new StorageTitle { Name = "Night Pier", Kind = StorageKinds.Movies, FolderPath = folder, LibraryPath = _oldMovies, SizeBytes = FilmBytes.Length, SeedingBytes = FilmBytes.Length }, film);
    }

    [TestMethod]
    public async Task A_seeding_film_moves_with_its_torrent_and_the_new_library_is_linked_to_the_moved_files()
    {
        var (title, film) = SeedingFilm();
        _arr.KnownFolder = title.FolderPath;

        var result = await _mover.MoveAsync(new StorageMoveRequest(title, _newMovies, WithTorrents: true));

        Assert.IsTrue(result.Succeeded, result.Message);

        var newSeed = Path.Combine(_newTorrents, Release, Release + ".mkv");
        var newFilm = Path.Combine(_newMovies, "Night Pier (2021)", "Night Pier (2021).mkv");

        Assert.AreEqual(_newTorrents, _client.Torrents.Single().SavePath, "The torrent client moved the torrent.");
        CollectionAssert.IsSubsetOf(new[] { $"setLocation {_newTorrents}", "recheck", "start" }, _client.Calls);

        Assert.AreEqual(NativeHardlinks.GetIdentity(newSeed)!.Value.FileIndex, NativeHardlinks.GetIdentity(newFilm)!.Value.FileIndex, "The library file is the torrent's file.");
        Assert.AreEqual("subtitles", File.ReadAllText(Path.Combine(_newMovies, "Night Pier (2021)", "Night Pier (2021).en.srt")));

        Assert.AreEqual((Path.Combine(_newMovies, "Night Pier (2021)"), _newMovies), _arr.Moves.Single(), "Radarr has the new folder.");
        Assert.HasCount(1, _arr.Rescans);

        Assert.IsFalse(Directory.Exists(title.FolderPath));
        Assert.IsTrue(File.Exists(Path.Combine(_quarantine, "Night Pier (2021)", "Night Pier (2021).mkv")), "The old library folder went to Quarantine.");
        Assert.IsFalse(File.Exists(film));
        StringAssert.Contains(result.Message, "Quarantine");
    }

    [TestMethod]
    public async Task When_the_check_after_the_move_fails_the_old_library_is_left_untouched()
    {
        var (title, film) = SeedingFilm();
        _client.StopNextCheck = true;

        var result = await _mover.MoveAsync(new StorageMoveRequest(title, _newMovies, WithTorrents: true));

        Assert.IsFalse(result.Succeeded);
        StringAssert.Contains(result.Message, "didn't pass");
        Assert.IsTrue(File.Exists(film), "Nothing is lost: the library on the old drive is still there.");
        Assert.AreEqual(FilmBytes.Length, new FileInfo(film).Length);
        Assert.IsFalse(Directory.Exists(Path.Combine(_newMovies, "Night Pier (2021)")));
        Assert.IsEmpty(_arr.Moves);
    }

    [TestMethod]
    public async Task A_torrent_that_also_seeds_another_title_is_not_moved()
    {
        var (title, _) = SeedingFilm();

        var otherTitle = Path.Combine(_oldMovies, "Night Pier Extras");
        Directory.CreateDirectory(otherTitle);
        Assert.IsNull(NativeHardlinks.CreateHardlink(Path.Combine(_oldTorrents, Release, Release + ".mkv"), Path.Combine(otherTitle, "extra.mkv")));

        var result = await _mover.MoveAsync(new StorageMoveRequest(title, _newMovies, WithTorrents: true));

        Assert.IsFalse(result.Succeeded);
        StringAssert.Contains(result.Message, "isn't part of this title");
        Assert.IsEmpty(_client.Calls, "The torrent wasn't touched.");
    }

    /// <summary>The title's folder on the new drive already, with its own subtitles and another film.</summary>
    private string KeptFolder()
    {
        var kept = Path.Combine(_newMovies, "Night Pier (2021)");
        Directory.CreateDirectory(kept);
        File.WriteAllText(Path.Combine(kept, "Night Pier (2021).en.srt"), "the kept subtitles");
        File.WriteAllText(Path.Combine(kept, "Night Pier Gulls.mkv"), "another film");

        return kept;
    }

    [TestMethod]
    public async Task A_seeding_folder_merges_into_the_folder_its_title_has_on_the_other_drive()
    {
        var (title, film) = SeedingFilm();
        var kept = KeptFolder();

        // The kept folder already had a copy of the film: same bytes, its own file.
        File.WriteAllBytes(Path.Combine(kept, "Night Pier (2021).mkv"), FilmBytes);
        _arr.KnownFolder = kept;

        var result = await _mover.MoveAsync(new StorageMoveRequest(title, _newMovies, WithTorrents: true, MergeInto: kept));

        Assert.IsTrue(result.Succeeded, result.Message);
        StringAssert.Contains(result.Message, "into");

        var newSeed = Path.Combine(_newTorrents, Release, Release + ".mkv");
        var keptFilm = Path.Combine(kept, "Night Pier (2021).mkv");

        Assert.AreEqual(_newTorrents, _client.Torrents.Single().SavePath, "The torrent client moved the torrent to the kept drive.");
        Assert.AreEqual(NativeHardlinks.GetIdentity(newSeed)!.Value.FileIndex, NativeHardlinks.GetIdentity(keptFilm)!.Value.FileIndex, "Its copy of the film is now the torrent's file: stored once.");
        Assert.AreEqual("the kept subtitles", File.ReadAllText(Path.Combine(kept, "Night Pier (2021).en.srt")), "The kept folder's own subtitles stay.");
        Assert.AreEqual("another film", File.ReadAllText(Path.Combine(kept, "Night Pier Gulls.mkv")));
        Assert.IsEmpty(Directory.GetFiles(kept, "*.simplifiarr-aside"));

        Assert.IsEmpty(_arr.Moves, "Radarr already has the kept folder.");
        Assert.HasCount(1, _arr.Rescans);
        Assert.IsFalse(Directory.Exists(title.FolderPath), "One folder is left.");
        Assert.IsFalse(File.Exists(film));
    }

    [TestMethod]
    public async Task A_seeding_merge_stops_when_both_folders_have_a_different_version()
    {
        var (title, film) = SeedingFilm();
        var kept = KeptFolder();
        File.WriteAllText(Path.Combine(kept, "Night Pier (2021).mkv"), "a different cut");

        var result = await _mover.MoveAsync(new StorageMoveRequest(title, _newMovies, WithTorrents: true, MergeInto: kept));

        Assert.IsFalse(result.Succeeded);
        StringAssert.Contains(result.Message, "aren't the same file");
        Assert.IsEmpty(_client.Calls, "The torrent wasn't touched.");
        Assert.IsTrue(File.Exists(film));
        Assert.AreEqual("a different cut", File.ReadAllText(Path.Combine(kept, "Night Pier (2021).mkv")));
    }

    [TestMethod]
    public async Task When_a_seeding_merge_fails_the_kept_folder_is_as_it_was()
    {
        var (title, film) = SeedingFilm();
        var kept = KeptFolder();
        _client.StopNextCheck = true;

        var result = await _mover.MoveAsync(new StorageMoveRequest(title, _newMovies, WithTorrents: true, MergeInto: kept));

        Assert.IsFalse(result.Succeeded);
        Assert.IsTrue(File.Exists(film));
        CollectionAssert.AreEquivalent(
            new[] { "Night Pier (2021).en.srt", "Night Pier Gulls.mkv" },
            Directory.GetFiles(kept).Select(Path.GetFileName).ToList(),
            "Never removed: the kept folder is someone's library.");
    }

    /// <summary>A torrent seeding on "h" whose film was copied (not linked) into the library on "c".</summary>
    private (SeedMoveCandidate Candidate, string Seed, string Film) CopiedFilm(byte[] libraryBytes)
    {
        var seed = Path.Combine(_newTorrents, Release, Release + ".mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(seed)!);
        File.WriteAllBytes(seed, FilmBytes);

        var folder = Path.Combine(_oldMovies, "Night Pier (2021)");
        Directory.CreateDirectory(folder);

        var film = Path.Combine(folder, "Night Pier (2021).mkv");
        File.WriteAllBytes(film, libraryBytes);
        File.WriteAllText(Path.Combine(folder, "Night Pier (2021).en.srt"), "subtitles");

        _arr.KnownFolder = folder;

        var candidate =
            new SeedMoveCandidate
            {
                TorrentHash = Hash,
                TorrentName = Release,
                SavePath = _newTorrents,
                SourceDriveName = "H",
                TargetDriveName = "C",
                Files = [new SeedMoveFile { RelativePath = Release + "/" + Release + ".mkv", SizeBytes = FilmBytes.Length, LibraryCandidates = [film] }]
            };

        return (candidate, seed, film);
    }

    [TestMethod]
    public async Task Move_library_takes_the_title_to_the_seeds_drive_and_shares_the_torrents_file()
    {
        var (candidate, seed, film) = CopiedFilm(FilmBytes);

        var (request, why) = SeedLibraryMove.Plan(candidate, _settings);

        Assert.IsNotNull(request, why);
        Assert.AreEqual(Path.Combine(_oldMovies, "Night Pier (2021)"), request.Title.FolderPath);
        Assert.AreEqual(_newMovies, request.ToLibraryPath);

        var result = await _mover.MoveAsync(request);

        Assert.IsTrue(result.Succeeded, result.Message);
        StringAssert.Contains(result.Message, "1 of its files share the torrent's copy");

        var newFilm = Path.Combine(_newMovies, "Night Pier (2021)", "Night Pier (2021).mkv");

        Assert.AreEqual(NativeHardlinks.GetIdentity(seed)!.Value.FileIndex, NativeHardlinks.GetIdentity(newFilm)!.Value.FileIndex, "The library file is the torrent's file.");
        Assert.AreEqual("subtitles", File.ReadAllText(Path.Combine(_newMovies, "Night Pier (2021)", "Night Pier (2021).en.srt")));
        Assert.AreEqual((Path.Combine(_newMovies, "Night Pier (2021)"), _newMovies), _arr.Moves.Single());
        Assert.IsFalse(File.Exists(film));
        Assert.IsEmpty(_client.Calls, "The torrent wasn't touched.");
    }

    [TestMethod]
    public async Task Move_library_copies_a_file_still_seeding_from_the_old_drive_and_quarantines_the_old_folder()
    {
        var (candidate, seed, film) = CopiedFilm(FilmBytes);

        // Like a later season in the same show folder, seeding from the old drive.
        var otherSeed = Path.Combine(_oldTorrents, "Night.Pier.Extras", "extras.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(otherSeed)!);
        File.WriteAllText(otherSeed, "extras seeding here");
        var extras = Path.Combine(Path.GetDirectoryName(film)!, "extras.mkv");
        Assert.IsNull(NativeHardlinks.CreateHardlink(otherSeed, extras));

        var (request, _) = SeedLibraryMove.Plan(candidate, _settings);
        var result = await _mover.MoveAsync(request!);

        Assert.IsTrue(result.Succeeded, result.Message);
        StringAssert.Contains(result.Message, "1 file(s) still seed from the old drive");
        StringAssert.Contains(result.Message, "Quarantine");

        Assert.AreEqual("extras seeding here", File.ReadAllText(Path.Combine(_newMovies, "Night Pier (2021)", "extras.mkv")), "Copied to the new folder.");
        Assert.AreEqual("extras seeding here", File.ReadAllText(otherSeed), "The other torrent still has its file.");
        Assert.IsTrue(File.Exists(Path.Combine(_quarantine, "Night Pier (2021)", "Night Pier (2021).mkv")), "The old folder is in Quarantine.");
        Assert.HasCount(1, _arr.Rescans);
    }

    [TestMethod]
    public async Task Move_library_copies_a_file_that_isnt_byte_for_byte_the_torrents()
    {
        var different = (byte[])FilmBytes.Clone();
        different[^1] ^= 0xFF;

        var (candidate, seed, _) = CopiedFilm(different);

        var (request, _) = SeedLibraryMove.Plan(candidate, _settings);
        var result = await _mover.MoveAsync(request!);

        Assert.IsTrue(result.Succeeded, result.Message);

        var newFilm = Path.Combine(_newMovies, "Night Pier (2021)", "Night Pier (2021).mkv");

        Assert.AreNotEqual(NativeHardlinks.GetIdentity(seed)!.Value.FileIndex, NativeHardlinks.GetIdentity(newFilm)!.Value.FileIndex);
        CollectionAssert.AreEqual(different, File.ReadAllBytes(newFilm), "Its own bytes were copied.");
    }

    [TestMethod]
    public void A_drive_that_holds_hardlinks_has_nothing_against_it()
    {
        // The tests' own drive links fine (they make hardlinks above), so it can hold them.
        Assert.IsNull(NativeHardlinks.WhyNoHardlinks(Folder));
        Assert.IsNull(NativeHardlinks.WhyNoHardlinks(string.Empty), "Can't be told: nothing is blocked.");
    }

    [TestMethod]
    public void Only_a_seeding_movie_or_show_can_move_with_its_torrent()
    {
        Assert.IsTrue(new StorageTitle { Kind = StorageKinds.Movies, SeedingBytes = 5 }.CanMoveWithTorrents);
        Assert.IsFalse(new StorageTitle { Kind = StorageKinds.Movies, SeedingBytes = 0 }.CanMoveWithTorrents, "Not seeding: a normal move.");
        Assert.IsFalse(new StorageTitle { Kind = StorageKinds.Music, SeedingBytes = 5 }.CanMoveWithTorrents);
    }
}
