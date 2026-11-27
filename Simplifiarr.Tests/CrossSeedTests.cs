using System.Security.Cryptography;
using System.Text;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;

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

    public Task<TorrentAddResult> AddTorrentAsync(byte[] torrentBytes, string savePath)
    {
        AddedTo.Add(savePath);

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
                new OneDriveSettings(new DriveProfile { Name = "Test Drive" }));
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

        Assert.AreEqual(new CrossSeedAddSummary(1, 0, 1, 0), summary);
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
}
