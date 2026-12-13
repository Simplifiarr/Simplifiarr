using System.Security.Cryptography;
using System.Text;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

/// <summary>
/// Writes real single-file .torrent files, with real piece hashes, for
/// files made up by a test.
/// </summary>
internal static class TestTorrent
{
    private const int PieceLength = 16384;

    public static byte[] For(byte[] content, string name, string tracker)
    {
        var pieces = new MemoryStream();

        for (var offset = 0; offset < content.Length; offset += PieceLength)
        {
            pieces.Write(
                SHA1.HashData(
                    content.AsSpan(offset, Math.Min(PieceLength, content.Length - offset))));
        }

        var torrent = new MemoryStream();

        void Text(string value) =>
            torrent.Write(Encoding.UTF8.GetBytes(value));

        void Word(string value) =>
            Text($"{Encoding.UTF8.GetByteCount(value)}:{value}");

        Text("d");
        Word("announce");
        Word(tracker);
        Word("info");
        Text("d");
        Word("length");
        Text($"i{content.Length}e");
        Word("name");
        Word(name);
        Word("piece length");
        Text($"i{PieceLength}e");
        Word("pieces");
        Text($"{pieces.Length}:");
        torrent.Write(pieces.ToArray());
        Text("ee");

        return torrent.ToArray();
    }

    /// <summary>A multi-file .torrent: each file's folders and name, and its bytes.</summary>
    public static byte[] ForFiles(string name, string tracker, params (string[] Path, byte[] Content)[] files)
    {
        var stream = files.SelectMany(file => file.Content).ToArray();
        var pieces = new MemoryStream();

        for (var offset = 0; offset < stream.Length; offset += PieceLength)
        {
            pieces.Write(SHA1.HashData(stream.AsSpan(offset, Math.Min(PieceLength, stream.Length - offset))));
        }

        var torrent = new MemoryStream();

        void Text(string value) =>
            torrent.Write(Encoding.UTF8.GetBytes(value));

        void Word(string value) =>
            Text($"{Encoding.UTF8.GetByteCount(value)}:{value}");

        Text("d");
        Word("announce");
        Word(tracker);
        Word("info");
        Text("d");
        Word("files");
        Text("l");

        foreach (var (path, content) in files)
        {
            Text("d");
            Word("length");
            Text($"i{content.Length}e");
            Word("path");
            Text("l");

            foreach (var part in path)
            {
                Word(part);
            }

            Text("e");
            Text("e");
        }

        Text("e");
        Word("name");
        Word(name);
        Word("piece length");
        Text($"i{PieceLength}e");
        Word("pieces");
        Text($"{pieces.Length}:");
        torrent.Write(pieces.ToArray());
        Text("ee");

        return torrent.ToArray();
    }
}

/// <summary>
/// A stand-in torrent client, behaving the way qBittorrent 5 does. Any new
/// client must do what this does.
/// </summary>
internal sealed class FakeTorrentClient : ITorrentClient
{
    public string Name => "Test client";

    public TorrentClientCapabilities Capabilities { get; set; } =
        new() { CanExportTorrentFiles = true, CanAddTorrents = true, CanRelocate = true, RelocateKeepsExistingFiles = true, HasCategories = true };

    public Task<string?> TestConnectionAsync(string url, string username, string password) =>
        Task.FromResult<string?>(IsReachable ? null : "Not reachable.");

    public List<TorrentRecord> Torrents { get; } = [];

    public bool IsReachable { get; set; } = true;

    /// <summary>Folder each added torrent was pointed at.</summary>
    public List<string> AddedTo { get; } = [];

    public Task<List<TorrentRecord>> GetTorrentsAsync() =>
        Task.FromResult(IsReachable ? Torrents.ToList() : []);

    public Task<List<TorrentRecord>?> TryGetTorrentsAsync() =>
        Task.FromResult(IsReachable ? Torrents.ToList() : null);

    public Task<byte[]?> GetTorrentExportBytesAsync(string torrentHash) =>
        Task.FromResult<byte[]?>(null);

    public List<(string SavePath, string Tag, byte[] Bytes)> Downloads { get; } = [];

    public List<(string SavePath, string Tag, string Magnet)> MagnetDownloads { get; } = [];

    public List<(string Hash, bool DeleteFiles)> Removed { get; } = [];

    public Task<string?> AddTagAsync(string torrentHash, string tag)
    {
        var torrent = Torrents.FirstOrDefault(entry => string.Equals(entry.TorrentHash, torrentHash, StringComparison.OrdinalIgnoreCase));

        if (torrent is not null)
        {
            torrent.Tags = string.IsNullOrEmpty(torrent.Tags) ? tag : $"{torrent.Tags}, {tag}";
        }

        return Task.FromResult<string?>(null);
    }

    public Task<string?> RemoveTorrentAsync(string torrentHash, bool deleteFiles)
    {
        Removed.Add((torrentHash, deleteFiles));
        Torrents.RemoveAll(torrent => string.Equals(torrent.TorrentHash, torrentHash, StringComparison.OrdinalIgnoreCase));

        return Task.FromResult<string?>(null);
    }

    public Task<TorrentAddResult> DownloadMagnetAsync(string magnet, string savePath, string tag)
    {
        MagnetDownloads.Add((savePath, tag, magnet));

        return Task.FromResult(new TorrentAddResult { Success = true });
    }

    public Task<TorrentAddResult> DownloadTorrentAsync(byte[] torrentBytes, string savePath, string tag)
    {
        Downloads.Add((savePath, tag, torrentBytes));

        return Task.FromResult(new TorrentAddResult { Success = true });
    }

    /// <summary>Called with each torrent added, as the client would list it while checking it.</summary>
    public Action<byte[]>? OnAdded { get; set; }

    public Task<TorrentAddResult> AddTorrentAsync(byte[] torrentBytes, string savePath)
    {
        AddedTo.Add(savePath);
        OnAdded?.Invoke(torrentBytes);

        return Task.FromResult(new TorrentAddResult { Success = true });
    }

    // ---- Changing torrents, behaving the way qBittorrent 5 does.

    /// <summary>Each torrent's files, and the bytes a recheck expects.</summary>
    public Dictionary<string, List<(TorrentContentFile File, byte[] Content)>> Files { get; } = [];

    /// <summary>Every change asked for, in order, e.g. "stop", "setLocation X".</summary>
    public List<string> Calls { get; } = [];

    public Task<List<TorrentContentFile>?> GetTorrentFilesAsync(string torrentHash) =>
        Task.FromResult<List<TorrentContentFile>?>(
            Files.TryGetValue(torrentHash, out var files) ? files.Select(file => file.File).ToList() : []);

    public Task<string?> StopTorrentAsync(string torrentHash)
    {
        Calls.Add("stop");
        Set(Torrent(torrentHash), "stoppedUP");

        return Task.FromResult<string?>(null);
    }

    public Task<string?> StartTorrentAsync(string torrentHash)
    {
        Calls.Add("start");
        Set(Torrent(torrentHash), "uploading");

        return Task.FromResult<string?>(null);
    }

    // Files already at the new location are kept and the old ones left
    // where they are; anything missing there is moved. Progress then reads
    // 0 until a recheck.
    public Task<string?> SetLocationAsync(string torrentHash, string location)
    {
        Calls.Add($"setLocation {location}");

        var torrent = Torrent(torrentHash);

        foreach (var (file, _) in Files[torrentHash])
        {
            var from = Path.Combine(torrent.SavePath, file.RelativePath);
            var to = Path.Combine(location, file.RelativePath);

            if (!File.Exists(to) && File.Exists(from))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(from, to);
            }
        }

        torrent.SavePath = location;
        torrent.Progress = 0;
        Set(torrent, "stoppedDL");

        return Task.FromResult<string?>(null);
    }

    /// <summary>Like "Append .!qB extension to incomplete files": a file that fails a check is renamed.</summary>
    public bool RenameIncomplete { get; set; }

    /// <summary>The next check is stopped before it reads anything, as if stopped by hand.</summary>
    public bool StopNextCheck { get; set; }

    public Task<string?> RecheckTorrentAsync(string torrentHash)
    {
        Calls.Add("recheck");

        var torrent = Torrent(torrentHash);
        var stopped = StopNextCheck;
        StopNextCheck = false;

        var files = Files[torrentHash];

        for (var index = 0; index < files.Count; index++)
        {
            var (file, content) = files[index];
            var path = Path.Combine(torrent.SavePath, file.RelativePath);
            var passed = !stopped && File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(content);

            if (!passed && RenameIncomplete && File.Exists(path))
            {
                File.Move(path, path + ".!qB");
            }

            files[index] = (file with { Progress = passed ? 1 : 0 }, content);
        }

        var complete = files.All(file => file.File.Progress >= 1);

        torrent.Progress = complete ? 1 : 0;
        Set(torrent, complete ? "stoppedUP" : "stoppedDL");

        return Task.FromResult<string?>(null);
    }

    private TorrentRecord Torrent(string hash) =>
        Torrents.Single(torrent => torrent.TorrentHash == hash);

    private static void Set(TorrentRecord torrent, string state)
    {
        torrent.State = state;
        torrent.Status = QbittorrentClient.MapState(state);
    }
}

[TestClass]
public class CrossSeedTests : TempFolderTest
{
    private const string FirstTracker = "https://tracker.first.test/announce";
    private const string SecondTracker = "https://announce.second.test/announce";

    private FakeTorrentClient _qbittorrent = default!;
    private FakeProwlarr _prowlarr = default!;
    private MediaCatalogService _catalog = default!;
    private TorrentReconstructionService _reconstruction = default!;
    private CrossSeedScanService _crossSeed = default!;
    private string _storage = default!;

    [TestInitialize]
    public void Build()
    {
        _qbittorrent = new FakeTorrentClient();
        _prowlarr = new FakeProwlarr();
        _catalog = new MediaCatalogService();

        var verification = new TorrentPieceVerificationService();

        _reconstruction =
            new TorrentReconstructionService(verification, new HardlinkService());

        _storage = new SimplifiarrSettings().CrossSeedTorrentStoragePath;

        _crossSeed =
            new CrossSeedScanService(
                _qbittorrent,
                _prowlarr,
                new ReleaseParser(),
                new FileScannerService(),
                _catalog,
                new WholeTorrentCandidateService(verification, _reconstruction),
                new OneDriveSettings(new DriveProfile { Name = "Test Drive" }))
            {
                CheckingPoll = TimeSpan.Zero
            };
    }

    private static byte[] Bytes(int seed, int length = 40000)
    {
        var bytes = new byte[length];

        new Random(seed).NextBytes(bytes);

        return bytes;
    }

    /// <summary>A file on disk that qBittorrent is seeding.</summary>
    private TorrentRecord Seeding(string fileName, byte[] content, string tracker = FirstTracker)
    {
        var path = Path.Combine(Folder, "downloads", fileName);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);

        var torrent =
            new TorrentRecord
            {
                TorrentHash = Guid.NewGuid().ToString("N"),
                Name = fileName,
                ContentPath = path,
                State = "uploading",
                Status = TorrentStatus.Seeding,
                SizeBytes = content.Length,
                Tracker = tracker
            };

        _qbittorrent.Torrents.Add(torrent);

        return torrent;
    }

    /// <summary>A release on an indexer; returns its .torrent.</summary>
    private byte[] OnIndexer(string name, byte[] content, string tracker = SecondTracker)
    {
        var torrent = TestTorrent.For(content, name, tracker);
        var url = "http://indexer.test/" + Guid.NewGuid().ToString("N");

        _prowlarr.Torrents[url] = torrent;

        _prowlarr.EveryQuery.Add(
            new ProwlarrSearchResult
            {
                Title = name,
                Indexer = "Test indexer",
                SizeBytes = content.Length,
                DownloadUrl = url
            });

        return torrent;
    }

    [TestMethod]
    public async Task The_same_file_under_another_name_on_another_tracker_is_a_match()
    {
        var content = Bytes(1);

        Seeding("Alien.1979.1080p.BluRay.x264-GROUP.mkv", content);
        OnIndexer("Alien (1979) 1080p.mkv", content);

        await _crossSeed.ScanAsync();

        Assert.IsTrue(_crossSeed.LastSucceeded, _crossSeed.LastMessage);

        var match = _crossSeed.Matches.Single();

        Assert.IsFalse(match.IsAlreadySeededOnSameTracker);
        Assert.HasCount(1, match.SeedingTorrents);
        Assert.IsFalse(_crossSeed.IsScanning);
        Assert.IsNull(_crossSeed.Progress);
    }

    [TestMethod]
    public async Task A_file_of_the_same_size_but_different_contents_is_not_a_match()
    {
        Seeding("Alien.1979.1080p.BluRay.x264-GROUP.mkv", Bytes(1));
        OnIndexer("Alien (1979) 1080p.mkv", Bytes(2));

        await _crossSeed.ScanAsync();

        Assert.IsTrue(_crossSeed.LastSucceeded, _crossSeed.LastMessage);
        Assert.IsEmpty(_crossSeed.Matches);
    }

    [TestMethod]
    public async Task A_torrent_already_in_qBittorrent_is_left_out()
    {
        var content = Bytes(1);
        var seeding = Seeding("Alien.1979.1080p.BluRay.x264-GROUP.mkv", content);
        var torrent = OnIndexer("Alien (1979) 1080p.mkv", content);

        seeding.InfoHashV1 = BencodeTorrentReader.TryParse(torrent)!.InfoHashHex!;

        await _crossSeed.ScanAsync();

        Assert.IsEmpty(_crossSeed.Matches);
        Assert.HasCount(1, _crossSeed.AlreadyInClient);
    }

    [TestMethod]
    public async Task A_match_on_a_tracker_already_seeded_to_is_marked_and_not_offered_as_new()
    {
        var content = Bytes(1);

        Seeding("Alien.1979.1080p.BluRay.x264-GROUP.mkv", content, "https://tracker.second.test/announce");
        OnIndexer("Alien (1979) 1080p.mkv", content, SecondTracker);

        await _crossSeed.ScanAsync();

        Assert.IsTrue(_crossSeed.Matches.Single().IsAlreadySeededOnSameTracker);
    }

    [TestMethod]
    public async Task Adding_a_match_hardlinks_the_file_under_the_new_name_and_hands_it_to_qBittorrent()
    {
        var content = Bytes(1);
        var seeding = Seeding("Alien.1979.1080p.BluRay.x264-GROUP.mkv", content);

        OnIndexer("Alien (1979) 1080p.mkv", content);

        await _crossSeed.ScanAsync();

        var summary = await _crossSeed.AddAsync(_crossSeed.Matches);

        Assert.AreEqual((1, 0, 1, 0), (summary.Linked, summary.FailedToLink, summary.AddedToClient, summary.FailedToAddToClient));
        Assert.IsEmpty(summary.Problems);
        Assert.IsEmpty(_crossSeed.Matches);
        Assert.HasCount(1, _qbittorrent.AddedTo);

        var linked =
            Directory
                .EnumerateFiles(_storage, "Alien (1979) 1080p.mkv", SearchOption.AllDirectories)
                .Single();

        CollectionAssert.AreEqual(content, File.ReadAllBytes(linked));

        // A hardlink, not a copy: both names are the one file.
        Assert.AreEqual(2, await new HardlinkService().GetHardlinkCountAsync(seeding.ContentPath));

        // The original is untouched.
        CollectionAssert.AreEqual(content, File.ReadAllBytes(seeding.ContentPath));
    }

    [TestMethod]
    public async Task One_chosen_torrent_is_searched_alone_and_earlier_matches_stay()
    {
        var first = Bytes(1);
        var second = Bytes(2, 41000);

        var night = Seeding("Night.Shift.2021.1080p.WEB-DL-GROUP.mkv", first);
        var harbour = Seeding("Harbour.2019.720p.WEB-GROUP.mkv", second);

        OnIndexer("Night Shift (2021) 1080p.mkv", first);

        await _crossSeed.ScanAsync(night.TorrentHash);

        Assert.IsTrue(_crossSeed.LastSucceeded, _crossSeed.LastMessage);
        Assert.AreEqual(1, _prowlarr.Searches, "Only the chosen torrent is searched for.");
        Assert.HasCount(1, _crossSeed.Matches);

        OnIndexer("Harbour (2019) 720p.mkv", second);

        await _crossSeed.ScanAsync(harbour.TorrentHash);

        Assert.HasCount(2, _crossSeed.Matches, "The first search's match is kept.");

        // Searching the first one again doesn't list its match twice.
        await _crossSeed.ScanAsync(night.TorrentHash);

        Assert.HasCount(2, _crossSeed.Matches);
    }

    [TestMethod]
    public async Task A_library_folder_not_in_qBittorrent_can_be_searched_and_added()
    {
        var content = Bytes(3);
        var album = Path.Combine(Folder, "Music", "Low Tide", "Harbour Lights (2019)");
        Directory.CreateDirectory(album);
        var track = Path.Combine(album, "01 Pier.flac");
        File.WriteAllBytes(track, content);

        OnIndexer("Low Tide - Pier.flac", content);

        await _crossSeed.ScanFolderAsync(album, "Low Tide - Harbour Lights");

        Assert.IsTrue(_crossSeed.LastSucceeded, _crossSeed.LastMessage);
        Assert.AreEqual("Low Tide - Harbour Lights", _prowlarr.Asked[0].Query);

        var summary = await _crossSeed.AddAsync(_crossSeed.Matches);

        Assert.AreEqual(1, summary.AddedToClient, string.Join("; ", summary.Problems));
        Assert.AreEqual(2, await new HardlinkService().GetHardlinkCountAsync(track), "The library file is linked, not copied.");
    }

    [TestMethod]
    public async Task A_search_that_finds_nothing_the_right_size_says_so()
    {
        var album = Path.Combine(Folder, "Music", "Low Tide", "Harbour Lights (2019)");
        Directory.CreateDirectory(album);
        File.WriteAllBytes(Path.Combine(album, "01 Pier.flac"), Bytes(4));

        OnIndexer("Low Tide - Harbour Lights (2019) [FLAC]", Bytes(5, 90000));

        await _crossSeed.ScanFolderAsync(album, "Low Tide - Harbour Lights");

        StringAssert.Contains(_crossSeed.LastMessage, "1 result(s)");
        StringAssert.Contains(_crossSeed.LastMessage, "none the size of your files");
    }

    [TestMethod]
    public async Task A_release_the_right_size_but_not_yours_is_shown_with_why()
    {
        var album = Path.Combine(Folder, "TV", "Night Shift");
        Directory.CreateDirectory(album);
        File.WriteAllBytes(Path.Combine(album, "Night.Shift.S01E01.mkv"), Bytes(6, 40000));

        // Another group's copy: the same episode, a few bytes longer.
        OnIndexer("Night.Shift.S01E01.1080p.WEB-OTHER.mkv", Bytes(7, 40100));

        await _crossSeed.ScanFolderAsync(album, "Night Shift S01");

        var miss = _crossSeed.NearMisses.Single();

        Assert.AreEqual("Night.Shift.S01E01.1080p.WEB-OTHER.mkv", miss.Title);
        StringAssert.Contains(miss.Why, "Another release of the same thing");
        StringAssert.Contains(_crossSeed.LastMessage, "see why below");
    }

    [TestMethod]
    public void Why_a_release_isnt_yours_tells_a_re_tag_from_another_release_from_missing_files()
    {
        static TorrentMetadata Torrent(params int[] sizes) =>
            new() { Files = sizes.Select((size, index) => new TorrentFileEntry { PathSegments = ["Pier", $"0{index + 1} Track.flac"], LengthBytes = size }).ToList() };

        StringAssert.Contains(CrossSeedScanService.WhyNotYours(Torrent(1000, 2000), [1000, 2000], null), "exactly the size of yours, but the contents differ");
        StringAssert.Contains(CrossSeedScanService.WhyNotYours(Torrent(1003, 2004), [1000, 2000], null), "Another release");
        StringAssert.Contains(CrossSeedScanService.WhyNotYours(Torrent(1000, 9000), [1000, 2000], null), "1 doesn't match any of yours by size (02 Track.flac)");
    }

    [TestMethod]
    public void Why_nothing_was_found_is_put_plainly()
    {
        Assert.AreEqual("The trackers had nothing for \"Pier\".", CrossSeedScanService.NothingFound(new(["Pier"], 0, 0, 3, false), 1));
        StringAssert.Contains(CrossSeedScanService.NothingFound(new(["Pier"], 4, 2, 3, false), 1), "2 of 4 result(s)");
        StringAssert.Contains(CrossSeedScanService.NothingFound(new([], 0, 0, 3, true), 1), "carries this kind");
    }

    [TestMethod]
    public async Task A_library_folder_needs_something_to_search_for()
    {
        var album = Path.Combine(Folder, "Music", "Low Tide");
        Directory.CreateDirectory(album);

        await _crossSeed.ScanFolderAsync(album, "  ");

        Assert.IsFalse(_crossSeed.LastSucceeded);
        Assert.AreEqual(0, _prowlarr.Searches);
    }

    [TestMethod]
    public void Library_folders_are_searched_for_by_artist_and_album_or_show_and_season()
    {
        var root = Path.Combine(Folder, "Library");

        Assert.AreEqual("Low Tide - Harbour Lights (2019)", CrossSeedScanService.SearchName(new(Path.Combine(root, "Low Tide", "Harbour Lights (2019)"), root)));
        Assert.AreEqual("Night Shift S02", CrossSeedScanService.SearchName(new(Path.Combine(root, "Night Shift", "Season 2"), root)));
        Assert.AreEqual("Harbour (2019)", CrossSeedScanService.SearchName(new(Path.Combine(root, "Harbour (2019)"), root)));
    }

    [TestMethod]
    public void Every_library_folder_one_or_two_levels_down_can_be_found()
    {
        var music = Path.Combine(Folder, "Music");
        Directory.CreateDirectory(Path.Combine(music, "Low Tide", "Harbour Lights (2019)", "CD 01"));

        var settings = new SimplifiarrSettings();
        settings.DriveProfiles.Clear();
        settings.DriveProfiles.Add(new DriveProfile { MusicLibraryPath = music });

        var folders = CrossSeedScanService.LibraryFolders(settings).Select(folder => folder.Relative).ToList();

        CollectionAssert.AreEquivalent(new[] { "Low Tide", Path.Combine("Low Tide", "Harbour Lights (2019)") }, folders);
    }

    [TestMethod]
    public async Task A_chosen_torrent_that_has_gone_says_so()
    {
        await _crossSeed.ScanAsync("not-a-hash");

        Assert.IsFalse(_crossSeed.LastSucceeded);
        StringAssert.Contains(_crossSeed.LastMessage, "no longer in");
        Assert.AreEqual(0, _prowlarr.Searches);
    }

    [TestMethod]
    public async Task When_qBittorrent_cannot_be_reached_nothing_is_searched()
    {
        _qbittorrent.IsReachable = false;

        await _crossSeed.ScanAsync();

        Assert.IsFalse(_crossSeed.LastSucceeded);
        Assert.IsFalse(_crossSeed.IsScanning);
        Assert.AreEqual(0, _prowlarr.Searches);
    }

    [TestMethod]
    public async Task The_rebuilder_links_every_file_of_a_big_torrent_even_under_a_folder_ending_in_a_space()
    {
        const int Piece = 16384;

        var lodge = Bytes(21, 5 * Piece);
        var hollow = Bytes(22, 40 * Piece);

        // The same film twice, the first under a folder with a trailing space.
        var metadata =
            BencodeTorrentReader.TryParse(
                TestTorrent.ForFiles(
                    "Winter Films 2026",
                    FirstTracker,
                    (["Snow Lodge (2026) ", "Snow.Lodge.2026.mkv"], lodge),
                    (["Snow Lodge (2026)", "Snow.Lodge.2026.mkv"], lodge),
                    (["Pine Hollow (2026)", "Pine.Hollow.2026.mkv"], hollow)))!;

        string Library(string relative, byte[] content)
        {
            var path = Path.Combine(Folder, "movies", relative);

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, content);

            return path;
        }

        var lodgeFile = Library(@"Snow Lodge (2026)\Snow Lodge (2026).mkv", lodge);
        var hollowFile = Library(@"Pine Hollow (2026)\Pine Hollow (2026).mkv", hollow);

        // Same size, one piece near the end wrong: only the spread can tell.
        var nearly = (byte[])hollow.Clone();
        nearly[^100] ^= 0xFF;
        var wrongFile = Library(@"Other (2026)\Other (2026).mkv", nearly);

        var assets =
            new[] { wrongFile, lodgeFile, hollowFile }
                .Select(path => new MediaAsset
                {
                    Title = Path.GetFileNameWithoutExtension(path),
                    MediaType = MediaType.Movie,
                    CanonicalPath = path,
                    FileSizeBytes = new FileInfo(path).Length
                })
                .ToList();

        var storage = Path.Combine(Folder, "rebuilt");
        var results = new List<TorrentReconstructionResult>();

        foreach (var entry in metadata.Files)
        {
            results.Add(await _reconstruction.ReconstructFileEntryFromCatalogAsync(metadata, entry, assets, storage));
        }

        Assert.IsTrue(results.All(result => result.Success), string.Join("; ", results.Select(result => result.FailureReason)));

        var lodgeLink = Path.Combine(storage, "Winter Films 2026", "Snow Lodge (2026)", "Snow.Lodge.2026.mkv");

        Assert.AreEqual(lodgeLink, results[0].TargetPath, "The trailing space is dropped, as Windows does.");
        Assert.AreEqual(lodgeLink, results[1].TargetPath, "Both entries are the one file.");
        Assert.IsTrue(await new HardlinkService().AreHardlinkedAsync(lodgeLink, lodgeFile));
        Assert.AreEqual(hollowFile, results[2].MatchedAsset!.CanonicalPath, "Not the same-size file with a wrong piece.");
    }

    [TestMethod]
    public async Task The_rebuilder_finds_a_renamed_library_file_and_links_it_under_the_torrents_name()
    {
        var content = Bytes(3);
        var libraryPath = Path.Combine(Folder, "movies", "Scream (1996)", "Scream (1996).mkv");

        Directory.CreateDirectory(Path.GetDirectoryName(libraryPath)!);
        File.WriteAllBytes(libraryPath, content);

        var wrongPath = Path.Combine(Folder, "movies", "Other (2001)", "Other (2001).mkv");

        Directory.CreateDirectory(Path.GetDirectoryName(wrongPath)!);
        File.WriteAllBytes(wrongPath, Bytes(4));

        var assets =
            new[] { wrongPath, libraryPath }
                .Select(path => new MediaAsset
                {
                    Title = Path.GetFileNameWithoutExtension(path),
                    MediaType = MediaType.Movie,
                    CanonicalPath = path,
                    FileSizeBytes = content.Length
                })
                .ToList();

        var metadata =
            BencodeTorrentReader.TryParse(
                TestTorrent.For(content, "Scream.1996.1080p.BluRay.x264-GROUP.mkv", FirstTracker))!;

        var result =
            await _reconstruction.ReconstructFromCatalogAsync(metadata, assets, _storage);

        Assert.IsTrue(result.Success, result.FailureReason);
        Assert.AreEqual(libraryPath, result.MatchedAsset!.CanonicalPath);
        Assert.AreEqual("Scream.1996.1080p.BluRay.x264-GROUP.mkv", Path.GetFileName(result.TargetPath));
        CollectionAssert.AreEqual(content, File.ReadAllBytes(result.TargetPath!));
        CollectionAssert.AreEqual(content, File.ReadAllBytes(libraryPath));
    }

    // A library of films and TV for the whole-library search, with its own service.
    private (CrossSeedScanService CrossSeed, FakeRadarr Radarr, FakeSonarr Sonarr, string Movies, string Tv) Library(string? data = null)
    {
        var movies = Path.Combine(Folder, "Movies");
        var tv = Path.Combine(Folder, "TV");
        Directory.CreateDirectory(movies);
        Directory.CreateDirectory(tv);

        var profile = new DriveProfile { Name = "Test Drive", MovieLibraryPath = movies, TvLibraryPath = tv };
        var settings = new OneDriveSettings(profile);
        settings.Settings.DriveProfiles.Clear();
        settings.Settings.DriveProfiles.Add(profile);

        var radarr = new FakeRadarr();
        var sonarr = new FakeSonarr();

        var crossSeed =
            new CrossSeedScanService(
                _qbittorrent, _prowlarr, new ReleaseParser(), new FileScannerService(), _catalog,
                new WholeTorrentCandidateService(new TorrentPieceVerificationService(), _reconstruction), settings,
                data, sonarr, radarr)
            {
                SearchPause = TimeSpan.Zero,
                ManualSearchPause = TimeSpan.Zero,
                RetryPause = TimeSpan.Zero,
                CheckingPoll = TimeSpan.Zero
            };

        return (crossSeed, radarr, sonarr, movies, tv);
    }

    private static string Put(string folder, string name, byte[] content)
    {
        Directory.CreateDirectory(folder);

        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, content);

        return path;
    }

    [TestMethod]
    public async Task The_whole_library_is_searched_films_first_then_each_tv_season()
    {
        var (crossSeed, _, _, movies, tv) = Library();
        var film = Bytes(11, 41000);

        Put(Path.Combine(movies, "Harbour (2019)"), "Harbour (2019).mkv", film);
        Put(Path.Combine(tv, "Night Shift", "Season 01"), "Night Shift S01E01.mkv", Bytes(12, 42000));
        Put(Path.Combine(tv, "Night Shift", "Season 02"), "Night Shift S02E01.mkv", Bytes(13, 43000));
        Put(Path.Combine(tv, "Gulls"), "Gulls.mkv", Bytes(14, 44000));

        OnIndexer("Harbour.2019.1080p.WEB-OTHER.mkv", film);

        await crossSeed.StartLibraryScanAsync(new LibraryScanChoice(true, true));

        var status = crossSeed.LibraryScan!;

        Assert.AreEqual(LibraryScanState.Finished, status.State, crossSeed.LastMessage);
        Assert.AreEqual(4, status.Searched);
        Assert.AreEqual(1, status.Found);
        Assert.HasCount(1, crossSeed.Matches);

        var first = _prowlarr.Asked.Select(asked => asked.Query).Distinct().ToList();

        Assert.AreEqual("Harbour 2019", first[0], "Films come first.");
        CollectionAssert.IsSubsetOf(new[] { "Night Shift S01", "Night Shift S02", "Gulls" }, first, "Each season on its own; a show without season folders as one.");
        StringAssert.Contains(crossSeed.LastMessage, "4 searched");
    }

    [TestMethod]
    public async Task One_show_searches_only_its_seasons()
    {
        var (crossSeed, _, _, _, tv) = Library();

        Put(Path.Combine(tv, "Night Shift", "Season 01"), "Night Shift S01E01.mkv", Bytes(12));
        Put(Path.Combine(tv, "Gulls", "Season 01"), "Gulls S01E01.mkv", Bytes(14));

        await crossSeed.StartLibraryScanAsync(new LibraryScanChoice(false, false, Path.Combine(tv, "Night Shift")));

        Assert.AreEqual(1, crossSeed.LibraryScan!.Total);
        Assert.IsTrue(_prowlarr.Asked.All(asked => asked.Query.StartsWith("Night Shift", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task The_release_name_from_Radarr_and_Sonarr_is_searched_for()
    {
        var (crossSeed, radarr, sonarr, movies, tv) = Library();

        Put(Path.Combine(movies, "Harbour Lights"), "Harbour Lights.mkv", Bytes(11));
        Put(Path.Combine(tv, "Night Shift", "Season 01"), "Night Shift S01E01.mkv", Bytes(12));

        radarr.Grabs.Add(new ArrGrab(Path.Combine(movies, "Harbour Lights"), null, "Harbour.Lights.2019.1080p.BluRay.x264-GROUP", null, "Test indexer", DateTime.UtcNow));
        sonarr.Grabs.Add(new ArrGrab(Path.Combine(tv, "Night Shift"), 1, "Night.Shift.S01E02.1080p.WEB-GROUP", null, "Test indexer", DateTime.UtcNow));
        sonarr.Grabs.Add(new ArrGrab(Path.Combine(tv, "Night Shift"), 1, "Night.Shift.S01.1080p.WEB-GROUP", null, "Test indexer", DateTime.UtcNow.AddDays(-1)));

        await crossSeed.StartLibraryScanAsync(new LibraryScanChoice(true, true));

        var asked = _prowlarr.Asked.Select(asked => asked.Query).ToList();

        CollectionAssert.Contains(asked, "Harbour Lights 2019", "The year from Radarr, which the folder hasn't got.");
        CollectionAssert.Contains(asked, "Harbour Lights 2019 1080p BluRay x264-GROUP");
        CollectionAssert.Contains(asked, "Night Shift S01 1080p WEB-GROUP", "The season pack's name, not an episode's.");
        Assert.IsFalse(asked.Any(query => query.Contains("S01E02", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Folders_already_seeding_or_searched_lately_are_skipped()
    {
        var (crossSeed, radarr, _, movies, _) = Library();

        Put(Path.Combine(movies, "Harbour (2019)"), "Harbour (2019).mkv", Bytes(11));
        Put(Path.Combine(movies, "Pier (2020)"), "Pier (2020).mkv", Bytes(12));

        var seeding = Seeding("Pier.2020.1080p.WEB-GROUP.mkv", Bytes(12));
        radarr.Grabs.Add(new ArrGrab(Path.Combine(movies, "Pier (2020)"), null, "Pier.2020.1080p.WEB-GROUP", seeding.TorrentHash.ToUpperInvariant(), "Test indexer", DateTime.UtcNow));

        await crossSeed.StartLibraryScanAsync(new LibraryScanChoice(true, false));

        var first = crossSeed.LibraryScan!;

        Assert.AreEqual(1, first.Searched);
        Assert.AreEqual(1, first.Covered, "Radarr fetched it as a torrent that's still seeding.");

        var asked = _prowlarr.Searches;

        await crossSeed.StartLibraryScanAsync(new LibraryScanChoice(true, false));

        Assert.AreEqual(1, crossSeed.LibraryScan!.Recent);
        Assert.AreEqual(asked, _prowlarr.Searches, "Nothing is asked again so soon.");
    }

    [TestMethod]
    public async Task A_whole_library_search_pauses_when_trackers_refuse_and_carries_on_after_a_restart()
    {
        var data = Path.Combine(Folder, "data");
        var (crossSeed, _, _, movies, _) = Library(data);

        foreach (var number in Enumerable.Range(1, 3))
        {
            Put(Path.Combine(movies, $"Harbour {number} ({2000 + number})"), "film.mkv", Bytes(number));
        }

        _prowlarr.Failing = true;

        await crossSeed.StartLibraryScanAsync(new LibraryScanChoice(true, false));

        var paused = crossSeed.LibraryScan!;

        Assert.AreEqual(LibraryScanState.Paused, paused.State);
        Assert.AreEqual(0, paused.Done, "A folder whose search failed isn't passed over.");
        StringAssert.Contains(paused.Note, "stopped answering");
        Assert.IsNotNull(paused.ResumeAfterUtc, "It may carry on by itself later.");

        // A restart: a new service reads where it got to.
        _prowlarr.Failing = false;
        var (again, _, _, _, _) = Library(data);

        Assert.AreEqual(LibraryScanState.Paused, again.LibraryScan!.State);
        Assert.AreEqual(3, again.LibraryScan.Total);

        await again.ResumeLibraryScanAsync();

        Assert.AreEqual(LibraryScanState.Finished, again.LibraryScan!.State);
        Assert.AreEqual(3, again.LibraryScan.Searched);

        again.ForgetLibraryScan();

        Assert.IsNull(again.LibraryScan);
        Assert.IsNull(Library(data).CrossSeed.LibraryScan, "Forgotten for good.");
    }

    [TestMethod]
    public void Arr_history_gives_each_titles_release_names()
    {
        const string json = """
            {"page":1,"pageSize":1000,"totalRecords":3,"records":[
              {"eventType":"grabbed","sourceTitle":"Harbour.Lights.2019.1080p.BluRay.x264-GROUP","downloadId":"ABC123","date":"2026-01-02T03:04:05Z","data":{"indexer":"Test indexer"},"movie":{"path":"M:\\Movies\\Harbour Lights"}},
              {"eventType":"episodeFileRenamed","sourceTitle":"Season 01\\Night.Shift.S01E01.1080p.WEB-GROUP.mkv","date":"2026-01-02T03:04:05Z","data":{},"series":{"path":"M:\\TV\\Night Shift"},"episode":{"seasonNumber":1}},
              {"eventType":"downloadFailed","sourceTitle":"Gulls.2020","date":"2026-01-02T03:04:05Z","data":{},"movie":{"path":"M:\\Movies\\Gulls"}}
            ]}
            """;

        var (grabs, records) = ArrHistory.Parse(json);

        Assert.AreEqual(3, records);
        Assert.HasCount(2, grabs, "A failed download isn't a release you have.");
        Assert.AreEqual("Harbour.Lights.2019.1080p.BluRay.x264-GROUP", grabs[0].ReleaseName);
        Assert.AreEqual("ABC123", grabs[0].TorrentHash);
        Assert.AreEqual(@"M:\Movies\Harbour Lights", grabs[0].Folder);
        Assert.AreEqual("Night.Shift.S01E01.1080p.WEB-GROUP", grabs[1].ReleaseName, "A renamed file's old name, without its folder or extension.");
        Assert.AreEqual(1, grabs[1].Season);
    }

    private CrossSeedScanService WithData(string data) =>
        new(
            _qbittorrent,
            _prowlarr,
            new ReleaseParser(),
            new FileScannerService(),
            _catalog,
            new WholeTorrentCandidateService(new TorrentPieceVerificationService(), _reconstruction),
            new OneDriveSettings(new DriveProfile { Name = "Test Drive" }),
            data)
        {
            SearchPause = TimeSpan.Zero,
            ManualSearchPause = TimeSpan.Zero,
            CheckingPoll = TimeSpan.Zero
        };

    [TestMethod]
    public void Searches_name_the_episode_season_or_year_not_just_the_title()
    {
        var parser = new ReleaseParser();

        string[] For(string name) => CrossSeedQuery.For(parser.Parse(name), name).ToArray();

        Assert.AreEqual("Grey Tide S01E03", For("Grey.Tide.S01E03.1080p.WEB.H264-GROUP")[0]);
        Assert.AreEqual("Grey Tide S02", For("Grey Tide S02 1080p WEBRip x265-GROUP")[0]);
        Assert.AreEqual("Harbour Lights 2019", For("Harbour.Lights.2019.1080p.BluRay.x264-GROUP.mkv")[0]);

        var named = For("www.Example.org    -    Grey Tide S01E07 2160p WEB-DL-GROUP");

        Assert.AreEqual("Grey Tide S01E07 2160p WEB-DL-GROUP", named[^1], "Then the release's own name, without the site in front.");
    }

    [TestMethod]
    public async Task The_release_name_is_tried_when_the_episode_search_finds_nothing_of_its_size()
    {
        var content = Bytes(1);

        Seeding("Grey.Tide.S01E03.1080p.WEB.H264-GROUP.mkv", content);

        var torrent = TestTorrent.For(content, "Grey Tide S01E03 1080p WEB H264-GROUP.mkv", SecondTracker);

        _prowlarr.Torrents["http://indexer.test/named"] = torrent;
        _prowlarr.Releases["Grey Tide S01E03"] = [];
        _prowlarr.Releases["Grey Tide S01E03 1080p WEB H264-GROUP"] =
        [
            new ProwlarrSearchResult { Title = "Grey Tide S01E03 1080p WEB H264-GROUP", Indexer = "Test indexer", SizeBytes = content.Length, DownloadUrl = "http://indexer.test/named" }
        ];

        await _crossSeed.ScanAsync();

        CollectionAssert.AreEqual(
            new[] { "Grey Tide S01E03", "Grey Tide S01E03 1080p WEB H264-GROUP" },
            _prowlarr.Asked.Select(asked => asked.Query).ToArray());
        Assert.HasCount(1, _crossSeed.Matches);
    }

    [TestMethod]
    public async Task Only_the_chosen_trackers_are_asked()
    {
        var settings = new OneDriveSettings(new DriveProfile { Name = "Test Drive" });
        settings.Settings.CrossSeedIndexerIds = [7, 9];

        var crossSeed =
            new CrossSeedScanService(
                _qbittorrent, _prowlarr, new ReleaseParser(), new FileScannerService(), _catalog,
                new WholeTorrentCandidateService(new TorrentPieceVerificationService(), _reconstruction), settings);

        Seeding("Harbour.Lights.2019.1080p.BluRay.x264-GROUP.mkv", Bytes(1));

        await crossSeed.ScanAsync();

        CollectionAssert.AreEqual(new[] { 7, 9 }, _prowlarr.Asked[0].IndexerIds!.ToArray());
    }

    [TestMethod]
    public async Task Only_trackers_that_carry_its_kind_are_asked()
    {
        _prowlarr.Indexers.Add(new ProwlarrIndexer(1, "Films and TV", true, true) { Kinds = new HashSet<int> { 2000, 5000 } });
        _prowlarr.Indexers.Add(new ProwlarrIndexer(2, "Music", true, true) { Kinds = new HashSet<int> { 3000 } });
        _prowlarr.Indexers.Add(new ProwlarrIndexer(3, "Unknown", true, true));

        Seeding("Grey.Tide.S01E03.1080p.WEB.H264-GROUP.mkv", Bytes(1));

        await _crossSeed.ScanAsync();

        CollectionAssert.AreEqual(new[] { 1, 3 }, _prowlarr.Asked[0].IndexerIds!.ToArray(), "A show isn't asked of the music tracker; one that doesn't say is asked.");
    }

    [TestMethod]
    public async Task Nothing_is_asked_when_no_ticked_tracker_carries_its_kind_or_none_is_ticked()
    {
        _prowlarr.Indexers.Add(new ProwlarrIndexer(2, "Music", true, true) { Kinds = new HashSet<int> { 3000 } });

        Seeding("Harbour.Lights.2019.1080p.BluRay.x264-GROUP.mkv", Bytes(1));

        await _crossSeed.ScanAsync();

        Assert.IsEmpty(_prowlarr.Asked, "A film has no tracker to be asked of.");

        var settings = new OneDriveSettings(new DriveProfile { Name = "Test Drive" });
        settings.Settings.CrossSeedNoTrackers = true;
        _prowlarr.Indexers.Clear();

        var crossSeed =
            new CrossSeedScanService(
                _qbittorrent, _prowlarr, new ReleaseParser(), new FileScannerService(), _catalog,
                new WholeTorrentCandidateService(new TorrentPieceVerificationService(), _reconstruction), settings);

        await crossSeed.ScanAsync();

        Assert.IsEmpty(_prowlarr.Asked, "Every tracker unticked: none is asked.");
    }

    [TestMethod]
    public void A_torrents_kind_comes_from_its_files()
    {
        var parser = new ReleaseParser();
        var none = parser.Parse("Harbour Lights");

        CollectionAssert.AreEquivalent(new[] { CrossSeedKinds.Tv }, CrossSeedKinds.Of([("Grey.Tide.S01E03.mkv", 10)], parser.Parse("Grey.Tide.S01E03.1080p")).ToArray());
        CollectionAssert.AreEquivalent(new[] { CrossSeedKinds.Movies }, CrossSeedKinds.Of([("Harbour.Lights.2019.mkv", 10)], parser.Parse("Harbour.Lights.2019.1080p")).ToArray());
        CollectionAssert.AreEquivalent(new[] { CrossSeedKinds.Audio }, CrossSeedKinds.Of([("01 Pier.flac", 10), ("cover.jpg", 50)], none).ToArray());
        CollectionAssert.AreEquivalent(new[] { CrossSeedKinds.Audio, CrossSeedKinds.Books }, CrossSeedKinds.Of([("Low Tide.m4b", 10)], none).ToArray());
        CollectionAssert.AreEquivalent(new[] { CrossSeedKinds.Books }, CrossSeedKinds.Of([("The Quiet Pier.epub", 10)], none).ToArray());
        Assert.IsNull(CrossSeedKinds.Of([("notes.txt", 10)], none), "Nothing it knows: every tracker is asked.");
        Assert.AreEqual(5000, CrossSeedKinds.Root(5070));
        Assert.IsNull(CrossSeedKinds.Root(100123), "A tracker's own numbers aren't a kind.");
    }

    [TestMethod]
    public async Task A_torrent_with_an_extra_nfo_is_a_match_that_needs_only_that_file()
    {
        var content = Bytes(1);
        var nfo = Bytes(9, 300);

        Seeding("Harbour.Lights.2019.1080p.BluRay.x264-GROUP.mkv", content);

        var torrent =
            TestTorrent.ForFiles(
                "Harbour Lights 2019 1080p",
                SecondTracker,
                (["Harbour Lights 2019 1080p.mkv"], content),
                (["Harbour Lights 2019 1080p.nfo"], nfo));

        _prowlarr.Torrents["http://indexer.test/extra"] = torrent;
        _prowlarr.EveryQuery.Add(new ProwlarrSearchResult { Title = "Harbour Lights 2019 1080p", Indexer = "Test indexer", SizeBytes = content.Length + nfo.Length, DownloadUrl = "http://indexer.test/extra" });

        await _crossSeed.ScanAsync();

        var match = _crossSeed.Matches.Single();

        Assert.IsTrue(match.Match.IsPartialMatch);
        Assert.AreEqual(nfo.Length, match.Match.MissingBytes);

        await _crossSeed.AddAsync([match]);

        Assert.HasCount(1, _qbittorrent.AddedTo, "Added; the client downloads the .nfo once started.");
    }

    [TestMethod]
    public async Task Without_extras_allowed_a_torrent_with_a_file_you_havent_got_is_no_match()
    {
        var settings = new OneDriveSettings(new DriveProfile { Name = "Test Drive" });
        settings.Settings.CrossSeedAllowExtras = false;

        var crossSeed =
            new CrossSeedScanService(
                _qbittorrent, _prowlarr, new ReleaseParser(), new FileScannerService(), _catalog,
                new WholeTorrentCandidateService(new TorrentPieceVerificationService(), _reconstruction), settings);

        var content = Bytes(1);

        Seeding("Harbour.Lights.2019.1080p.BluRay.x264-GROUP.mkv", content);

        _prowlarr.Torrents["http://indexer.test/extra"] =
            TestTorrent.ForFiles("Harbour Lights 2019 1080p", SecondTracker, (["a.mkv"], content), (["a.nfo"], Bytes(9, 300)));
        _prowlarr.EveryQuery.Add(new ProwlarrSearchResult { Title = "Harbour Lights 2019 1080p", Indexer = "Test indexer", SizeBytes = content.Length + 300, DownloadUrl = "http://indexer.test/extra" });

        await crossSeed.ScanAsync();

        Assert.IsEmpty(crossSeed.Matches);
    }

    [TestMethod]
    public async Task A_search_by_itself_skips_torrents_searched_lately_and_releases_that_didnt_match()
    {
        var crossSeed = WithData(Path.Combine(Folder, "data"));

        Seeding("Harbour.Lights.2019.1080p.BluRay.x264-GROUP.mkv", Bytes(1));
        OnIndexer("Harbour Lights 2019 1080p.mkv", Bytes(2));

        await crossSeed.ScanAsync(automatic: true);

        Assert.AreEqual(1, _prowlarr.Downloads);
        Assert.IsNotNull(crossSeed.LastAutomaticUtc);

        await crossSeed.ScanAsync(automatic: true);

        Assert.AreEqual(1, _prowlarr.Searches, "Searched lately: skipped.");

        // A full search by hand asks again, but doesn't download what didn't match.
        await crossSeed.ScanAsync();

        Assert.AreEqual(2, _prowlarr.Searches);
        Assert.AreEqual(1, _prowlarr.Downloads);
    }

    [TestMethod]
    public async Task A_search_that_failed_isnt_remembered_as_searched()
    {
        var crossSeed = WithData(Path.Combine(Folder, "data"));

        Seeding("Harbour.Lights.2019.1080p.BluRay.x264-GROUP.mkv", Bytes(1));
        OnIndexer("Harbour Lights 2019 1080p.mkv", Bytes(2));

        _prowlarr.Failing = true;
        await crossSeed.ScanAsync(automatic: true);

        Assert.IsFalse(crossSeed.LastSucceeded);
        StringAssert.Contains(crossSeed.LastMessage, "couldn't be searched");

        _prowlarr.Failing = false;
        var before = _prowlarr.Searches;
        await crossSeed.ScanAsync(automatic: true);

        Assert.IsGreaterThan(before, _prowlarr.Searches, "Not skipped as searched lately.");
    }

    [TestMethod]
    public async Task A_run_stops_when_the_trackers_keep_refusing()
    {
        var crossSeed = WithData(Path.Combine(Folder, "data"));

        foreach (var number in Enumerable.Range(1, CrossSeedScanService.FailuresBeforeStopping + 3))
        {
            Seeding($"Harbour.Lights.{2000 + number}.1080p.BluRay.x264-GROUP.mkv", Bytes(number));
        }

        _prowlarr.Failing = true;
        await crossSeed.ScanAsync();

        StringAssert.Contains(crossSeed.LastMessage, "stopped answering");
        Assert.AreEqual(CrossSeedScanService.FailuresBeforeStopping, _prowlarr.Searches);
    }

    [TestMethod]
    public async Task Matches_are_kept_across_a_restart_and_proven_again_when_added()
    {
        var data = Path.Combine(Folder, "data");
        var content = Bytes(1);

        Seeding("Harbour.Lights.2019.1080p.BluRay.x264-GROUP.mkv", content);
        OnIndexer("Harbour Lights (2019) 1080p.mkv", content);

        await WithData(data).ScanAsync(automatic: true);

        var restarted = WithData(data);
        var kept = restarted.Matches.Single();

        Assert.IsTrue(kept.NeedsRecheck);

        var summary = await restarted.AddAsync([kept]);

        Assert.AreEqual(1, summary.AddedToClient);
        Assert.IsEmpty(WithData(data).Matches, "Added: gone from the list on disk too.");
    }

    /// <summary>Counts every time a file is read to check its pieces.</summary>
    private sealed class CountingVerification(ITorrentPieceVerificationService inner) : ITorrentPieceVerificationService
    {
        public int Reads { get; set; }

        public Task<PieceVerificationResult> VerifyAsync(TorrentMetadata torrent, string candidateFilePath)
        {
            Reads++;

            return inner.VerifyAsync(torrent, candidateFilePath);
        }

        public Task<PieceVerificationResult> VerifyFileEntryAsync(TorrentMetadata torrent, TorrentFileEntry fileEntry, string candidateFilePath, int mostPieces = 0)
        {
            Reads++;

            return inner.VerifyFileEntryAsync(torrent, fileEntry, candidateFilePath, mostPieces);
        }

        public Task<PieceVerificationResult> VerifyWholeTorrentAsync(TorrentMetadata torrent, IReadOnlyList<FileEntryMatch> matches)
        {
            Reads++;

            return inner.VerifyWholeTorrentAsync(torrent, matches);
        }
    }

    [TestMethod]
    public async Task A_match_proven_again_after_a_restart_isnt_read_a_third_time_to_link_it()
    {
        var data = Path.Combine(Folder, "data");
        var content = Bytes(1);

        Seeding("Harbour.Lights.2019.1080p.BluRay.x264-GROUP.mkv", content);
        OnIndexer("Harbour Lights (2019) 1080p.mkv", content);

        await WithData(data).ScanAsync(automatic: true);

        var counting = new CountingVerification(new TorrentPieceVerificationService());
        var restarted =
            new CrossSeedScanService(
                _qbittorrent, _prowlarr, new ReleaseParser(), new FileScannerService(), _catalog,
                new WholeTorrentCandidateService(counting, new TorrentReconstructionService(counting, new HardlinkService())),
                new OneDriveSettings(new DriveProfile { Name = "Test Drive" }), data)
            {
                CheckingPoll = TimeSpan.Zero
            };

        var summary = await restarted.AddAsync([restarted.Matches.Single()]);

        Assert.AreEqual(1, summary.AddedToClient, string.Join("; ", summary.Problems));
        Assert.AreEqual(1, counting.Reads, "Proven once against the file, then linked without reading it again.");
    }

    [TestMethod]
    public async Task The_next_match_waits_until_the_client_has_checked_the_last_one()
    {
        var first = Bytes(1);
        var second = Bytes(2, 50000);

        Seeding("Harbour.Lights.2019.1080p.BluRay.x264-GROUP.mkv", first);
        Seeding("Low.Tide.2020.1080p.BluRay.x264-GROUP.mkv", second);
        OnIndexer("Harbour Lights (2019) 1080p.mkv", first);
        OnIndexer("Low Tide (2020) 1080p.mkv", second);

        await _crossSeed.ScanAsync();

        Assert.HasCount(2, _crossSeed.Matches);

        _crossSeed.CheckingPoll = TimeSpan.FromMilliseconds(10);

        // The client lists each one as checking, then done after a few looks.
        var looks = 0;
        TorrentRecord? checking = null;

        _qbittorrent.OnAdded = bytes =>
        {
            checking = new TorrentRecord { TorrentHash = BencodeTorrentReader.TryParse(bytes)!.InfoHashHex!, Name = "added", Status = TorrentStatus.Checking };
            _qbittorrent.Torrents.Add(checking);
        };

        var steps = new List<string>();

        await _crossSeed.AddAsync(_crossSeed.Matches, step =>
        {
            steps.Add(step);

            if (step.StartsWith("Waiting", StringComparison.Ordinal) && checking is not null)
            {
                _ = Task.Run(async () =>
                {
                    while (++looks < 3)
                    {
                        await Task.Delay(15);
                    }

                    checking.Status = TorrentStatus.Stopped;
                });
            }
        });

        Assert.AreEqual(1, steps.Count(step => step.StartsWith("Waiting for Test client to finish checking", StringComparison.Ordinal)), "Only between two; not after the last.");
        Assert.IsLessThan(steps.FindLastIndex(step => step.StartsWith("Checking", StringComparison.Ordinal)), steps.FindIndex(step => step.StartsWith("Waiting", StringComparison.Ordinal)), "The second is read only after the wait.");
        Assert.HasCount(2, _qbittorrent.AddedTo);
    }

    [TestMethod]
    public async Task A_dismissed_match_isnt_offered_again()
    {
        var crossSeed = WithData(Path.Combine(Folder, "data"));
        var content = Bytes(1);

        Seeding("Harbour.Lights.2019.1080p.BluRay.x264-GROUP.mkv", content);
        OnIndexer("Harbour Lights (2019) 1080p.mkv", content);

        await crossSeed.ScanAsync();

        crossSeed.Dismiss(crossSeed.Matches);

        await crossSeed.ScanAsync();

        Assert.IsEmpty(crossSeed.Matches);
    }
}

[TestClass]
public class ProwlarrIndexerKindTests
{
    private sealed class OneAnswer(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json) });
    }

    [TestMethod]
    public async Task An_indexers_categories_are_read_down_to_their_top_level()
    {
        const string json =
            """
            [{"id":4,"name":"Pier Tracker","protocol":"torrent","privacy":"private","enable":true,
              "capabilities":{"categories":[
                {"id":2000,"name":"Movies","subCategories":[{"id":2040,"name":"Movies/HD"}]},
                {"id":100554,"name":"Its own"},
                {"id":5000,"name":"TV","subCategories":[{"id":5070,"name":"TV/Anime"}]}]}},
             {"id":5,"name":"No caps","protocol":"torrent","privacy":"public","enable":true}]
            """;

        var settings = new OneDriveSettings(new DriveProfile { Name = "Test Drive" });
        settings.Settings.ProwlarrUrl = "http://prowlarr.test";
        settings.Settings.ProwlarrApiKey = "test";

        var indexers = await new ProwlarrClient(new HttpClient(new OneAnswer(json)), settings).GetIndexersAsync();

        CollectionAssert.AreEquivalent(new[] { 2000, 5000 }, indexers.Single(indexer => indexer.Id == 4).Kinds.ToArray());
        Assert.IsEmpty(indexers.Single(indexer => indexer.Id == 5).Kinds);
    }
}

[TestClass]
public class CrossSeedLinkTests : TempFolderTest
{
    [TestMethod]
    public async Task A_file_already_linked_there_is_used_and_another_of_its_name_is_said()
    {
        var source = Path.Combine(Folder, "library", "Grey Tide S01E03.mkv");
        var target = Path.Combine(Folder, "links", "Grey.Tide.S01E03.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllTextAsync(source, "episode");

        var links = new HardlinkService();

        Assert.IsTrue((await links.CreateHardlinkAsync(source, target)).Success);

        // Another tracker's torrent of the same file: it's in place already.
        Assert.IsTrue((await links.CreateHardlinkAsync(source, target)).Success);

        var other = Path.Combine(Folder, "library", "Other.mkv");
        await File.WriteAllTextAsync(other, "something else");

        var clash = await links.CreateHardlinkAsync(other, target);

        Assert.IsFalse(clash.Success);
        StringAssert.Contains(clash.ErrorMessage, "already in");
    }
}
