using System.Net;
using System.Text;
using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

/// <summary>
/// Sonarr and Radarr as far as lost titles go, with their disk scan as they
/// do it: a title whose folder is gone is skipped while its library folder
/// is missing or empty, and loses its files once anything is in there.
/// </summary>
internal sealed class ScanningArr(List<string> log) : IArrPathService
{
    public List<(string Kind, ArrItem Item, string Root, List<ArrRecordedFile> Files)> Titles { get; } = [];

    public string? Refusal { get; set; }

    public bool Unreachable { get; set; }

    public bool ScansFinish { get; set; } = true;

    public bool LosesAnswer { get; set; }

    public Task<bool> IsSetUpAsync(string kind) => Task.FromResult(true);

    public Task<ArrItem?> FindByFolderAsync(string kind, string folderPath) => Task.FromResult<ArrItem?>(null);

    public Task<IReadOnlyList<string>> GetRootFoldersAsync(string kind) => Task.FromResult<IReadOnlyList<string>>([]);

    public Task<IReadOnlyList<ArrItem>> GetAllAsync(string kind) =>
        Unreachable
            ? throw new HttpRequestException("no answer")
            : Task.FromResult<IReadOnlyList<ArrItem>>(Titles.Where(title => title.Kind == kind).Select(title => title.Item with { FilesOnRecord = title.Files.Count }).ToList());

    public Task<IReadOnlyList<ArrRecordedFile>> GetRecordedFilesAsync(string kind, ArrItem item) =>
        Task.FromResult<IReadOnlyList<ArrRecordedFile>>(Titles.Single(title => title.Kind == kind && title.Item.Id == item.Id).Files.ToList());

    public Task<string?> SetFolderAsync(string kind, ArrItem item, string newFolderPath, string newLibraryPath)
    {
        if (Refusal is not null)
        {
            return Task.FromResult<string?>(Refusal);
        }

        var index = Titles.FindIndex(title => title.Kind == kind && title.Item.Id == item.Id);
        Titles[index] = Titles[index] with { Item = Titles[index].Item with { Path = newFolderPath }, Root = newLibraryPath };
        log.Add($"folder {item.Title}");

        return LosesAnswer ? throw new HttpRequestException("cut off") : Task.FromResult<string?>(null);
    }

    public Task<string?> RemoveAsync(string kind, ArrItem item) => throw new NotSupportedException();

    public Task RescanAsync(string kind, ArrItem item)
    {
        ScanDisk();

        return Task.CompletedTask;
    }

    public async Task<bool> RescanAndWaitAsync(string kind, ArrItem item)
    {
        await RescanAsync(kind, item);

        return ScansFinish;
    }

    /// <summary>What both apps do by themselves every day.</summary>
    public void ScanDisk()
    {
        foreach (var (_, item, root, files) in Titles)
        {
            if (!Directory.Exists(item.Path) && TitleFolderState.IsEmptyLibrary(root) || !Directory.Exists(root))
            {
                continue;
            }

            files.RemoveAll(file => !File.Exists(Path.Combine(item.Path, file.RelativePath.Replace('\\', Path.DirectorySeparatorChar))));
        }
    }
}

/// <summary>Links by copying and remembering, so the logic is tested on any system.</summary>
internal sealed class RememberedLinks : IHardlinkService
{
    private readonly HashSet<(string, string)> _links = [];

    public string? FailOn { get; set; }

    public Task<int?> GetHardlinkCountAsync(string filePath) => Task.FromResult<int?>(1);

    public Task<HardlinkCreationResult> CreateHardlinkAsync(string existingFilePath, string newLinkPath)
    {
        if (FailOn is not null && newLinkPath.Contains(FailOn))
        {
            return Task.FromResult(new HardlinkCreationResult(false, "Access denied."));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(newLinkPath)!);
        File.Copy(existingFilePath, newLinkPath);
        _links.Add((existingFilePath, Path.GetFullPath(newLinkPath)));

        return Task.FromResult(new HardlinkCreationResult(true, null));
    }

    public Task<bool> AreHardlinkedAsync(string pathA, string pathB) =>
        Task.FromResult(File.Exists(pathA) && File.Exists(pathB) && _links.Contains((pathA, Path.GetFullPath(pathB))));
}

/// <summary>Names as they are: no app reads them.</summary>
internal sealed class PlainNaming : IArrNamingService
{
    public Func<ParsedRelease, string?> KnownFolder { get; set; } = _ => null;

    public Task<ParsedRelease> IdentifyAsync(ParsedRelease release)
    {
        var copy = release.Clone();
        copy.KnownFolder = KnownFolder(release);

        return Task.FromResult(copy);
    }
}

[TestClass]
public class LostTitlesTests : TempFolderTest
{
    private sealed class Jellyfin(List<string> log, Func<string[]> folders, Func<IEnumerable<(string Type, string Name, string Path)>> items) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;

            if (request.Method == HttpMethod.Post)
            {
                log.Add($"jellyfin {path}");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    path == "/Library/VirtualFolders" ? JsonSerializer.Serialize(new[] { new { ItemId = "tv", Name = "Shows", Locations = folders() } })
                    : path == "/Items" ? JsonSerializer.Serialize(new
                    {
                        Items = items().Where(item => request.RequestUri.Query.Contains(item.Type)).Select(item => new { Id = item.Path, item.Name, item.Type, item.Path })
                    })
                    : "{}",
                    Encoding.UTF8,
                    "application/json")
            });
        }
    }

    private readonly List<string> _log = [];
    private readonly HashSet<string> _off = [];
    private readonly List<string> _read = [];
    private readonly List<(string Type, string Name, string Path)> _listed = [];
    private string _oldTv = default!;
    private string _newTv = default!;
    private string _downloads = default!;
    private SimplifiarrSettings _saved = default!;
    private ScanningArr _arr = default!;
    private FakeTorrentClient _client = default!;
    private RememberedLinks _links = default!;
    private PlainNaming _naming = default!;
    private HistoryService _history = default!;
    private LostTitlesService _service = default!;

    private string Keep => Path.Combine(_oldTv, ".keep");

    private string NewShow => Path.Combine(_newTv, "Tide Tables");

    [TestInitialize]
    public void Build()
    {
        _oldTv = Path.Combine(Folder, "c", "TV");
        _newTv = Path.Combine(Folder, "n", "TV");
        _downloads = Path.Combine(Folder, "n", "Torrents", "TV");

        foreach (var folder in new[] { _oldTv, _newTv, _downloads, Path.Combine(Folder, "n", "Movies"), Path.Combine(Folder, "m", "Torrents") })
        {
            Directory.CreateDirectory(folder);
        }

        _read.AddRange([_oldTv, _newTv]);

        _saved =
            new SimplifiarrSettings
            {
                JellyfinUrl = "http://jellyfin.test",
                JellyfinApiKey = "key",
                DriveProfiles =
                [
                    new DriveProfile { Name = "C", TvLibraryPath = _oldTv },
                    new DriveProfile
                    {
                        Name = "N", DownloadPath = _downloads, TvLibraryPath = _newTv, MovieLibraryPath = Path.Combine(Folder, "n", "Movies"),
                        SeedOnlyPath = Path.Combine(_downloads, "SeedOnly")
                    },
                    new DriveProfile { Name = "M", DownloadPath = Path.Combine(Folder, "m", "Torrents") }
                ]
            };

        _arr = new ScanningArr(_log);
        _client = new FakeTorrentClient();
        _links = new RememberedLinks();
        _naming = new PlainNaming();
        _service = Service(_links);
    }

    private LostTitlesService Service(IHardlinkService links)
    {
        var settings = new DriveSettings(_saved);

        _history = new HistoryService(settings);

        string DriveOf(string path) =>
            Path.GetRelativePath(Folder, path).Split(Path.DirectorySeparatorChar)[0].ToUpperInvariant();

        return new LostTitlesService(
            settings, _arr, new FileInventoryCacheService(new FileScannerService()), _client, new ReleaseParser(), _naming, links, _history,
            new JellyfinClient(new HttpClient(new Jellyfin(_log, () => [.. _read], () => _listed)), settings))
        {
            ListingMaxAge = TimeSpan.Zero,
            DriveOf = DriveOf,
            IsConnected = path => !_off.Contains(DriveOf(path)),
            WhyNoHardlinks = _ => null
        };
    }

    private static ArrRecordedFile Recorded(int season, int episode, long size) =>
        new($@"Season {season:00}\Tide Tables - S{season:00}E{episode:00}.mkv", size, season, [episode], []);

    private string Download(string relative, int size)
    {
        var path = Path.Combine(_downloads, relative.Replace('/', Path.DirectorySeparatorChar));

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);

        return path;
    }

    private void Show(int id = 1, string name = "Tide Tables", params ArrRecordedFile[] files) =>
        _arr.Titles.Add((StorageKinds.Tv, new ArrItem("Sonarr", id, name, Path.Combine(_oldTv, name), 2022, Monitored: true), _oldTv, [.. files]));

    /// <summary>A show with three episodes, all still in the downloads.</summary>
    private void LostShow()
    {
        Show(1, "Tide Tables", Recorded(1, 1, 101), Recorded(1, 2, 102), Recorded(2, 1, 201));
        Download("Tide.Tables.S01.1080p/Tide.Tables.S01E01.1080p.mkv", 101);
        Download("Tide.Tables.S01.1080p/Tide.Tables.S01E02.1080p.mkv", 102);
        Download("Tide.Tables.S02E01.1080p.mkv", 201);
    }

    private async Task<LostTitle> OnlyAsync() => (await _service.FindAsync()).Titles.Single();

    [TestMethod]
    public async Task A_lost_show_is_linked_back_and_the_emptied_library_is_kept_only_after_that()
    {
        LostShow();
        _arr.ScanDisk();

        var title = await OnlyAsync();

        Assert.IsTrue(title.CanFixByItself, title.Reason ?? title.OnlyByHand);
        Assert.AreEqual(NewShow, title.NewFolder);
        Assert.IsFalse(Directory.Exists(NewShow), "Looking changes nothing.");

        var outcomes = await _service.FixAsync([title]);

        Assert.IsTrue(outcomes.All(outcome => outcome.Succeeded), string.Join(" ", outcomes.Select(outcome => outcome.Message)));
        Assert.IsTrue(File.Exists(Path.Combine(NewShow, "Season 01", "Tide Tables - S01E02.mkv")));
        Assert.AreEqual(NewShow, _arr.Titles[0].Item.Path);
        Assert.IsTrue(File.Exists(Keep));

        // The folder in Sonarr first; Jellyfin's full scan last.
        CollectionAssert.AreEqual(new[] { "folder Tide Tables", "jellyfin /Library/Media/Updated", "jellyfin /Library/Refresh" }, _log);

        // Sonarr's own daily scan, now that the old library isn't empty.
        _arr.ScanDisk();
        Assert.HasCount(3, _arr.Titles[0].Files);

        Assert.IsEmpty((await _service.FindAsync()).Titles);
        Assert.HasCount(3, Directory.GetFiles(_downloads, "*", SearchOption.AllDirectories));
    }

    [TestMethod]
    public async Task While_another_title_points_at_the_emptied_library_it_stays_empty()
    {
        LostShow();
        Show(2, "Harbour Lights", new ArrRecordedFile("Harbour Lights S01E01.mkv", 999, 1, [1], []));

        var found = await _service.FindAsync();

        await _service.FixAsync([found.Titles.Single(title => title.ItemId == 1)]);

        Assert.IsFalse(File.Exists(Keep), "Sonarr would mark the other show's files missing and download them again.");
        StringAssert.Contains(_service.Last!.Emptied.Single().Waiting, "Harbour Lights");

        _arr.ScanDisk();
        Assert.HasCount(1, _arr.Titles[1].Files);

        // The other one goes from Sonarr: now it can be finished.
        _arr.Titles.RemoveAt(1);
        Assert.IsTrue((await _service.FinishEmptiedAsync()).Single().Succeeded);
        Assert.IsTrue(File.Exists(Keep));
        Assert.IsEmpty(_service.Last!.Emptied);
    }

    [TestMethod]
    public async Task A_drive_that_is_off_never_counts_as_lost()
    {
        LostShow();
        _off.Add("C");

        var result = await _service.FindAsync();

        Assert.IsEmpty(result.Titles);
        StringAssert.Contains(result.DrivesOff.Single(), "1 title(s)");

        // On, but without the library folder: another disk may have its letter.
        _off.Clear();
        Directory.Delete(_oldTv);

        StringAssert.Contains((await OnlyAsync()).Reason, "may be off");
    }

    [TestMethod]
    public async Task What_is_not_certain_is_listed_with_the_reason_and_not_fixed()
    {
        LostShow();

        async Task Expect(string reason)
        {
            var title = await OnlyAsync();

            Assert.IsFalse(title.CanFix);
            StringAssert.Contains(title.Reason, reason);
            Assert.IsFalse((await _service.FixAsync([title])).Any(outcome => outcome.Succeeded));
            Assert.AreEqual(Path.Combine(_oldTv, "Tide Tables"), _arr.Titles[0].Item.Path);
        }

        // Two different files that could be the episode.
        var second = Download("Tide.Tables.S02E01.PROPER.1080p.mkv", 201);
        await Expect("More than one download could be S02E01");
        File.Delete(second);

        // Not finished.
        var episode = Path.Combine(_downloads, "Tide.Tables.S02E01.1080p.mkv");
        _client.Torrents.Add(new TorrentRecord { Name = "Tide.Tables.S02E01", ContentPath = episode, Progress = 0.5, Status = TorrentStatus.Downloading });
        await Expect("Still downloading");
        _client.Torrents.Clear();

        _client.IsReachable = false;
        await Expect("can't be reached");
        _client.IsReachable = true;

        // The new folder is there.
        Directory.CreateDirectory(NewShow);
        await Expect("already a folder of this name");
        Directory.Delete(NewShow);

        // Only in the seed-only folder.
        var seedOnly = Path.Combine(_downloads, "SeedOnly", Path.GetFileName(episode));
        Directory.CreateDirectory(Path.GetDirectoryName(seedOnly)!);
        File.Move(episode, seedOnly);
        await Expect("seed-only");

        // Not anywhere; and the drive it may be on is off.
        File.Delete(seedOnly);
        await Expect("was found for 1 of its 3 files: S02E01");
        _off.Add("M");
        await Expect("M couldn't be looked in");
        _off.Clear();

        // Another size is another file, and so is another show of the same size.
        var other = Download("Tide.Tables.S02E01.1080p.mkv", 200);
        var otherShow = Download("Harbour.Lights.S02E01.1080p.mkv", 201);
        await Expect("S02E01");
        File.Delete(other);
        File.Delete(otherShow);

        // On another drive than the rest.
        var far = Path.Combine(Folder, "m", "Torrents", "Tide.Tables.S02E01.1080p.mkv");
        File.WriteAllBytes(far, new byte[201]);
        await Expect("more than one drive");
    }

    [TestMethod]
    public async Task Sonarrs_reading_tells_a_remake_from_the_original()
    {
        LostShow();
        Show(2, "Tide Tables (1994)", []);
        _naming.KnownFolder = _ => Path.Combine(_oldTv, "Tide Tables (1994)");

        StringAssert.Contains((await OnlyAsync()).Reason, "any of its files");
    }

    [TestMethod]
    public async Task A_link_that_fails_or_a_refused_folder_leaves_nothing_behind()
    {
        LostShow();
        _links.FailOn = "S02E01";

        Assert.IsFalse((await _service.FixAsync([await OnlyAsync()])).Single().Succeeded);
        Assert.IsFalse(Directory.Exists(NewShow));

        _links.FailOn = null;
        _arr.Refusal = "Sonarr refused the new folder (400).";

        Assert.IsFalse((await _service.FixAsync([await OnlyAsync()])).Single().Succeeded);
        Assert.IsFalse(Directory.Exists(NewShow));
        Assert.IsFalse(File.Exists(Keep));

        var history = await _history.GetHistoryAsync();
        Assert.IsTrue(history.All(record => !record.Success && !LostTitlesService.CanUndo(record, history)));
        Assert.HasCount(3, Directory.GetFiles(_downloads, "*", SearchOption.AllDirectories));
    }

    [TestMethod]
    public async Task A_lost_answer_is_checked_with_Sonarr_before_anything_is_taken_away()
    {
        LostShow();
        var title = await OnlyAsync();
        _arr.LosesAnswer = true;

        Assert.IsTrue((await _service.FixAsync([title]))[0].Succeeded, "Sonarr took the folder; only its answer was lost.");
        Assert.HasCount(3, _arr.Titles[0].Files);
    }

    [TestMethod]
    public async Task Until_Sonarr_confirms_every_file_the_old_library_stays_empty()
    {
        LostShow();
        var title = await OnlyAsync();
        _arr.ScansFinish = false;

        Assert.IsFalse((await _service.FixAsync([title]))[0].Succeeded);

        var record = (await _history.GetHistoryAsync()).First(entry => entry.LostTitle is not null);
        Assert.IsFalse(record.Success);

        // Sonarr has them all by now, so this pass could finish.
        Assert.IsTrue(File.Exists(Keep));

        // With a file missing in Sonarr it can't.
        File.Delete(Keep);
        _arr.Titles[0].Files.RemoveAt(0);
        await _service.FindAsync();
        StringAssert.Contains(_service.Last!.Emptied.Single().Waiting, "missing 1 of 3");
        Assert.IsEmpty(await _service.FinishEmptiedAsync());
        Assert.IsFalse(File.Exists(Keep));
    }

    [TestMethod]
    public async Task By_itself_only_when_switched_on_and_never_again_after_an_undo()
    {
        LostShow();

        await _service.RunAfterScanAsync();
        Assert.IsFalse(Directory.Exists(NewShow), "Off by default.");
        Assert.HasCount(1, _service.Last!.Titles);

        _saved.FixLostTitles = true;
        await _service.RunAfterScanAsync();
        Assert.IsTrue(Directory.Exists(NewShow));
        Assert.IsTrue(File.Exists(Keep));

        var record = (await _history.GetHistoryAsync()).Single(entry => entry.LostTitle is not null);
        var undone = await _service.UndoAsync(record.Id);

        Assert.IsTrue(undone.Succeeded, undone.Message);
        Assert.IsFalse(Directory.Exists(NewShow));
        Assert.IsFalse(File.Exists(Keep), "With it there Sonarr would mark every file missing.");
        Assert.AreEqual(Path.Combine(_oldTv, "Tide Tables"), _arr.Titles[0].Item.Path);
        Assert.HasCount(3, Directory.GetFiles(_downloads, "*", SearchOption.AllDirectories));

        _arr.ScanDisk();
        Assert.HasCount(3, _arr.Titles[0].Files);

        await _service.RunAfterScanAsync();
        Assert.IsFalse(Directory.Exists(NewShow));

        var title = _service.Last!.Titles.Single();
        Assert.IsTrue(title.CanFix && !title.CanFixByItself);
        Assert.IsFalse((await _service.UndoAsync(record.Id)).Succeeded, "Once.");
    }

    [TestMethod]
    public async Task What_Simplifiarr_deleted_is_not_brought_back_by_itself()
    {
        LostShow();
        _saved.FixLostTitles = true;
        await _history.AddRecordAsync(new HistoryRecord { ActionType = HistoryActionType.TitleDeleted, LibraryPath = Path.Combine(_oldTv, "Tide Tables"), Success = true });

        await _service.RunAfterScanAsync();

        Assert.IsFalse(Directory.Exists(NewShow));
        Assert.IsTrue(_service.Last!.Titles.Single().CanFix);
    }

    [TestMethod]
    public async Task An_undo_that_could_lose_or_download_anything_is_refused()
    {
        LostShow();
        await _service.FixAsync([await OnlyAsync()]);
        var record = (await _history.GetHistoryAsync()).Single(entry => entry.LostTitle is not null);

        async Task Refused(string why)
        {
            var outcome = await _service.UndoAsync(record.Id);

            Assert.IsFalse(outcome.Succeeded);
            StringAssert.Contains(outcome.Message, why);
            Assert.AreEqual(NewShow, _arr.Titles[0].Item.Path);
            Assert.IsTrue(File.Exists(Keep));
        }

        // A new show arrived in the old library.
        var added = Path.Combine(_oldTv, "Harbour Lights");
        Directory.CreateDirectory(added);
        await Refused("download them all again");
        Directory.Delete(added);

        // A new episode arrived in the new folder.
        var episode = Path.Combine(NewShow, "Season 02", "Tide Tables - S02E02.mkv");
        File.WriteAllText(episode, "new");
        await Refused("was added to the folder since");
        File.Delete(episode);

        // The download is gone, so the library's name is the only one left.
        File.Delete(Path.Combine(_downloads, "Tide.Tables.S02E01.1080p.mkv"));
        await Refused("may be the only copy");
        Assert.IsTrue(File.Exists(Path.Combine(NewShow, "Season 02", "Tide Tables - S02E01.mkv")));
    }

    [TestMethod]
    public async Task A_movie_is_found_by_its_download_folder_when_the_file_has_another_name()
    {
        var old = Path.Combine(Folder, "c", "Movies");
        Directory.CreateDirectory(old);
        _arr.Titles.Add((StorageKinds.Movies, new ArrItem("Radarr", 9, "Low Tide", Path.Combine(old, "Low Tide (2021)"), 2021), old, [new ArrRecordedFile("Low Tide (2021).mkv", 77, null, [], [])]));
        Download("Low.Tide.2021.1080p.BluRay/grp-lt.mkv", 77);

        var title = await OnlyAsync();
        Assert.IsTrue(title.CanFix, title.Reason);
        Assert.IsTrue((await _service.FixAsync([title]))[0].Succeeded);
        Assert.IsTrue(File.Exists(Path.Combine(Folder, "n", "Movies", "Low Tide (2021)", "Low Tide (2021).mkv")));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public async Task With_real_hardlinks_nothing_is_copied_and_the_undo_keeps_the_download()
    {
        LostShow();
        _service = Service(new HardlinkService());

        // The same file under another tracker's name is still one match.
        var download = Path.Combine(_downloads, "Tide.Tables.S02E01.1080p.mkv");
        Assert.IsNull(NativeHardlinks.CreateHardlink(download, Path.Combine(_downloads, "Tide Tables S02E01.mkv")));

        var outcomes = await _service.FixAsync([await OnlyAsync()]);
        Assert.IsTrue(outcomes.All(outcome => outcome.Succeeded), string.Join(" ", outcomes.Select(outcome => outcome.Message)));

        var library = Path.Combine(NewShow, "Season 02", "Tide Tables - S02E01.mkv");
        Assert.AreEqual(3, NativeHardlinks.GetIdentity(library)!.Value.LinkCount);

        var record = (await _history.GetHistoryAsync()).Single(entry => entry.LostTitle is not null);
        Assert.IsTrue((await _service.UndoAsync(record.Id)).Succeeded);
        Assert.IsFalse(File.Exists(library));
        Assert.AreEqual(201, new FileInfo(download).Length);
    }

    /// <summary>A show Jellyfin lists with one episode.</summary>
    private void Listed(string root, string name)
    {
        _listed.Add(("Series", name, Path.Combine(root, name)));
        _listed.Add(("Episode", "One", Path.Combine(root, name, "Season 01", "one.mkv")));
    }

    [TestMethod]
    public async Task An_empty_folder_nobody_repaired_is_cleared_with_the_button_only()
    {
        Listed(_oldTv, "Tide Tables");
        Listed(_oldTv, "Harbour Lights");
        Listed(_newTv, "Harbour Lights");
        Directory.CreateDirectory(Path.Combine(_newTv, "Harbour Lights"));

        // Requested, nothing downloaded yet: nothing to download again.
        Show(3, "Low Tide");

        _saved.FixLostTitles = true;
        await _service.RunAfterScanAsync();

        var found = _service.Last!.Emptied.Single();
        Assert.IsNull(found.Waiting);
        CollectionAssert.AreEqual(new[] { "Harbour Lights", "Tide Tables" }, found.Listed.ToArray());
        CollectionAssert.AreEqual(new[] { "Tide Tables" }, found.OnlyHere.ToArray());
        Assert.IsFalse(File.Exists(Keep), "Never by itself.");

        Assert.IsTrue((await _service.FinishEmptiedAsync(library => library.Path == _oldTv)).Single().Succeeded);
        Assert.IsTrue(File.Exists(Keep));
        CollectionAssert.AreEqual(new[] { "jellyfin /Library/Refresh" }, _log);
        Assert.IsEmpty(_service.Last!.Emptied);
    }

    [TestMethod]
    public async Task A_deleted_library_folder_is_made_again_to_clear_it()
    {
        var gone = Path.Combine(Folder, "c", "Cartoons");
        _read.Add(gone);
        Listed(gone, "Tide Tables");

        var found = (await _service.FindEmptiedAsync()).Single();
        Assert.IsTrue(found.Missing);
        Assert.IsNull(found.Waiting, "The folder next to it is there, so the drive is on.");

        Assert.IsTrue((await _service.FinishEmptiedAsync()).Single().Succeeded);
        Assert.IsTrue(File.Exists(Path.Combine(gone, ".keep")));

        // With nothing else on the drive it could be another disk.
        Directory.Delete(gone, true);
        Directory.Delete(_oldTv);
        Assert.IsNotNull((await _service.FindEmptiedAsync()).Single(library => library.Path == gone).Waiting);
        Assert.IsEmpty(await _service.FinishEmptiedAsync());
        Assert.IsFalse(Directory.Exists(gone));

        // A drive that is off isn't even listed.
        _off.Add("C");
        Assert.IsEmpty(await _service.FindEmptiedAsync());
    }

    [TestMethod]
    public async Task A_folder_a_monitored_title_with_files_points_at_is_not_cleared()
    {
        Listed(_oldTv, "Tide Tables");
        Show(1, "Tide Tables", Recorded(1, 1, 101));

        StringAssert.Contains((await _service.FindEmptiedAsync()).Single().Waiting, "download them again: Tide Tables");
        Assert.IsEmpty(await _service.FinishEmptiedAsync());
        Assert.IsFalse(File.Exists(Keep));

        // Sonarr can't be asked: no telling.
        _arr.Unreachable = true;
        StringAssert.Contains((await _service.FindEmptiedAsync()).Single().Waiting, "couldn't be asked");
        _arr.Unreachable = false;

        _arr.Titles[0] = _arr.Titles[0] with { Item = _arr.Titles[0].Item with { Monitored = false } };
        Assert.HasCount(1, await _service.FinishEmptiedAsync());
    }

    [TestMethod]
    public async Task A_show_whose_library_folder_was_deleted_is_fixed_by_hand()
    {
        LostShow();
        Directory.CreateDirectory(Path.Combine(Folder, "c", "Movies", "Low Tide"));
        Directory.Delete(_oldTv);
        _saved.FixLostTitles = true;

        await _service.RunAfterScanAsync();
        var title = _service.Last!.Titles.Single();
        Assert.IsTrue(title.CanFix && !title.CanFixByItself, title.Reason);
        Assert.IsFalse(Directory.Exists(NewShow));

        var outcomes = await _service.FixAsync([title]);
        Assert.IsTrue(outcomes.Single().Succeeded, outcomes[0].Message);
        Assert.HasCount(3, _arr.Titles[0].Files);
        Assert.IsFalse(Directory.Exists(_oldTv), "Only made again with its own button.");
    }

    private sealed class SonarrApi : HttpMessageHandler
    {
        public Queue<string> States { get; } = new(["queued", "started", "completed"]);

        public string Posted { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                Posted = await request.Content!.ReadAsStringAsync(cancellationToken);
            }

            var body =
                request.RequestUri!.AbsolutePath switch
                {
                    "/api/v3/series" => """[{"id":4,"title":"Tide Tables","path":"C:\\TV\\Tide Tables","monitored":true,"statistics":{"episodeFileCount":2}},{"id":5,"title":"New","path":"C:\\TV\\New","statistics":{"episodeFileCount":0}}]""",
                    "/api/v3/episodefile" => """[{"id":11,"seasonNumber":1,"relativePath":"Season 01\\a.mkv","size":5000000000},{"id":12,"seasonNumber":1,"relativePath":"Season 01\\b.mkv","size":7}]""",
                    "/api/v3/episode" => """[{"id":1,"episodeFileId":11,"seasonNumber":1,"episodeNumber":1,"airDate":"2022-03-04"},{"id":2,"episodeFileId":11,"seasonNumber":1,"episodeNumber":2},{"id":3,"episodeFileId":0,"seasonNumber":1,"episodeNumber":3}]""",
                    "/api/v3/command" => """{"id":31,"status":"queued"}""",
                    "/api/v3/command/31" => $$"""{"id":31,"status":"{{States.Dequeue()}}"}""",
                    _ => "[]"
                };

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    [TestMethod]
    public async Task Sonarrs_files_on_record_are_read_and_its_rescan_waited_for()
    {
        var api = new SonarrApi();
        var arr = new ArrPathService(new HttpClient(api), new DriveSettings(new SimplifiarrSettings { SonarrUrl = "http://sonarr.test", SonarrApiKey = "key" }));

        ArrPathService.RescanPoll = TimeSpan.Zero;

        var items = await arr.GetAllAsync(StorageKinds.Tv);
        Assert.AreEqual(2, items[0].FilesOnRecord);
        Assert.AreEqual(0, items[1].FilesOnRecord);

        var files = await arr.GetRecordedFilesAsync(StorageKinds.Tv, items[0]);
        Assert.AreEqual("S01E01E02", files[0].Label);
        Assert.AreEqual(5_000_000_000, files[0].SizeBytes);
        Assert.AreEqual(new DateOnly(2022, 3, 4), files[0].AirDates.Single());

        Assert.IsTrue(await arr.RescanAndWaitAsync(StorageKinds.Tv, items[0]));
        StringAssert.Contains(api.Posted, "RescanSeries");

        api.States.Enqueue("failed");
        Assert.IsFalse(await arr.RescanAndWaitAsync(StorageKinds.Tv, items[0]));
    }
}
