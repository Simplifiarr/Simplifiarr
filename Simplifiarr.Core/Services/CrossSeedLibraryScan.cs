using System.Diagnostics;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>Where a whole-library search stands.</summary>
public enum LibraryScanState
{
    Running,
    Paused,
    Finished
}

/// <summary>What a whole-library search covers: films, TV, or one show (its folder).</summary>
public sealed record LibraryScanChoice(bool Movies, bool Tv, string? Show = null);

/// <summary>
/// A whole-library search: how far it has got, what it skipped and why, and
/// what it found. It is saved after every folder, so it survives a restart.
/// </summary>
public sealed record LibraryScanStatus(
    LibraryScanState State,
    string What,
    int Done,
    int Total,
    int Searched,
    int Covered,
    int Recent,
    int Gone,
    int Found,
    string? Current,
    string? Note,
    DateTime StartedUtc,
    TimeSpan? Left,
    DateTime? ResumeAfterUtc);

public partial class CrossSeedScanService
{
    private const string LibraryScanFileName = "cross-seed-library-scan.json";

    /// <summary>After the trackers stop answering, a search that resumes by itself waits this long.</summary>
    public static readonly TimeSpan RefusedWait = TimeSpan.FromHours(1);

    /// <summary>Waited before searching a folder again after a failed search.</summary>
    public TimeSpan RetryPause { get; set; } = TimeSpan.FromSeconds(30);

    private readonly ISonarrClient? _sonarr;
    private readonly IRadarrClient? _radarr;

    private LibraryRun? _library;

    public LibraryScanStatus? LibraryScan
    {
        get
        {
            lock (_sync)
            {
                return _library?.Status();
            }
        }
    }

    /// <summary>
    /// The folders a whole-library search goes through, in order: each film's
    /// folder, then each TV season (a show without season folders is searched
    /// as one). With a show chosen, only that show's seasons.
    /// </summary>
    public static List<LibraryFolder> LibraryScanFolders(SimplifiarrSettings settings, LibraryScanChoice choice)
    {
        var folders = new List<LibraryFolder>();

        if (!string.IsNullOrWhiteSpace(choice.Show))
        {
            var show = Path.TrimEndingDirectorySeparator(Path.GetFullPath(choice.Show));
            var root = Path.GetDirectoryName(show) ?? show;

            folders.AddRange(Seasons(new LibraryFolder(show, root)));

            return folders;
        }

        if (choice.Movies)
        {
            folders.AddRange(LibraryRoots(settings, profile => profile.MovieLibraryPath).SelectMany(TopFolders));
        }

        if (choice.Tv)
        {
            folders.AddRange(LibraryRoots(settings, profile => profile.TvLibraryPath).SelectMany(TopFolders).SelectMany(Seasons));
        }

        return folders;
    }

    /// <summary>Every show folder in the TV libraries, to search one show.</summary>
    public static List<LibraryFolder> ShowFolders(SimplifiarrSettings settings) =>
        LibraryRoots(settings, profile => profile.TvLibraryPath).SelectMany(TopFolders).OrderBy(folder => folder.Relative, StringComparer.OrdinalIgnoreCase).ToList();

    private static List<string> LibraryRoots(SimplifiarrSettings settings, Func<DriveProfile, string> path) =>
        settings.DriveProfiles
            .Where(profile => profile.Enabled)
            .Select(path)
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(Directory.Exists)
            .ToList();

    private static readonly EnumerationOptions FolderOptions =
        new() { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };

    private static IEnumerable<LibraryFolder> TopFolders(string root)
    {
        try
        {
            return Directory.EnumerateDirectories(root, "*", FolderOptions)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .Select(path => new LibraryFolder(path, root))
                .ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static IEnumerable<LibraryFolder> Seasons(LibraryFolder show)
    {
        List<LibraryFolder> seasons;

        try
        {
            seasons =
                Directory.EnumerateDirectories(show.Path, "*", FolderOptions)
                    .Where(path => SeasonFolder().IsMatch(Path.GetFileName(path)))
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .Select(path => new LibraryFolder(path, show.Root))
                    .ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            seasons = [];
        }

        return seasons.Count > 0 ? seasons : [show];
    }

    public async Task StartLibraryScanAsync(LibraryScanChoice choice)
    {
        var settings = await _settings.GetSettingsAsync();
        var folders = LibraryScanFolders(settings, choice);

        var what =
            !string.IsNullOrWhiteSpace(choice.Show) ? Path.GetFileName(Path.TrimEndingDirectorySeparator(choice.Show))
            : choice.Movies && choice.Tv ? "Films and TV"
            : choice.Movies ? "Films"
            : "TV";

        lock (_sync)
        {
            if (IsScanning)
            {
                return;
            }

            _library = new LibraryRun
            {
                What = what,
                StartedUtc = DateTime.UtcNow,
                State = LibraryScanState.Paused,
                Items = folders.Select(folder => new LibraryRun.Item { Path = folder.Path, Root = folder.Root }).ToList()
            };

            SaveLibrary();
        }

        if (folders.Count == 0)
        {
            lock (_sync)
            {
                _library.State = LibraryScanState.Finished;
                _library.Note = "There were no folders to search. Check the library folders in Settings.";

                SaveLibrary();
            }

            Changed?.Invoke();

            return;
        }

        await ResumeLibraryScanAsync();
    }

    public void PauseLibraryScan()
    {
        lock (_sync)
        {
            if (_library is { State: LibraryScanState.Running })
            {
                _library.PausedByYou = true;
            }

            _cancellation?.Cancel();
        }
    }

    /// <summary>Forgets a paused or finished whole-library search. The matches it found stay.</summary>
    public void ForgetLibraryScan()
    {
        lock (_sync)
        {
            if (_library is { State: LibraryScanState.Running })
            {
                return;
            }

            _library = null;

            SaveLibrary();
        }

        Changed?.Invoke();
    }

    public async Task ResumeLibraryScanAsync()
    {
        CancellationToken token;
        LibraryRun library;

        lock (_sync)
        {
            if (IsScanning || _library is null || _library.State == LibraryScanState.Finished)
            {
                return;
            }

            library = _library;

            IsScanning = true;

            _cancellation = new CancellationTokenSource();

            token = _cancellation.Token;

            library.State = LibraryScanState.Running;
            library.Note = null;
            library.ResumeAfterUtc = null;
            library.PausedByYou = false;

            SaveLibrary();
        }

        LastMessage = null;

        Changed?.Invoke();

        string? stopped = null;

        try
        {
            stopped = await RunLibraryAsync(library, token);
        }
        catch (Exception exception)
        {
            AppLog.Warn("Whole-library cross-seed search failed.", exception);

            stopped = $"The search failed: {exception.Message}";
        }

        lock (_sync)
        {
            if (library.Next >= library.Items.Count)
            {
                library.State = LibraryScanState.Finished;
                library.Note = null;
            }
            else
            {
                library.State = LibraryScanState.Paused;
                library.Note = library.PausedByYou ? "Paused." : stopped ?? "Stopped.";

                // Stopped by a problem, not by you: it may try again later by itself.
                if (!library.PausedByYou && stopped is not null)
                {
                    library.ResumeAfterUtc ??= DateTime.UtcNow + RefusedWait;
                }
            }

            SaveLibrary();
        }

        var status = LibraryScan!;

        Finish(
            status.State == LibraryScanState.Finished,
            status.State == LibraryScanState.Finished
                ? $"Whole-library search finished: {Summary(status)}"
                : $"Whole-library search paused at {status.Done} of {status.Total}. {status.Note} {Summary(status)}");
    }

    /// <summary>"N searched, N already seeding, ... N match(es) found."</summary>
    public static string Summary(LibraryScanStatus status)
    {
        var parts = new List<string> { $"{status.Searched} searched" };

        if (status.Covered > 0)
        {
            parts.Add($"{status.Covered} skipped because a torrent of them is already seeding");
        }

        if (status.Recent > 0)
        {
            parts.Add($"{status.Recent} skipped because they were searched lately");
        }

        if (status.Gone > 0)
        {
            parts.Add($"{status.Gone} gone from disk");
        }

        return string.Join(", ", parts) + $". {status.Found} match(es) found.";
    }

    // Null when it ran to the end or was paused; else why it stopped.
    private async Task<string?> RunLibraryAsync(LibraryRun library, CancellationToken token)
    {
        if (!_client.Capabilities.CanExportTorrentFiles || !_client.Capabilities.CanAddTorrents)
        {
            return $"Cross-seeding isn't supported with {_client.Name} yet.";
        }

        var allTorrents = await _client.TryGetTorrentsAsync();

        if (allTorrents is null)
        {
            return $"Couldn't reach {_client.Name}. Check its address and sign-in in Settings, under Connections.";
        }

        if (!await _prowlarr.TestConnectionAsync())
        {
            return "Couldn't reach Prowlarr. Check its address and API key in Settings, under Connections.";
        }

        var settings = await _settings.GetSettingsAsync();

        Report(library.Next, library.Items.Count, "Reading Sonarr and Radarr history...");

        var grabs = await ArrGrabsAsync();

        Report(library.Next, library.Items.Count, "Looking at what is already seeding...");

        var seeding = allTorrents.Where(IsSearchable).ToList();
        var seedingHashes = seeding.Select(torrent => torrent.TorrentHash).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seedingFiles = await SeedingFilesAsync(seeding, token);

        var recentSince = DateTime.UtcNow.AddDays(-Math.Max(0, settings.CrossSeedSkipRecentDays));
        var clock = Stopwatch.StartNew();
        var startedAt = library.Next;
        var searches = 0;
        var failedInARow = 0;

        while (library.Next < library.Items.Count)
        {
            if (token.IsCancellationRequested)
            {
                return null;
            }

            var item = library.Items[library.Next];
            var folder = new LibraryFolder(item.Path, item.Root);

            lock (_sync)
            {
                library.Current = folder.Relative;
                library.Left = library.Next > startedAt ? clock.Elapsed / (library.Next - startedAt) * (library.Items.Count - library.Next) : null;
            }

            Report(library.Next, library.Items.Count, folder.Relative);

            var why = SkipReason(folder, recentSince, seedingFiles, seedingHashes, grabs);

            if (why is not null)
            {
                lock (_sync)
                {
                    switch (why)
                    {
                        case Skip.Covered: library.Covered++; break;
                        case Skip.Recent: library.Recent++; break;
                        default: library.Gone++; break;
                    }

                    library.Next++;

                    SaveLibrary();
                }

                continue;
            }

            if (searches > 0 && SearchPause > TimeSpan.Zero)
            {
                await Task.Delay(SearchPause, token).ContinueWith(_ => { }, TaskScheduler.Default);

                if (token.IsCancellationRequested)
                {
                    return null;
                }
            }

            searches++;

            var name = ReleaseName(folder, grabs) ?? SearchName(folder);
            var before = Matches.Count;

            var result =
                await ScanTorrentsAsync(allTorrents, [FolderAsTorrent(folder.Path, name)], settings, automatic: false, single: false, token);

            if (token.IsCancellationRequested)
            {
                return null;
            }

            if (result.Failed > 0)
            {
                if (++failedInARow >= FailuresBeforeStopping)
                {
                    lock (_sync)
                    {
                        library.ResumeAfterUtc = DateTime.UtcNow + RefusedWait;
                    }

                    return $"Prowlarr's trackers stopped answering ({FailuresBeforeStopping} searches in a row failed); they may be limiting how often they can be searched.";
                }

                // Asked again in a moment; the folder isn't passed over.
                await Task.Delay(RetryPause, token).ContinueWith(_ => { }, TaskScheduler.Default);

                continue;
            }

            failedInARow = 0;

            lock (_sync)
            {
                library.Searched++;
                library.Found += Math.Max(0, Matches.Count - before);
                library.Next++;

                SaveLibrary();
            }
        }

        return null;
    }

    private enum Skip
    {
        Covered,
        Recent,
        Gone
    }

    private Skip? SkipReason(
        LibraryFolder folder,
        DateTime recentSince,
        HashSet<(uint, ulong)>? seedingFiles,
        HashSet<string> seedingHashes,
        Dictionary<string, List<ArrGrab>> grabs)
    {
        if (!Directory.Exists(folder.Path))
        {
            return Skip.Gone;
        }

        lock (_sync)
        {
            if (_history.Searched.TryGetValue(LibraryHash(folder.Path), out var at) && at >= recentSince)
            {
                return Skip.Recent;
            }
        }

        // Sonarr or Radarr fetched it as a torrent that's still seeding: the
        // ordinary search already looks for that one.
        var season = Season(folder);

        if (Grabs(folder, grabs).Any(grab => grab.TorrentHash is { } hash && seedingHashes.Contains(hash) && (season is null || grab.Season == season)))
        {
            return Skip.Covered;
        }

        // Its files are hardlinks of a seeding torrent's.
        if (seedingFiles is { Count: > 0 })
        {
            var big = MediaFiles(folder.Path);

            if (big.Count > 0 && big.All(path => NativeHardlinks.GetIdentity(path) is { } id && seedingFiles.Contains((id.VolumeSerialNumber, id.FileIndex))))
            {
                return Skip.Covered;
            }
        }

        return null;
    }

    // The files that make the folder what it is: the big ones, or all of them when none is big.
    private static List<string> MediaFiles(string folder)
    {
        try
        {
            var files =
                Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                    .Select(path => (Path: path, Size: Length(path)))
                    .Where(file => file.Size > 0)
                    .ToList();

            var big = files.Where(file => file.Size >= EpisodeSizedBytes).ToList();

            return (big.Count > 0 ? big : files).Select(file => file.Path).ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // Every file of every seeding torrent, by its identity on disk; null where that can't be told.
    private async Task<HashSet<(uint, ulong)>?> SeedingFilesAsync(List<TorrentRecord> seeding, CancellationToken token)
    {
        if (!NativeHardlinks.IsSupported)
        {
            return null;
        }

        var identities = new HashSet<(uint, ulong)>();

        foreach (var torrent in seeding)
        {
            if (token.IsCancellationRequested)
            {
                break;
            }

            try
            {
                var files =
                    File.Exists(torrent.ContentPath)
                        ? [torrent.ContentPath]
                        : (await _fileScanner.ScanAsync(torrent.ContentPath)).Select(file => file.FullPath).ToList();

                foreach (var file in files)
                {
                    if (Length(file) >= EpisodeSizedBytes && NativeHardlinks.GetIdentity(file) is { LinkCount: > 1 } id)
                    {
                        identities.Add((id.VolumeSerialNumber, id.FileIndex));
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        return identities;
    }

    // Sonarr's and Radarr's releases, by the film's or show's folder.
    private async Task<Dictionary<string, List<ArrGrab>>> ArrGrabsAsync()
    {
        var all = new List<ArrGrab>();

        if (_radarr is not null)
        {
            all.AddRange(await _radarr.GetGrabsAsync());
        }

        if (_sonarr is not null)
        {
            all.AddRange(await _sonarr.GetGrabsAsync());
        }

        return all
            .GroupBy(grab => FolderKey(grab.Folder), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(grab => grab.WhenUtc).ToList(), StringComparer.OrdinalIgnoreCase);
    }

    private static string FolderKey(string path) =>
        Path.TrimEndingDirectorySeparator(path.Replace('/', '\\')).ToLowerInvariant();

    private static int? Season(LibraryFolder folder) =>
        SeasonFolder().Match(Path.GetFileName(folder.Path)) is { Success: true } season ? int.Parse(season.Groups[1].Value) : null;

    // A season's releases are its show's.
    private static List<ArrGrab> Grabs(LibraryFolder folder, Dictionary<string, List<ArrGrab>> grabs)
    {
        var owner = Season(folder) is null ? folder.Path : Path.GetDirectoryName(folder.Path) ?? folder.Path;

        return grabs.TryGetValue(FolderKey(owner), out var found) ? found : [];
    }

    /// <summary>
    /// The name the folder's release had on its tracker, from Sonarr's or
    /// Radarr's history: the newest film release, or for a season the newest
    /// whole-season pack. Null when they don't know it; the folder's own
    /// name is searched for then.
    /// </summary>
    public string? ReleaseName(LibraryFolder folder, Dictionary<string, List<ArrGrab>> grabs)
    {
        var season = Season(folder);

        foreach (var grab in Grabs(folder, grabs))
        {
            var parsed = _releaseParser.Parse(grab.ReleaseName);

            if (season is null
                    ? parsed.Season is null && parsed.Episode is null
                    : parsed.Season == season && parsed.Episode is null && parsed.AirDate is null)
            {
                return grab.ReleaseName;
            }
        }

        return null;
    }

    /// <summary>
    /// Called once at start-up: a search that was running when the app
    /// stopped is paused, ready to resume.
    /// </summary>
    private void LoadLibrary()
    {
        _library = _dataFolder is null ? null : JsonFileStore.Load<LibraryRun>(Path.Combine(_dataFolder, LibraryScanFileName));

        if (_library is { State: LibraryScanState.Running })
        {
            _library.State = LibraryScanState.Paused;
            _library.Note = "Simplifiarr restarted while it was searching.";
            _library.ResumeAfterUtc = DateTime.UtcNow;

            SaveLibrary();
        }
    }

    // Under _sync.
    private void SaveLibrary()
    {
        if (_dataFolder is null)
        {
            return;
        }

        var path = Path.Combine(_dataFolder, LibraryScanFileName);

        if (_library is null)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }

            return;
        }

        JsonFileStore.Save(path, _library);
    }

    private sealed class LibraryRun
    {
        public string What { get; set; } = string.Empty;

        public LibraryScanState State { get; set; }

        public List<Item> Items { get; set; } = [];

        // The next folder to search; those before it are done.
        public int Next { get; set; }

        public int Searched { get; set; }

        public int Covered { get; set; }

        public int Recent { get; set; }

        public int Gone { get; set; }

        public int Found { get; set; }

        public string? Note { get; set; }

        public DateTime StartedUtc { get; set; }

        // When it may resume by itself, if that's switched on; null after you paused it.
        public DateTime? ResumeAfterUtc { get; set; }

        public bool PausedByYou { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public string? Current { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public TimeSpan? Left { get; set; }

        public LibraryScanStatus Status() =>
            new(State, What, Next, Items.Count, Searched, Covered, Recent, Gone, Found,
                State == LibraryScanState.Running ? Current : null, Note, StartedUtc,
                State == LibraryScanState.Running ? Left : null, PausedByYou ? null : ResumeAfterUtc);

        public sealed class Item
        {
            public string Path { get; set; } = string.Empty;

            public string Root { get; set; } = string.Empty;
        }
    }
}
