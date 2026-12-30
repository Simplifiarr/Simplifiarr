using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

[TestClass]
public class CopiesTests : TempFolderTest
{
    private FakeTorrentClient _client = default!;
    private FakeQuarantine _quarantine = default!;
    private CopiesService _service = default!;
    private string _torrents = default!;
    private string _movies = default!;
    private string _tv = default!;
    private string _seedOnly = default!;
    private SimplifiarrSettings _saved = default!;

    [TestInitialize]
    public void Build()
    {
        _torrents = Path.Combine(Folder, "c", "Torrents");
        _movies = Path.Combine(Folder, "c", "Movies");
        _tv = Path.Combine(Folder, "c", "TV");

        _seedOnly = Path.Combine(_torrents, "SeedOnly");

        Directory.CreateDirectory(Path.Combine(_torrents, "Movies"));
        Directory.CreateDirectory(_movies);
        Directory.CreateDirectory(_tv);

        _saved =
            new SimplifiarrSettings
            {
                DriveProfiles =
                [
                    new DriveProfile { Name = "C", DownloadPath = _torrents, SeedOnlyPath = _seedOnly, MovieLibraryPath = _movies, TvLibraryPath = _tv }
                ]
            };

        var settings = new DriveSettings(_saved);

        _client = new FakeTorrentClient();
        _quarantine = new FakeQuarantine();

        var history = new HistoryService(settings);
        var hardlinks = new HardlinkService();
        var inventory = new FileInventoryCacheService(new FileScannerService());

        var downloads =
            new DownloadCleanupService(settings, inventory, _client, hardlinks, history, new ReleaseParser(), _quarantine);

        _service =
            new CopiesService(
                settings,
                inventory,
                _client,
                new ReleaseParser(),
                downloads,
                history,
                new HardlinkConversionPlanner(),
                new HardlinkRemediationService(hardlinks, _quarantine, history),
                _quarantine)
            {
                VersionMinimumBytes = 1,
                ListingMaxAge = TimeSpan.Zero,
                ReleaseWait = TimeSpan.Zero
            };
    }

    private static string Write(string folder, string relative, string content)
    {
        var path = Path.Combine(folder, relative);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);

        return path;
    }

    private string Torrent(string name) => Path.Combine(_torrents, "Movies", name);

    private void Seeding(string path) =>
        _client.Torrents.Add(new TorrentRecord { Name = Path.GetFileName(path), ContentPath = path });

    [TestMethod]
    public async Task A_hardlinked_download_nothing_seeds_goes_with_its_folder()
    {
        var film = Write(_movies, @"Night Pier (2021)\Night Pier (2021).mkv", "the film");
        var folder = Torrent("Night.Pier.2021.1080p");
        Directory.CreateDirectory(folder);
        Assert.IsNull(NativeHardlinks.CreateHardlink(film, Path.Combine(folder, "Night.Pier.2021.1080p.mkv")));
        Write(folder, "Night.Pier.2021.1080p.nfo", "info");

        var result = await _service.ScanAsync();

        var leftover = result.ToDelete.Single();
        Assert.AreEqual(DownloadLeftoverKind.SameFile, leftover.Kind);
        Assert.IsEmpty(result.Versions, "One file under two names isn't two versions.");
        Assert.IsEmpty(result.ToLink);

        var done = await _service.DeleteAsync([leftover]);

        Assert.AreEqual(1, done.Done, string.Join("; ", done.Skipped));
        Assert.IsFalse(Directory.Exists(folder));
        Assert.IsTrue(File.Exists(film));
    }

    [TestMethod]
    public async Task An_unfinished_name_left_on_a_library_file_frees_nothing()
    {
        // A cross-seed gone from the client left "Episode.mkv.!qB": another name for the library's episode.
        var episode = Write(_tv, @"Harbour Lights\Season 01\Harbour Lights S01E01.mkv", "the episode");
        var folder = Torrent("Harbour.Lights.S01E01.1080p");
        Directory.CreateDirectory(folder);
        var part = Path.Combine(folder, "Harbour.Lights.S01E01.1080p.mkv.!qB");
        Assert.IsNull(NativeHardlinks.CreateHardlink(episode, part));
        File.SetLastWriteTimeUtc(part, DateTime.UtcNow.AddDays(-3));

        var leftover = (await _service.ScanAsync()).ToDelete.Single();

        Assert.AreEqual(0, leftover.FreedBytes, "The library keeps the file, so no space comes back.");
        Assert.AreEqual(new FileInfo(episode).Length, leftover.SharedBytes);
        Assert.IsTrue(leftover.IsUnusedHardlink);

        // Its own leftover with no other name still frees its size.
        File.Delete(part);
        File.WriteAllText(part, "half an episode");
        File.SetLastWriteTimeUtc(part, DateTime.UtcNow.AddDays(-3));

        leftover = (await _service.ScanAsync()).ToDelete.Single();
        Assert.AreEqual(new FileInfo(part).Length, leftover.FreedBytes);
        Assert.IsFalse(leftover.IsUnusedHardlink);
    }

    [TestMethod]
    public async Task A_file_still_downloading_under_its_unfinished_name_is_not_a_leftover()
    {
        // qBittorrent lists "Snow Lodge.mkv"; on disk it is "Snow Lodge.mkv.!qB" until done.
        var listed = Path.Combine(_torrents, "Movies", "Snow Lodge (2026) 1080p.mkv");
        var part = Write(_torrents, @"Movies\Snow Lodge (2026) 1080p.mkv.!qB", "half a film");
        File.SetLastWriteTimeUtc(part, DateTime.UtcNow.AddDays(-3));
        _client.Torrents.Add(new TorrentRecord { Name = Path.GetFileName(listed), SavePath = Path.GetDirectoryName(listed)!, ContentPath = listed });

        Assert.IsEmpty((await _service.ScanAsync()).ToDelete, "Its torrent is still downloading it.");

        // With no torrent, an old part is a leftover; one written to lately isn't.
        _client.Torrents.Clear();
        Assert.HasCount(1, (await _service.ScanAsync()).ToDelete);

        File.SetLastWriteTimeUtc(part, DateTime.UtcNow);
        Assert.IsEmpty((await _service.ScanAsync()).ToDelete, "Something is still writing it.");
    }

    [TestMethod]
    public async Task The_same_bytes_seeding_on_the_same_drive_are_linked_not_deleted()
    {
        var film = Write(_movies, @"Night Pier (2021)\Night Pier (2021).mkv", "the film");
        var download = Write(Torrent("Night.Pier.2021.1080p"), "Night.Pier.2021.1080p.mkv", "the film");
        Seeding(Path.GetDirectoryName(download)!);

        var result = await _service.ScanAsync();

        Assert.IsEmpty(result.ToDelete, "A torrent still uses it.");
        Assert.IsEmpty(result.Versions);

        var link = result.ToLink.Single();
        var done = await _service.LinkAsync([link]);

        Assert.AreEqual(1, done.Done, string.Join("; ", done.Skipped));
        Assert.AreEqual(film, _quarantine.Files.Single(), "The library copy goes to Quarantine first.");
        Assert.AreEqual(NativeHardlinks.GetIdentity(download)!.Value.FileIndex, NativeHardlinks.GetIdentity(film)!.Value.FileIndex);
    }

    // The library film is also seeded by a cross-seed torrent, and another
    // torrent seeds a second copy of the same bytes.
    private (string Film, string Copy) SharedLibraryFile()
    {
        var film = Write(_movies, @"Night Pier (2021)\Night Pier (2021).mkv", "the film");
        var cross = Torrent(@"Night.Pier.2021.CROSS\Night.Pier.2021.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(cross)!);
        Assert.IsNull(NativeHardlinks.CreateHardlink(film, cross));
        Seeding(Path.GetDirectoryName(cross)!);

        var copy = Write(Torrent("Night.Pier.2021.1080p"), "Night.Pier.2021.1080p.mkv", "the film");
        _client.Torrents.Add(
            new TorrentRecord
            {
                Name = "Night.Pier.2021.1080p",
                TorrentHash = "abc",
                ContentPath = Path.GetDirectoryName(copy)!,
                Status = TorrentStatus.Seeding,
                State = "uploading"
            });

        return (film, copy);
    }

    [TestMethod]
    public async Task A_library_file_another_torrent_seeds_turns_the_download_into_the_link()
    {
        var (film, copy) = SharedLibraryFile();

        var link = (await _service.ScanAsync()).ToLink.Single();

        Assert.IsTrue(link.ReplaceDownload);

        var done = await _service.LinkAsync([link]);

        Assert.AreEqual(1, done.Done, string.Join("; ", done.Skipped));
        Assert.AreEqual(copy, _quarantine.Files.Single(), "The download's own copy goes to Quarantine, not the library's.");
        Assert.AreEqual(NativeHardlinks.GetIdentity(film)!.Value.FileIndex, NativeHardlinks.GetIdentity(copy)!.Value.FileIndex);
        CollectionAssert.AreEqual(new[] { "stop", "start" }, _client.Calls, "Its torrent is stopped for the swap and started again.");
    }

    [TestMethod]
    public async Task A_download_whose_torrent_was_stopped_stays_stopped_and_different_bytes_are_left_alone()
    {
        var (_, copy) = SharedLibraryFile();
        _client.Torrents.Single(torrent => torrent.TorrentHash == "abc").Status = TorrentStatus.Stopped;

        var link = (await _service.ScanAsync()).ToLink.Single();

        // Same size and time, different bytes.
        File.WriteAllText(copy, "the filn");
        File.SetLastWriteTimeUtc(copy, link.Download.ModifiedUtc);

        var done = await _service.LinkAsync([link]);

        Assert.AreEqual(0, done.Done);
        StringAssert.Contains(done.Skipped.Single(), "aren't the same");
        Assert.IsEmpty(_quarantine.Files);
        Assert.IsEmpty(_client.Calls, "A stopped torrent is neither stopped nor started.");
    }

    [TestMethod]
    public async Task The_same_bytes_nothing_seeds_are_deleted_after_a_byte_for_byte_check()
    {
        Write(_movies, @"Night Pier (2021)\Night Pier (2021).mkv", "the film");
        var download = Write(Torrent("Night.Pier.2021.1080p"), "Night.Pier.2021.1080p.mkv", "the film");

        var leftover = (await _service.ScanAsync()).ToDelete.Single();

        Assert.AreEqual(DownloadLeftoverKind.IdenticalCopy, leftover.Kind);

        // Same size and time, different inside: the check before deleting catches it.
        var time = File.GetLastWriteTimeUtc(download);
        File.WriteAllText(download, "the fiXm");
        File.SetLastWriteTimeUtc(download, time);

        var done = await _service.DeleteAsync([leftover]);

        Assert.AreEqual(0, done.Done);
        Assert.IsTrue(File.Exists(download));
    }

    [TestMethod]
    public async Task Another_release_is_a_version_and_goes_to_Quarantine_with_its_folder()
    {
        Write(_movies, @"Night Pier (2021)\Night Pier (2021) - 1080p.mkv", "the bigger newer film");
        var folder = Torrent("Night.Pier.2021.720p");
        var download = Write(folder, "Night.Pier.2021.720p.mkv", "older film");
        Write(folder, "Night.Pier.2021.720p.srt", "subs");

        var result = await _service.ScanAsync();

        Assert.IsEmpty(result.ToDelete, "Not the same file, so it isn't deleted - it's a version to choose.");

        var group = result.Versions.Single();
        Assert.AreEqual("movie|nightpier|2021", group.Identity);
        Assert.HasCount(2, group.Versions);
        Assert.Contains(download, result.MatchedDownloads);

        var version = group.Versions.Single(candidate => !candidate.InLibrary);
        Assert.AreEqual("720p", version.Quality);

        var done = await _service.RemoveVersionAsync(group, version);

        Assert.AreEqual(1, done.Done, string.Join("; ", done.Skipped) + done.Error);
        Assert.AreEqual(download, _quarantine.Files.Single());
        Assert.IsFalse(Directory.Exists(folder), "Its subtitles and folder go too.");
    }

    [TestMethod]
    public async Task A_seeding_version_is_shown_but_never_removed()
    {
        Write(_movies, @"Night Pier (2021)\Night Pier (2021).mkv", "the bigger newer film");
        var download = Write(Torrent("Night.Pier.2021.720p"), "Night.Pier.2021.720p.mkv", "older film");
        Seeding(download);

        var group = (await _service.ScanAsync()).Versions.Single();
        var version = group.Versions.Single(candidate => !candidate.InLibrary);

        Assert.IsTrue(version.Seeding);
        Assert.AreEqual(0, group.ReclaimableBytes);

        var done = await _service.RemoveVersionAsync(group, version);

        Assert.AreEqual(0, done.Done);
        Assert.IsTrue(File.Exists(download));
    }

    [TestMethod]
    public async Task Another_release_kept_only_for_seeding_is_not_a_version()
    {
        Write(_tv, Path.Combine("Harbour Lights", "Season 01", "Harbour Lights - S01E01.mkv"), "the bigger newer episode");
        var download = Write(_seedOnly, Path.Combine("Harbour Lights S01 1080p", "Harbour.Lights.S01E01.1080p.mkv"), "older episode");
        Seeding(download);

        var result = await _service.ScanAsync();

        Assert.IsEmpty(result.Versions);
        Assert.DoesNotContain(download, result.MatchedDownloads);
    }

    [TestMethod]
    public async Task The_same_bytes_kept_only_for_seeding_are_neither_linked_nor_deleted()
    {
        Write(_movies, Path.Combine("Night Pier (2021)", "Night Pier (2021).mkv"), "the film");
        var download = Write(_seedOnly, Path.Combine("Night.Pier.2021.1080p", "Night.Pier.2021.1080p.mkv"), "the film");

        var result = await _service.ScanAsync();

        Assert.IsEmpty(result.ToDelete);
        Assert.IsEmpty(result.MatchedDownloads);

        Seeding(download);
        result = await _service.ScanAsync();

        Assert.IsEmpty(result.ToLink);
        Assert.IsEmpty(result.MatchedDownloads);
    }

    [TestMethod]
    public async Task A_turned_off_drives_seed_only_folder_is_not_matched_through_its_torrents()
    {
        var other = Path.Combine(Folder, "off", "SeedOnly");
        _saved.DriveProfiles.Add(new DriveProfile { Name = "Off", Enabled = false, SeedOnlyPath = other });

        Write(_movies, Path.Combine("Night Pier (2021)", "Night Pier (2021).mkv"), "the bigger newer film");
        var download = Write(other, Path.Combine("Night.Pier.2021.720p", "Night.Pier.2021.720p.mkv"), "older film");
        _client.Torrents.Add(new TorrentRecord { Name = "Night.Pier.2021.720p", SavePath = other, ContentPath = download });

        Assert.IsEmpty((await _service.ScanAsync()).Versions);
    }

    [TestMethod]
    public async Task A_library_file_seeding_from_the_seed_only_folder_is_still_known_to_seed()
    {
        var film = Write(_movies, Path.Combine("Night Pier (2021)", "Night Pier (2021).mkv"), "the bigger newer film");
        var download = Path.Combine(_seedOnly, "Night.Pier.2021.1080p.mkv");
        Directory.CreateDirectory(_seedOnly);
        Assert.IsNull(NativeHardlinks.CreateHardlink(film, download));
        Seeding(download);
        Write(Torrent("Night.Pier.2021.720p"), "Night.Pier.2021.720p.mkv", "older film");

        var group = (await _service.ScanAsync()).Versions.Single();

        Assert.HasCount(2, group.Versions);
        Assert.IsTrue(group.Versions.Single(version => version.InLibrary).Seeding);

        // Nothing seeds it any more: it still isn't offered for deleting.
        _client.Torrents.Clear();
        Assert.IsEmpty((await _service.ScanAsync()).ToDelete);
    }

    [TestMethod]
    public async Task A_deferred_title_waits_until_its_torrent_stops_seeding()
    {
        Write(_movies, @"Night Pier (2021)\Night Pier (2021).mkv", "the bigger newer film");
        var download = Write(Torrent("Night.Pier.2021.720p"), "Night.Pier.2021.720p.mkv", "older film");
        var torrent =
            new TorrentRecord
            {
                Name = "Night.Pier.2021.720p.mkv",
                ContentPath = download,
                Status = TorrentStatus.Seeding,
                SeedingTime = TimeSpan.FromDays(1),
                SeedTimeLimit = TimeSpan.FromDays(4)
            };
        _client.Torrents.Add(torrent);

        var group = (await _service.ScanAsync()).Versions.Single();
        var version = group.Versions.Single(candidate => !candidate.InLibrary);

        Assert.IsTrue(group.StillSeeding);
        Assert.AreEqual(TimeSpan.FromDays(3), version.SeedingLeft, "Four days to seed, one done.");

        _service.Defer(group);

        Assert.IsTrue(_service.IsDeferred(group));

        var stillSeeding = await _service.ScanAsync();

        Assert.IsTrue(_service.IsDeferred(stillSeeding.Versions.Single()), "Still seeding, so still waiting.");
        Assert.IsEmpty(stillSeeding.DoneWaiting);

        // Unreachable: nobody knows whether it's done, so it keeps waiting.
        _client.IsReachable = false;
        await _service.ScanAsync();
        Assert.HasCount(1, _service.Deferred);
        _client.IsReachable = true;

        torrent.Status = TorrentStatus.Stopped;

        var done = await _service.ScanAsync();
        var back = done.Versions.Single();

        Assert.IsFalse(_service.IsDeferred(back));
        Assert.IsEmpty(_service.Deferred);
        CollectionAssert.AreEqual(new[] { "Night Pier (2021)" }, done.DoneWaiting);

        var stopped = back.Versions.Single(candidate => !candidate.InLibrary);

        Assert.IsTrue(stopped.Seeding, "A stopped torrent still holds the file: remove it in the client first.");
        Assert.IsFalse(stopped.StillSeeding);
    }

    [TestMethod]
    public async Task Only_a_title_something_seeds_can_be_deferred_and_undo_brings_it_back()
    {
        Write(_movies, @"Night Pier (2021)\Night Pier (2021).mkv", "the bigger newer film");
        var download = Write(Torrent("Night.Pier.2021.720p"), "Night.Pier.2021.720p.mkv", "older film");

        var group = (await _service.ScanAsync()).Versions.Single();

        _service.Defer(group);

        Assert.IsEmpty(_service.Deferred, "Nothing seeds it: there's nothing to wait for.");

        _client.Torrents.Add(new TorrentRecord { Name = "Night.Pier.2021.720p.mkv", ContentPath = download, Status = TorrentStatus.Seeding });

        group = (await _service.ScanAsync()).Versions.Single();
        _service.Defer(group);
        _service.Defer(group);

        Assert.HasCount(1, _service.Deferred, "Deferring twice is once.");

        _service.UndoDefer(_service.Deferred.Single());

        Assert.IsFalse(_service.IsDeferred(group));
    }

    [TestMethod]
    public void Seeding_left_is_the_clients_estimate_while_it_seeds_else_what_is_left_of_its_time_limit()
    {
        Assert.AreEqual(
            TimeSpan.FromHours(5),
            new TorrentRecord { Status = TorrentStatus.Seeding, TimeLeft = TimeSpan.FromHours(5), SeedTimeLimit = TimeSpan.FromDays(9) }.SeedingLeft);

        Assert.AreEqual(
            TimeSpan.FromDays(2),
            new TorrentRecord { Status = TorrentStatus.Queued, SeedingTime = TimeSpan.FromDays(1), SeedTimeLimit = TimeSpan.FromDays(3) }.SeedingLeft);

        Assert.AreEqual(
            TimeSpan.Zero,
            new TorrentRecord { Status = TorrentStatus.Queued, SeedingTime = TimeSpan.FromDays(5), SeedTimeLimit = TimeSpan.FromDays(3) }.SeedingLeft);

        Assert.IsNull(new TorrentRecord { Status = TorrentStatus.Seeding, SeedRatioLimit = 2 }.SeedingLeft, "No time limit and no estimate: unknown.");
    }

    [TestMethod]
    public async Task A_version_whose_other_name_is_in_the_Recycle_Bin_still_goes_to_Quarantine()
    {
        // A swap sent the old library file (a hardlink of this download) to the Recycle Bin.
        Write(_movies, @"Night Pier (2021)\Night Pier (2021) x265.mkv", "the smaller swapped-in film");
        var download = Write(Torrent("Night.Pier.2021.1080p"), "Night.Pier.2021.1080p.mkv", "the bigger old film");
        var bin = Path.Combine(Folder, "$Recycle.Bin", "S-1-5-18");
        Directory.CreateDirectory(bin);
        Assert.IsNull(NativeHardlinks.CreateHardlink(download, Path.Combine(bin, "$RABC123.mkv")));

        var group = (await _service.ScanAsync()).Versions.Single();
        var done = await _service.RemoveVersionAsync(group, group.Versions.Single(version => !version.InLibrary));

        Assert.AreEqual(1, done.Done, string.Join("; ", done.Skipped) + done.Error);
        Assert.AreEqual(download, _quarantine.Files.Single());
        StringAssert.Contains(done.Note, "Recycle Bin");
    }

    [TestMethod]
    public async Task A_version_with_another_name_somewhere_else_is_left_alone()
    {
        Write(_movies, @"Night Pier (2021)\Night Pier (2021) x265.mkv", "the smaller film");
        var download = Write(Torrent("Night.Pier.2021.1080p"), "Night.Pier.2021.1080p.mkv", "the bigger film");
        var elsewhere = Path.Combine(Folder, "Elsewhere");
        Directory.CreateDirectory(elsewhere);
        Assert.IsNull(NativeHardlinks.CreateHardlink(download, Path.Combine(elsewhere, "kept.mkv")));

        var group = (await _service.ScanAsync()).Versions.Single();
        var done = await _service.RemoveVersionAsync(group, group.Versions.Single(version => !version.InLibrary));

        Assert.AreEqual(0, done.Done);
        StringAssert.Contains(done.Skipped.Single(), "kept.mkv");
        Assert.IsTrue(File.Exists(download));
    }

    [TestMethod]
    public async Task A_torrent_seeding_a_folder_holds_only_its_own_files()
    {
        var folder = Path.Combine(_movies, "Night Pier (2021)");
        var seeded = Write(_movies, @"Night Pier (2021)\Night Pier (2021) - 1080p.mkv", "the seeded film, bigger");
        var added = Write(_movies, @"Night Pier (2021)\Night Pier (2021) - 720p.mkv", "added later");

        _client.Torrents.Add(new TorrentRecord { Name = "Night Pier (2021)", TorrentHash = "h1", SavePath = _movies, ContentPath = folder });
        _client.Files["h1"] = [(new TorrentContentFile(@"Night Pier (2021)\Night Pier (2021) - 1080p.mkv", 23), [])];

        var group = (await _service.ScanAsync()).Versions.Single();

        Assert.IsTrue(group.Versions.Single(version => version.Path == seeded).Seeding);
        Assert.IsFalse(group.Versions.Single(version => version.Path == added).Seeding, "Not in the torrent's file list.");

        Assert.AreEqual(0, (await _service.RemoveVersionAsync(group, group.Versions.Single(version => version.Path == seeded))).Done);
        Assert.AreEqual(1, (await _service.RemoveVersionAsync(group, group.Versions.Single(version => version.Path == added))).Done);
        Assert.IsFalse(File.Exists(added));
    }

    [TestMethod]
    public async Task Two_library_versions_keep_one_and_never_the_last()
    {
        Write(_movies, @"Night Pier (2021)\Night Pier (2021) - 1080p.mkv", "the bigger film");
        Write(_movies, @"Night Pier 2021\Night.Pier.2021.720p.mkv", "small film");

        var group = (await _service.ScanAsync()).Versions.Single();

        Assert.AreEqual(1, (await _service.RemoveVersionAsync(group, group.Versions[1])).Done);

        var last = await _service.RemoveVersionAsync(group, group.Versions[0]);

        Assert.AreEqual(0, last.Done);
        Assert.IsTrue(File.Exists(group.Versions[0].Path), "The only one left stays.");
    }

    [TestMethod]
    public async Task Extras_and_trailers_are_not_versions()
    {
        Write(_movies, @"Night Pier (2021)\Night Pier (2021).mkv", "the film");
        Write(_movies, @"Night Pier (2021)\Night Pier (2021)-trailer.mkv", "a trailer");
        Write(_movies, @"Night Pier (2021)\Featurettes\Making of.mkv", "making of");
        Write(_movies, @"Night Pier (2021)\Interview with the director.mkv", "an interview");

        Assert.IsEmpty((await _service.ScanAsync()).Versions);
    }

    [TestMethod]
    public async Task Same_named_shows_with_different_years_are_not_versions()
    {
        Write(_tv, @"Night Shift (2001)\Season 01\Night Shift (2001) - S01E02.mkv", "the original's episode");
        Write(_tv, @"Night Shift (2026)\Season 01\Night Shift (2026) - S01E02.mkv", "the remake's episode, bigger");

        Assert.IsEmpty((await _service.ScanAsync()).Versions);
    }

    [TestMethod]
    public async Task Shows_you_keep_apart_stop_being_compared_and_can_be_compared_again()
    {
        var other = Path.Combine(Folder, "o", "TV");

        Write(_tv, @"Night Shift\Season 01\Night Shift (2026) S01E02 (1080p WEB-DL).mkv", "the remake's episode, bigger");
        Write(_tv, @"Night Shift\Season 01\Night Shift S01E02 Rerun (720p).mkv", "the remake again");
        Write(other, @"Night Shift\Season 1\Night Shift S01E02 Pilot [1080p x265].mkv", "the original's");
        Write(other, @"Night Shift\Season 1\Night Shift S01E03 Rounds [1080p x265].mkv", "the original's next");
        Write(_tv, @"Night Shift\Season 01\Night Shift (2026) S01E03 (1080p WEB-DL).mkv", "the remake's next");

        var service = WithLibrary(other);
        var result = await service.ScanAsync();

        Assert.HasCount(2, result.Versions, "A year on one side only: same show until you say otherwise.");

        var folders = result.Versions.SelectMany(group => group.Versions).Select(version => CopiesService.ShowFolderOf(version.Path)).Distinct().ToList();
        Assert.HasCount(2, folders);

        service.KeepApart("Night Shift", folders);

        var episode = service.Last!.Versions.Single();
        Assert.HasCount(2, episode.Versions, "Two versions in the same show folder are still versions.");
        Assert.IsTrue(episode.Versions.All(version => CopiesService.ShowFolderOf(version.Path) == CopiesService.ShowFolderOf(episode.Versions[0].Path)));

        Assert.HasCount(1, (await service.ScanAsync()).Versions, "Kept apart in the next check too.");

        var reloaded = WithLibrary(other);
        Assert.HasCount(1, reloaded.KeptApart, "Remembered.");

        reloaded.UndoKeptApart(reloaded.KeptApart[0]);
        Assert.HasCount(2, (await reloaded.ScanAsync()).Versions);
    }

    [TestMethod]
    public async Task Ignoring_a_whole_show_lasts_through_renames_and_new_versions_until_undone()
    {
        var other = Path.Combine(Folder, "o", "TV");

        var first = Write(_tv, @"Night Shift\Season 01\Night Shift S01E01 (1080p WEB-DL).mkv", "the first, from the web");
        Write(other, @"Night Shift\Season 1\Night Shift S01E01 [480p DVD].mkv", "the first, dvd");
        Write(_tv, @"Night Shift\Season 01\Night Shift S01E02 (1080p WEB-DL).mkv", "the second, from the web");
        Write(_torrents, @"TV\Night.Shift.S01E02.480p\Night.Shift.S01E02.480p.mkv", "the second");
        Write(_tv, @"Static Dreams\Season 01\Static Dreams S01E01 (1080p).mkv", "another show, bigger");
        Write(other, @"Static Dreams\Season 1\Static Dreams S01E01 (480p).mkv", "another show");

        var service = WithLibrary(other);
        var result = await service.ScanAsync();

        Assert.HasCount(3, result.Versions);

        service.IgnoreAll("Night Shift", result.Versions.Where(group => group.Title == "Night Shift").ToList());

        Assert.AreEqual("Static Dreams", service.Last!.Versions.Single().Title, "Gone from the list straight away.");

        // A rename, another version, and an episode that wasn't there before.
        File.Move(first, first.Replace("(1080p WEB-DL)", "- Web"));
        Write(other, @"Night Shift\Season 1\Night Shift S01E01 [VHS].mkv", "the first, off a tape");
        Write(_tv, @"Night Shift\Season 01\Night Shift S01E03 (1080p WEB-DL).mkv", "the third, from the web");
        Write(other, @"Night Shift\Season 1\Night Shift S01E03 [480p DVD].mkv", "the third, dvd");

        var reloaded = WithLibrary(other);
        result = await reloaded.ScanAsync();

        CollectionAssert.AreEquivalent(
            new[] { "Night Shift - S01E03", "Static Dreams - S01E01" },
            result.Versions.Select(group => group.DisplayTitle).ToList(),
            "Only an episode that wasn't ignored is listed.");
        Assert.IsTrue(result.MatchedDownloads.Any(name => name.EndsWith("Night.Shift.S01E02.480p.mkv")), "Its download doesn't move to Not in your library.");

        reloaded.IgnoreAll("Night Shift", result.Versions.Where(group => group.Title == "Night Shift").ToList());

        Assert.HasCount(3, reloaded.IgnoredVersions.Single().Identities, "One entry for the show.");

        reloaded.UndoIgnoreAll(reloaded.IgnoredVersions.Single());

        Assert.HasCount(4, (await reloaded.ScanAsync()).Versions);
        Assert.IsEmpty(WithLibrary(other).IgnoredVersions, "Undoing is remembered.");
    }

    [TestMethod]
    public async Task A_song_on_two_discs_of_an_album_is_not_a_version_and_a_single_can_be_kept_apart()
    {
        var music = Path.Combine(Folder, "c", "Music");
        var catalog = new MediaCatalogService();

        void Song(string relative, string title, string content)
        {
            var path = Write(music, relative, content);

            catalog.AddAsset(new MediaAsset
            {
                MediaType = MediaType.Music, Title = title, Author = "Paper Lanterns", CanonicalPath = path, FileSizeBytes = content.Length
            });
        }

        // One album: the song on disc 1 and again on the bonus disc.
        Song(@"Paper Lanterns\Best Of\1-03 Glow.mp3", "Glow", "the album take");
        Song(@"Paper Lanterns\Best Of\3-14 Glow.mp3", "Glow", "the live take, longer");
        // A real second copy on the same album.
        Song(@"Paper Lanterns\Best Of\1-05 Drift.mp3", "Drift", "drift");
        Song(@"Paper Lanterns\Best Of\1-05 Drift (1).mp3", "Drift", "drift");
        // The single, and the same song on another album.
        Song(@"Paper Lanterns\Ember - Single\01 Ember.mp3", "Ember", "the single");
        Song(@"Paper Lanterns\Best Of\CD2\04 Ember.mp3", "Ember", "the album's, bigger");

        var settings =
            new DriveSettings(
                new SimplifiarrSettings
                {
                    DriveProfiles = [new DriveProfile { Name = "C", DownloadPath = _torrents, MusicLibraryPath = music }]
                });

        var history = new HistoryService(settings);
        var hardlinks = new HardlinkService();
        var inventory = new FileInventoryCacheService(new FileScannerService());
        var downloads = new DownloadCleanupService(settings, inventory, _client, hardlinks, history, new ReleaseParser(), _quarantine);

        var service =
            new CopiesService(
                settings, inventory, _client, new ReleaseParser(), downloads, history,
                catalog: catalog, duplicates: new DuplicateAssetAnalysisService(hardlinks))
            {
                VersionMinimumBytes = 1,
                ListingMaxAge = TimeSpan.Zero
            };

        var result = await service.ScanAsync();

        CollectionAssert.AreEquivalent(new[] { "Drift", "Ember" }, result.Versions.Select(group => group.Title).ToList(), "Disc 1 and disc 3 of one album are both meant to be there.");

        var ember = result.Versions.Single(group => group.Title == "Ember");
        var albums = ember.Versions.Select(version => CopiesService.AlbumFolderOf(version.Path)).Distinct().ToList();

        Assert.HasCount(2, albums, "A disc folder belongs to its album.");

        service.KeepApart("Ember - Single + Best Of", albums);

        Assert.AreEqual("Drift", service.Last!.Versions.Single().Title);
        Assert.AreEqual("Drift", (await service.ScanAsync()).Versions.Single().Title);
    }

    // The test's service with a second TV library on another "drive".
    private CopiesService WithLibrary(string otherTv)
    {
        Directory.CreateDirectory(otherTv);

        var settings =
            new DriveSettings(
                new SimplifiarrSettings
                {
                    DriveProfiles =
                    [
                        new DriveProfile { Name = "C", DownloadPath = _torrents, MovieLibraryPath = _movies, TvLibraryPath = _tv },
                        new DriveProfile { Name = "O", TvLibraryPath = otherTv }
                    ]
                });

        var history = new HistoryService(settings);
        var hardlinks = new HardlinkService();
        var inventory = new FileInventoryCacheService(new FileScannerService());
        var downloads = new DownloadCleanupService(settings, inventory, _client, hardlinks, history, new ReleaseParser(), _quarantine);

        return new CopiesService(settings, inventory, _client, new ReleaseParser(), downloads, history, quarantine: _quarantine)
        {
            VersionMinimumBytes = 1,
            ListingMaxAge = TimeSpan.Zero
        };
    }

    [TestMethod]
    public async Task Episodes_match_with_or_without_the_show_year()
    {
        Write(_tv, @"Static Dreams (2017)\Season 01\Static Dreams (2017) - S01E02 - Pilot.mkv", "the episode, bigger");
        var download = Write(_torrents, @"TV\Static.Dreams.S01E02.720p\Static.Dreams.S01E02.720p.mkv", "smaller");

        var group = (await _service.ScanAsync()).Versions.Single();

        Assert.AreEqual(MediaType.TvEpisode, group.MediaType);
        Assert.AreEqual("Static Dreams - S01E02", group.DisplayTitle);
        Assert.IsTrue(group.Versions.Any(version => version.DownloadNames.Contains(download)));
    }

    [TestMethod]
    public async Task A_download_the_library_doesnt_have_is_left_for_Hardlinks()
    {
        var download = Write(Torrent("Never.Imported.2020"), "Never.Imported.2020.mkv", "a film");

        var result = await _service.ScanAsync();

        Assert.IsEmpty(result.ToDelete);
        Assert.IsEmpty(result.Versions);
        Assert.DoesNotContain(download, result.MatchedDownloads);
    }

    [TestMethod]
    public async Task Nothing_is_offered_for_deleting_when_the_client_cant_be_reached()
    {
        Write(_movies, @"Night Pier (2021)\Night Pier (2021).mkv", "the film");
        Write(Torrent("Night.Pier.2021.1080p"), "Night.Pier.2021.1080p.mkv", "the film");
        _client.IsReachable = false;

        var result = await _service.ScanAsync();

        Assert.IsFalse(result.ClientReachable);
        Assert.IsEmpty(result.ToDelete);
        Assert.HasCount(1, result.ToLink, "Linking keeps both names, so it is safe either way.");
    }

    [TestMethod]
    public async Task A_folder_with_only_leftovers_is_deleted_whole()
    {
        var folder = Torrent("Old Download");
        Write(folder, "film.srt", "subs");
        Write(folder, "film.nfo", "info");

        var leftover = (await _service.ScanAsync()).ToDelete.Single();

        Assert.AreEqual(DownloadLeftoverKind.LeftoversOnly, leftover.Kind);
        Assert.AreEqual(1, (await _service.DeleteAsync([leftover])).Done);
        Assert.IsFalse(Directory.Exists(folder));
    }

    [TestMethod]
    public async Task A_library_folder_holding_the_downloads_folder_never_pairs_a_file_with_itself()
    {
        // The movie library set to the whole drive, downloads inside it.
        var drive = Path.Combine(Folder, "d");
        var downloads = Path.Combine(drive, "downloads");
        var film = Write(drive, @"Night Pier (2021)\Night Pier (2021).mkv", "same-bytes");
        Write(downloads, @"Night.Pier.2021.1080p\Night.Pier.2021.1080p.mkv", "same-bytes");
        Write(downloads, @"Other.Film.2022.1080p\Other.Film.2022.1080p.mkv", "not in the library");

        var settings =
            new DriveSettings(
                new SimplifiarrSettings
                {
                    DriveProfiles = [new DriveProfile { Name = "D", DownloadPath = downloads, MovieLibraryPath = drive }]
                });

        var history = new HistoryService(settings);
        var inventory = new FileInventoryCacheService(new FileScannerService());

        var service =
            new CopiesService(
                settings,
                inventory,
                _client,
                new ReleaseParser(),
                new DownloadCleanupService(settings, inventory, _client, new HardlinkService(), history, new ReleaseParser(), _quarantine),
                history)
            {
                VersionMinimumBytes = 1,
                ListingMaxAge = TimeSpan.Zero
            };

        var result = await service.ScanAsync();

        // The real copy is found, and the download the library doesn't have isn't a copy of itself.
        var leftover = result.ToDelete.Single();
        Assert.AreEqual(film, leftover.Media.Single().LibraryPath);
        Assert.IsEmpty(result.Versions);
    }

    [TestMethod]
    public async Task Daily_episodes_are_told_apart_by_their_date()
    {
        Write(_tv, @"Late Desk\Season 31\Late.Desk.2026.11.16.Guest.One.720p.WEB.mkv", "one episode");
        Write(_tv, @"Late Desk\Season 31\Late.Desk.2026.11.18.Guest.Two.720p.WEB.mkv", "another episode");
        Write(_tv, @"Late Desk\Season 31\Late.Desk.2026.11.18.Guest.Two.1080p.WEB.mkv", "the same episode, bigger");

        var group = (await _service.ScanAsync()).Versions.Single();

        Assert.AreEqual("tv|latedesk|d|2026-11-18", group.Identity, "Only the two of the 18th are versions of each other.");
        Assert.AreEqual(MediaType.TvEpisode, group.MediaType);
        StringAssert.EndsWith(group.DisplayTitle, "2026-11-18");
    }

    [TestMethod]
    public void A_tv_library_never_holds_movies()
    {
        var parser = new ReleaseParser();

        Assert.IsNull(CopiesService.VideoIdentity(parser, @"X:\TV\Night Pier (2021)\Night Pier (2021).mkv", true, CopiesService.LibraryKind.Tv));
        Assert.AreEqual("movie|nightpier|2021", CopiesService.VideoIdentity(parser, @"X:\Movies\Night Pier (2021)\Night Pier (2021).mkv", true, CopiesService.LibraryKind.Movies));
    }

    [TestMethod]
    public void A_name_that_says_nothing_takes_its_folder_only_when_alone()
    {
        var parser = new ReleaseParser();
        var path = @"X:\Torrents\Night.Pier.2021.1080p\abc123.mkv";

        Assert.AreEqual("movie|nightpier|2021", CopiesService.VideoIdentity(parser, path, onlyBigVideoInFolder: true));
        Assert.IsNull(CopiesService.VideoIdentity(parser, path, onlyBigVideoInFolder: false));
        Assert.AreEqual("movie|nightpier|2021|p2", CopiesService.VideoIdentity(parser, @"X:\Movies\Night Pier (2021)\Night Pier (2021) CD2.mkv", false));
    }
}
