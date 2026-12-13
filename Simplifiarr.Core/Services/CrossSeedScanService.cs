using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

public partial class CrossSeedScanService : ICrossSeedScanService
{
    // Per torrent, only the closest-sized releases are worth downloading.
    private const int CandidatesPerTorrent = 20;

    // A release this much bigger or smaller than yours may still hold the
    // same media: other trackers add or drop an .nfo, subtitles, a sample.
    private const double SizeBand = 0.02;

    // A file of a season pack this big can be some tracker's one-episode
    // torrent; smaller ones are extras.
    private const long EpisodeSizedBytes = 50L * 1024 * 1024;

    // A release that wasn't a match isn't downloaded again for this long.
    private static readonly TimeSpan RememberRejected = TimeSpan.FromDays(30);

    private const string HistoryFileName = "cross-seed-history.json";
    private const string FoundFileName = "cross-seed-found.json";
    private const string FoundFolderName = "cross-seed-found";

    private readonly ITorrentClient _client;
    private readonly IProwlarrClient _prowlarr;
    private readonly IReleaseParser _releaseParser;
    private readonly IFileScannerService _fileScanner;
    private readonly IMediaCatalogService _catalog;
    private readonly IWholeTorrentCandidateService _wholeTorrent;
    private readonly ISettingsService _settings;

    // Null keeps everything in memory only (tests).
    private readonly string? _dataFolder;

    private readonly object _sync = new();

    private CancellationTokenSource? _cancellation;

    private List<CrossSeedScanResult> _matches = [];
    private List<string> _alreadyInClient = [];

    private readonly History _history;

    public CrossSeedScanService(
        ITorrentClient client,
        IProwlarrClient prowlarr,
        IReleaseParser releaseParser,
        IFileScannerService fileScanner,
        IMediaCatalogService catalog,
        IWholeTorrentCandidateService wholeTorrent,
        ISettingsService settings,
        string? dataFolder = null,
        ISonarrClient? sonarr = null,
        IRadarrClient? radarr = null)
    {
        _client = client;
        _prowlarr = prowlarr;
        _releaseParser = releaseParser;
        _fileScanner = fileScanner;
        _catalog = catalog;
        _wholeTorrent = wholeTorrent;
        _settings = settings;
        _dataFolder = dataFolder;
        _sonarr = sonarr;
        _radarr = radarr;

        _history = (_dataFolder is null ? null : JsonFileStore.Load<History>(Path.Combine(_dataFolder, HistoryFileName))) ?? new History();
        _matches = LoadFound();

        LoadLibrary();
    }

    public bool IsScanning { get; private set; }

    public CrossSeedScanProgress? Progress { get; private set; }

    public string? LastMessage { get; private set; }

    public bool LastSucceeded { get; private set; }

    /// <summary>Waited between searches when searching by itself, to go easy on the indexers.</summary>
    public TimeSpan SearchPause { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Waited between searches you started. Without it a search of every
    /// torrent asks the trackers dozens of times a second, and they start
    /// refusing.
    /// </summary>
    public TimeSpan ManualSearchPause { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>This many failed searches in a row and the trackers are taken to be refusing: the run stops.</summary>
    public const int FailuresBeforeStopping = 5;

    public DateTime? LastAutomaticUtc
    {
        get
        {
            lock (_sync)
            {
                return _history.LastAutomaticUtc;
            }
        }
    }

    public IReadOnlyList<CrossSeedScanResult> Matches
    {
        get
        {
            lock (_sync)
            {
                return _matches.ToList();
            }
        }
    }

    public IReadOnlyList<string> AlreadyInClient
    {
        get
        {
            lock (_sync)
            {
                return _alreadyInClient.ToList();
            }
        }
    }

    public event Action? Changed;

    public Task<List<ProwlarrIndexer>> GetIndexersAsync() =>
        _prowlarr.GetIndexersAsync();

    public Task ScanAsync(string? torrentHash = null, bool automatic = false) =>
        RunAsync(torrentHash, null, automatic);

    public Task ScanFolderAsync(string folder, string searchAs) =>
        RunAsync(null, FolderAsTorrent(folder, searchAs), false);

    /// <summary>
    /// A library folder in a torrent's place: searched for by
    /// <paramref name="searchAs"/>, its files the ones to prove against.
    /// </summary>
    public static TorrentRecord FolderAsTorrent(string folder, string searchAs)
    {
        long size = 0;

        try
        {
            size = File.Exists(folder)
                ? new FileInfo(folder).Length
                : new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return new TorrentRecord
        {
            TorrentHash = LibraryHash(folder),
            Name = searchAs.Trim(),
            ContentPath = folder,
            SavePath = Path.GetDirectoryName(folder) ?? folder,
            SizeBytes = size,
            Progress = 1,
            Status = TorrentStatus.Seeding
        };
    }

    /// <summary>What a library folder's searches are remembered under, as a torrent's are under its hash.</summary>
    public static string LibraryHash(string folder) =>
        "library:" + Path.GetFullPath(folder).ToLowerInvariant();

    /// <summary>A library folder that can be searched for, and the library it's in.</summary>
    public sealed record LibraryFolder(string Path, string Root)
    {
        public string Relative => System.IO.Path.GetRelativePath(Root, Path);
    }

    /// <summary>
    /// Every folder in every library one or two levels down: a film or a
    /// show, a season, an artist or an album.
    /// </summary>
    public static List<LibraryFolder> LibraryFolders(SimplifiarrSettings settings)
    {
        var roots =
            settings.DriveProfiles
                .Where(profile => profile.Enabled)
                .SelectMany(profile => new[]
                    {
                        profile.MovieLibraryPath, profile.TvLibraryPath, profile.BookLibraryPath,
                        profile.AudiobookLibraryPath, profile.MusicLibraryPath, profile.ComicLibraryPath
                    }
                    .Concat(profile.CustomFolders.Values.Select(folders => folders.LibraryPath)))
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(Directory.Exists)
                .ToList();

        var folders = new List<LibraryFolder>();
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };

        foreach (var root in roots)
        {
            try
            {
                foreach (var top in Directory.EnumerateDirectories(root, "*", options))
                {
                    folders.Add(new LibraryFolder(top, root));

                    try
                    {
                        folders.AddRange(Directory.EnumerateDirectories(top, "*", options).Select(inner => new LibraryFolder(inner, root)));
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        return folders;
    }

    /// <summary>
    /// What to ask the indexers for a library folder: "Artist - Album" for
    /// an album in its artist's folder, "Show S01" for a season, else the
    /// folder's own name.
    /// </summary>
    public static string SearchName(LibraryFolder folder)
    {
        var name = System.IO.Path.GetFileName(folder.Path);
        var parent = System.IO.Path.GetDirectoryName(folder.Path)!;

        if (string.Equals(System.IO.Path.TrimEndingDirectorySeparator(parent), folder.Root, StringComparison.OrdinalIgnoreCase))
        {
            return name;
        }

        var parentName = System.IO.Path.GetFileName(parent);

        if (SeasonFolder().Match(name) is { Success: true } season)
        {
            return $"{parentName} S{int.Parse(season.Groups[1].Value):00}";
        }

        return $"{parentName} - {name}";
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:season|series|staffel|saison)\s*(\d{1,2})$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex SeasonFolder();

    private async Task RunAsync(string? torrentHash, TorrentRecord? folder, bool automatic)
    {
        CancellationToken token;

        var single = !string.IsNullOrWhiteSpace(torrentHash) || folder is not null;

        lock (_sync)
        {
            if (IsScanning)
            {
                return;
            }

            IsScanning = true;

            _cancellation = new CancellationTokenSource();

            token = _cancellation.Token;

            // A full search by hand starts the list again; one torrent's
            // search, or one by itself, adds to it.
            if (!single && !automatic)
            {
                _matches = [];
                _alreadyInClient = [];

                SaveFound();
            }

            if (automatic)
            {
                _history.LastAutomaticUtc = DateTime.UtcNow;

                SaveHistory();
            }
        }

        LastMessage = null;

        Changed?.Invoke();

        try
        {
            if (!_client.Capabilities.CanExportTorrentFiles || !_client.Capabilities.CanAddTorrents)
            {
                Finish(false, $"Cross-seeding isn't supported with {_client.Name} yet.");

                return;
            }

            var allTorrents =
                await _client.TryGetTorrentsAsync();

            if (allTorrents is null)
            {
                Finish(
                    false,
                    $"Couldn't reach {_client.Name}. Check its address and sign-in in Settings, under Connections.");

                return;
            }

            if (!await _prowlarr.TestConnectionAsync())
            {
                Finish(
                    false,
                    "Couldn't reach Prowlarr. Check its address and API key in Settings, under Connections.");

                return;
            }

            var chosen =
                folder ?? (single
                    ? allTorrents.FirstOrDefault(torrent =>
                        string.Equals(torrent.TorrentHash, torrentHash, StringComparison.OrdinalIgnoreCase))
                    : null);

            if (single && chosen is null)
            {
                Finish(false, $"That torrent is no longer in {_client.Name}.");

                return;
            }

            if (folder is not null && string.IsNullOrWhiteSpace(folder.Name))
            {
                Finish(false, "Type what to search the indexers for.");

                return;
            }

            if (folder is not null && !IsSearchable(folder))
            {
                Finish(false, $"{folder.ContentPath} isn't there any more.");

                return;
            }

            if (chosen is not null && !IsSearchable(chosen))
            {
                Finish(false, $"{chosen.Name} can't be searched yet: its files must be on disk and {_client.Name} must have finished checking it.");

                return;
            }

            var settings = await _settings.GetSettingsAsync();

            var foundBefore = Matches.Count;
            var skippedBefore = AlreadyInClient.Count;

            var checkedCount =
                await ScanTorrentsAsync(
                    allTorrents,
                    chosen is null ? allTorrents : [chosen],
                    settings,
                    automatic,
                    single,
                    token);

            var found = Matches.Count - foundBefore;
            var skipped = AlreadyInClient.Count - skippedBefore;
            var tally = _tally;

            var message =
                chosen is not null
                    ? token.IsCancellationRequested
                        ? $"Search for {chosen.Name} stopped."
                        : $"Search for {chosen.Name} finished. {found} new match(es)."
                    : token.IsCancellationRequested
                        ? $"Search stopped after {checkedCount.Done} of {checkedCount.Total} torrent(s). {found} match(es) found so far."
                        : $"Search finished. {found} new match(es) across {checkedCount.Total} torrent(s).";

            // One search that found nothing: say what was asked and why nothing fitted.
            if (chosen is not null && found == 0 && !token.IsCancellationRequested && !checkedCount.Refused && checkedCount.Failed == 0)
            {
                message += " " + NothingFound(tally, chosen.SizeBytes);
            }

            if (checkedCount.Refused)
            {
                message =
                    $"Search stopped: Prowlarr's trackers stopped answering ({FailuresBeforeStopping} searches in a row failed). " +
                    $"They may be limiting how often they can be searched. {found} new match(es) so far; try again later.";
            }
            else if (checkedCount.Failed > 0)
            {
                message += $" {checkedCount.Failed} torrent(s) couldn't be searched because Prowlarr didn't answer; they'll be tried again next time.";
            }

            if (checkedCount.Recent > 0)
            {
                message += $" {checkedCount.Recent} torrent(s) searched in the last {settings.CrossSeedSkipRecentDays} day(s) were skipped.";
            }

            if (skipped > 0)
            {
                message +=
                    $" {skipped} result(s) were left out because that torrent is already in {_client.Name}.";
            }

            Finish(!token.IsCancellationRequested && !checkedCount.Refused && checkedCount.Failed == 0, message);
        }
        catch (Exception exception)
        {
            AppLog.Warn("Cross-seed scan failed.", exception);

            Finish(false, $"The search failed: {exception.Message}");
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            _cancellation?.Cancel();
        }
    }

    public async Task<CrossSeedAddSummary> AddAsync(
        IReadOnlyCollection<CrossSeedScanResult> matches,
        Action<string>? onProgress = null)
    {
        var settings =
            await _settings.GetSettingsAsync();

        var linked = 0;
        var failedToLink = 0;
        var added = 0;
        var failedToAdd = 0;
        var problems = new List<string>();

        void Problem(CrossSeedScanResult match, string why)
        {
            problems.Add($"{match.CandidateResult.Title}: {why}");
            AppLog.Warn($"Cross-seed {match.CandidateResult.Title} wasn't added: {why}");
        }

        var queue = matches.ToList();

        for (var index = 0; index < queue.Count; index++)
        {
            var match = queue[index];
            var justProven = false;

            if (match.NeedsRecheck)
            {
                onProgress?.Invoke($"Checking {match.CandidateResult.Title} again...");

                // Found before a restart: prove it against the same files now.
                var again =
                    await _wholeTorrent.EvaluateAsync(
                        match.CandidateMetadata,
                        match.Match.EntryMatches.Select(entry => entry.ResolvedPath).ToList(),
                        _catalog.GetAssets(),
                        settings.CrossSeedAllowExtras);

                if (!again.IsMatch)
                {
                    failedToLink++;
                    Problem(match, "its files no longer match it.");

                    continue;
                }

                match.Match = again;
                match.NeedsRecheck = false;
                justProven = true;
            }

            // Every piece is checked once more against the file first (unless
            // that was just done), so a large one takes a while.
            onProgress?.Invoke(justProven
                ? $"Linking {match.CandidateResult.Title}..."
                : $"Checking {match.CandidateResult.Title} against your files, then linking it (a large one takes a few minutes)...");

            var result =
                await _wholeTorrent.CommitAsync(
                    match.CandidateMetadata,
                    match.Match,
                    match.CandidateTorrentBytes,
                    settings.CrossSeedTorrentStoragePath,
                    justProven);

            if (!result.Success)
            {
                failedToLink++;
                Problem(match, result.FailureReason ?? "it couldn't be linked.");

                continue;
            }

            linked++;

            lock (_sync)
            {
                _matches.Remove(match);

                SaveFound();
            }

            onProgress?.Invoke($"Adding {match.CandidateResult.Title} to {_client.Name}...");

            var addResult =
                await _client.AddTorrentAsync(
                    match.CandidateTorrentBytes,
                    result.OutputRoot ?? settings.CrossSeedTorrentStoragePath);

            if (addResult.Success)
            {
                added++;

                // The client reads every byte of it to check it. Reading the
                // next one at the same time makes both crawl on the same drive.
                if (index < queue.Count - 1)
                {
                    onProgress?.Invoke($"Waiting for {_client.Name} to finish checking {match.CandidateResult.Title}...");

                    await WaitWhileCheckingAsync(match.CandidateMetadata.InfoHashHex);
                }
            }
            else
            {
                failedToAdd++;
                Problem(match, $"{_client.Name} didn't take it ({addResult.ErrorMessage ?? "no reason given"}).");
            }
        }

        Changed?.Invoke();

        return new CrossSeedAddSummary(linked, failedToLink, added, failedToAdd) { Problems = problems };
    }

    /// <summary>How often the client is asked whether it has finished checking a torrent just added.</summary>
    public TimeSpan CheckingPoll { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Longest wait for the client to check one torrent before going on anyway.</summary>
    public static readonly TimeSpan LongestCheckingWait = TimeSpan.FromHours(1);

    // Until the client has finished checking the torrent (or it can't be told).
    private async Task WaitWhileCheckingAsync(string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash) || CheckingPoll <= TimeSpan.Zero)
        {
            return;
        }

        var until = DateTime.UtcNow + LongestCheckingWait;
        var seen = false;
        var unseen = 0;

        while (DateTime.UtcNow < until)
        {
            await Task.Delay(CheckingPoll);

            var torrent =
                (await _client.TryGetTorrentsAsync())?
                    .FirstOrDefault(item => new[] { item.TorrentHash, item.InfoHashV1, item.InfoHashV2 }.Contains(hash, StringComparer.OrdinalIgnoreCase));

            if (torrent is null)
            {
                // Not listed yet, or the client can't be reached: give it a little while.
                if (seen || ++unseen >= 6)
                {
                    return;
                }

                continue;
            }

            seen = true;

            if (torrent.Status is not (TorrentStatus.Checking or TorrentStatus.Preparing or TorrentStatus.Queued))
            {
                return;
            }
        }
    }

    public void Dismiss(IReadOnlyCollection<CrossSeedScanResult> matches)
    {
        lock (_sync)
        {
            foreach (var match in matches)
            {
                if (_matches.Remove(match))
                {
                    // Not offered again by the next search.
                    _history.Rejected[RejectionKey(match.CandidateResult)] = DateTime.UtcNow;
                }
            }

            SaveFound();
            SaveHistory();
        }

        Changed?.Invoke();
    }

    /// <summary>What the last run's searches turned up, to explain a search that found nothing.</summary>
    public sealed record SearchTally(IReadOnlyList<string> Queries, int Results, int SameSize, int Trackers, bool NoTracker);

    private SearchTally _tally = new([], 0, 0, 0, false);

    private List<CrossSeedNearMiss> _nearMisses = [];

    public IReadOnlyList<CrossSeedNearMiss> NearMisses
    {
        get
        {
            lock (_sync)
            {
                return _nearMisses.ToList();
            }
        }
    }

    /// <summary>
    /// Why a release the right size isn't your files, from its files' sizes
    /// against yours: another release of the same thing (each file a little
    /// off), files you haven't got, or the same sizes but other contents.
    /// </summary>
    public static string WhyNotYours(TorrentMetadata torrent, IReadOnlyCollection<long> yours, string? failure)
    {
        var entries =
            torrent.IsSingleFile || torrent.Files.Count == 0
                ? [new TorrentFileEntry { PathSegments = [torrent.Name], LengthBytes = torrent.TotalLengthBytes }]
                : torrent.Files;

        var media = entries.Where(entry => entry.LengthBytes > 0 && !WholeTorrentCandidateService.IsSmallExtra(entry)).ToList();

        if (media.Count == 0)
        {
            return failure ?? "It has nothing to check against your files.";
        }

        var exact = media.Count(entry => yours.Contains(entry.LengthBytes));
        var close = media.Count(entry => !yours.Contains(entry.LengthBytes) && yours.Any(size => Math.Abs(size - entry.LengthBytes) <= size / 100));
        var other = media.Count - exact - close;
        var files = media.Count == 1 ? "its file" : $"its {media.Count} files";

        if (exact == media.Count)
        {
            return media.Count == 1
                ? "Its file is exactly the size of yours, but the contents differ (yours may have been re-tagged or changed since it was downloaded)."
                : $"All {media.Count} of its files are exactly the size of yours, but the contents differ (yours may have been re-tagged or changed since they were downloaded).";
        }

        if (close == media.Count)
        {
            return $"Another release of the same thing: {files} are each a few KB or MB off yours (another group's copy), so none is byte for byte yours.";
        }

        var parts = new List<string>();

        if (exact > 0)
        {
            parts.Add($"{exact} of {media.Count} files are exactly the size of yours");
        }

        if (close > 0)
        {
            parts.Add($"{close} {(close == 1 ? "is" : "are")} slightly off (another release's copy)");
        }

        if (other > 0)
        {
            var named = string.Join(", ", media.Where(entry => !yours.Any(size => Math.Abs(size - entry.LengthBytes) <= size / 100)).Take(3).Select(entry => entry.PathSegments.LastOrDefault() ?? entry.RelativePath));

            parts.Add($"{other} {(other == 1 ? "doesn't" : "don't")} match any of yours by size ({named}{(other > 3 ? ", ..." : null)})");
        }

        return string.Join("; ", parts) + ".";
    }

    /// <summary>Why one search found nothing to add, in a sentence.</summary>
    public static string NothingFound(SearchTally tally, long bytes)
    {
        var asked = string.Join(" and ", tally.Queries.Select(query => $"\"{query}\""));

        return tally.NoTracker ? "None of the ticked trackers carries this kind of thing, so none was asked."
            : tally.Queries.Count == 0 ? "There was nothing to search for."
            : tally.Results == 0 ? $"The trackers had nothing for {asked}."
            : tally.SameSize == 0 ? $"The trackers had {tally.Results} result(s) for {asked}, but none the size of your files ({SizeFormatter.FormatBytes(bytes)}), so none can be the same files."
            : $"{tally.SameSize} of {tally.Results} result(s) for {asked} were the right size, but their files aren't exactly yours: see why below.";
    }

    private async Task<(int Done, int Total, int Recent, int Failed, bool Refused)> ScanTorrentsAsync(
        List<TorrentRecord> allTorrents,
        IReadOnlyCollection<TorrentRecord> toSearch,
        SimplifiarrSettings settings,
        bool automatic,
        bool single,
        CancellationToken token)
    {
        _tally = new SearchTally([], 0, 0, 0, settings.CrossSeedNoTrackers);

        lock (_sync)
        {
            _nearMisses = [];
        }

        var searchable =
            toSearch
                .Where(IsSearchable)
                .ToList();

        // By itself, a torrent searched lately waits its turn.
        var recentSince = DateTime.UtcNow.AddDays(-Math.Max(0, settings.CrossSeedSkipRecentDays));

        var torrents =
            automatic
                ? searchable.Where(torrent => !SearchedSince(torrent, recentSince)).ToList()
                : searchable;

        var recent = searchable.Count - torrents.Count;

        // Torrents that would be searched for alike are searched once, together.
        var groups =
            torrents
                .GroupBy(
                    torrent => string.Join('\n', Queries(torrent)),
                    StringComparer.OrdinalIgnoreCase)
                .ToList();

        var catalogAssets =
            _catalog.GetAssets();

        // Every torrent in the client, whatever its state. A release with
        // one of these hashes is a torrent you already have (including one
        // just cross-seeded that is still checking), not a new one.
        var knownHashes =
            allTorrents
                .SelectMany(torrent => new[] { torrent.TorrentHash, torrent.InfoHashV1, torrent.InfoHashV2 })
                .Where(hash => !string.IsNullOrWhiteSpace(hash))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Matches now in the client have been added another way.
        lock (_sync)
        {
            if (_matches.RemoveAll(match => match.CandidateMetadata.InfoHashHex is { } hash && knownHashes.Contains(hash)) > 0)
            {
                SaveFound();
            }
        }

        // Every tracker unticked: nothing is asked.
        if (settings.CrossSeedNoTrackers)
        {
            return (0, torrents.Count, recent, 0, false);
        }

        var chosenIds =
            settings.CrossSeedIndexerIds.Count > 0 ? settings.CrossSeedIndexerIds.ToList() : null;

        // What each ticked tracker carries, so a film isn't asked of a music
        // tracker. When Prowlarr doesn't list them, every ticked one is asked.
        var chosen =
            torrents.Count == 0
                ? []
                : (await _prowlarr.GetIndexersAsync())
                    .Where(indexer => indexer.Enabled && (chosenIds is null || chosenIds.Contains(indexer.Id)))
                    .ToList();

        var asked = new List<string>();
        var results = 0;
        var sameSize = 0;
        var noTrackers = false;

        var done = 0;
        var searches = 0;
        var failed = 0;
        var failedInARow = 0;
        var refused = false;

        foreach (var group in groups)
        {
            if (token.IsCancellationRequested)
            {
                break;
            }

            Report(done, torrents.Count, group.First().Name);

            // The files of every torrent of this title are fair sources for
            // any release of it, not just the one whose search found it.
            var ownFiles = new List<string>();

            foreach (var torrent in group)
            {
                try
                {
                    // A single-file torrent's content is the file itself,
                    // not a folder to walk.
                    if (File.Exists(torrent.ContentPath))
                    {
                        ownFiles.Add(torrent.ContentPath);
                    }

                    ownFiles.AddRange(
                        (await _fileScanner.ScanAsync(torrent.ContentPath))
                            .Select(file => file.FullPath));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // The library and the title's other torrents may still
                    // supply the files.
                }
            }

            var sizes = WorthTrying(group.ToList(), ownFiles);

            var kinds = CrossSeedKinds.Of(ownFiles.Distinct(StringComparer.OrdinalIgnoreCase).Select(path => (path, Length(path))), _releaseParser.Parse(group.First().Name));
            var indexerIds = chosenIds;
            var noTracker = false;

            if (chosen.Count > 0 && kinds is not null)
            {
                var fit = chosen.Where(indexer => CrossSeedKinds.Carries(indexer.Kinds, kinds)).ToList();

                noTracker = fit.Count == 0;
                noTrackers |= noTracker;
                indexerIds = fit.Count == chosen.Count ? chosenIds : fit.Select(indexer => indexer.Id).ToList();
            }

            var toTry =
                new Dictionary<string, ProwlarrSearchResult>(StringComparer.Ordinal);

            var queries = group.Key.Split('\n');
            var searchFailed = false;

            // No ticked tracker carries its kind: there's nothing to ask.
            foreach (var query in noTracker ? [] : queries)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                var pause = automatic ? SearchPause : ManualSearchPause;

                if (searches > 0 && pause > TimeSpan.Zero)
                {
                    await Task.Delay(pause, token).ContinueWith(_ => { }, TaskScheduler.Default);
                }

                searches++;

                var releases =
                    await _prowlarr.TrySearchAsync(query, null, indexerIds);

                asked.Add(query);
                results += releases?.Count ?? 0;

                // The search didn't happen; that's not "nothing there".
                if (releases is null)
                {
                    searchFailed = true;

                    break;
                }

                sameSize += SameContent(releases, sizes).Count();

                foreach (var release in SameContent(releases, sizes).Take(CandidatesPerTorrent * group.Count()))
                {
                    toTry.TryAdd(release.DownloadUrl, release);
                }

                // The next query is only for when this one found nothing.
                if (toTry.Count > 0)
                {
                    break;
                }
            }

            foreach (var release in toTry.Values)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                await TryReleaseAsync(
                    queries[0],
                    release,
                    ownFiles,
                    catalogAssets,
                    allTorrents,
                    knownHashes,
                    settings.CrossSeedAllowExtras,
                    remembering: !single);
            }

            if (searchFailed)
            {
                failed += group.Count();
                failedInARow++;

                if (failedInARow >= FailuresBeforeStopping)
                {
                    refused = true;
                    done += group.Count();

                    break;
                }
            }
            else
            {
                failedInARow = 0;
            }

            if (!token.IsCancellationRequested && !searchFailed)
            {
                lock (_sync)
                {
                    foreach (var torrent in group)
                    {
                        _history.Searched[torrent.TorrentHash] = DateTime.UtcNow;
                    }

                    SaveHistory();
                }
            }

            done += group.Count();
        }

        _tally = new SearchTally(asked, results, sameSize, chosen.Count, noTrackers);

        return (done, torrents.Count, recent, failed, refused);
    }

    private static long Length(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return 0;
        }
    }

    private IReadOnlyList<string> Queries(TorrentRecord torrent) =>
        CrossSeedQuery.For(_releaseParser.Parse(torrent.Name), torrent.Name);

    private bool SearchedSince(TorrentRecord torrent, DateTime since)
    {
        lock (_sync)
        {
            return _history.Searched.TryGetValue(torrent.TorrentHash, out var at) && at >= since;
        }
    }

    /// <summary>
    /// The sizes a release of the same files can have: each torrent's whole
    /// size, and for a season pack each episode-sized file, since another
    /// tracker may have that episode on its own.
    /// </summary>
    private static List<long> WorthTrying(List<TorrentRecord> torrents, List<string> ownFiles)
    {
        var sizes = torrents.Select(torrent => torrent.SizeBytes).Where(size => size > 0).ToList();

        var files =
            ownFiles
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(path =>
                {
                    try
                    {
                        return new FileInfo(path).Length;
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        return 0;
                    }
                })
                .Where(size => size >= EpisodeSizedBytes)
                .ToList();

        if (files.Count > 1)
        {
            sizes.AddRange(files);
        }

        return sizes.Distinct().ToList();
    }

    /// <summary>Releases within <see cref="SizeBand"/> of any of the sizes, closest first.</summary>
    public static IEnumerable<ProwlarrSearchResult> SameContent(IEnumerable<ProwlarrSearchResult> releases, IReadOnlyCollection<long> sizes) =>
        releases
            .Select(release => (Release: release, Off: sizes.Count == 0 ? long.MaxValue : sizes.Min(size => Math.Abs(release.SizeBytes - size)), Size: release.SizeBytes))
            .Where(item => sizes.Any(size => Math.Abs(item.Size - size) <= (long)(size * SizeBand)))
            .OrderBy(item => item.Off)
            .ThenByDescending(item => item.Release.Seeders)
            .Select(item => item.Release);

    private static string RejectionKey(ProwlarrSearchResult release) =>
        $"{release.Indexer}|{release.Title}|{release.SizeBytes}";

    private async Task TryReleaseAsync(
        string searchedFor,
        ProwlarrSearchResult release,
        List<string> ownFiles,
        IReadOnlyCollection<MediaAsset> catalogAssets,
        List<TorrentRecord> allTorrents,
        HashSet<string> knownHashes,
        bool allowExtras,
        bool remembering)
    {
        var key = RejectionKey(release);

        lock (_sync)
        {
            // Already found by an earlier search: nothing new to prove.
            if (_matches.Any(existing => existing.CandidateResult.DownloadUrl == release.DownloadUrl ||
                                         RejectionKey(existing.CandidateResult) == key))
            {
                return;
            }

            // Downloaded lately and it wasn't a match: don't ask the indexer again.
            if (remembering &&
                _history.Rejected.TryGetValue(key, out var at) &&
                DateTime.UtcNow - at < RememberRejected)
            {
                return;
            }
        }

        var bytes =
            await _prowlarr.DownloadTorrentAsync(release.DownloadUrl);

        var metadata =
            bytes is null ? null : BencodeTorrentReader.TryParse(bytes);

        if (bytes is null || metadata is null)
        {
            // Not remembered: the indexer may only have been busy.
            return;
        }

        if (metadata.InfoHashHex is not null &&
            knownHashes.Contains(metadata.InfoHashHex))
        {
            lock (_sync)
            {
                _alreadyInClient.Add($"{release.Title} ({release.Indexer})");

                Reject(key);
            }

            return;
        }

        var match =
            await _wholeTorrent.EvaluateAsync(metadata, ownFiles, catalogAssets, allowExtras);

        if (!match.IsMatch)
        {
            // One release searched by hand: say why each close one isn't yours.
            var why = remembering ? null : WhyNotYours(metadata, ownFiles.Distinct(StringComparer.OrdinalIgnoreCase).Select(Length).ToHashSet(), match.FailureReason);

            lock (_sync)
            {
                Reject(key);

                if (why is not null)
                {
                    _nearMisses.Add(new CrossSeedNearMiss(release.Title, release.Indexer, release.SizeBytes, why));
                }
            }

            return;
        }

        var seeding =
            FindSeedingTorrents(match, allTorrents);

        var releaseTrackers =
            metadata.TrackerUrls
                .Select(TrackerDomain)
                .OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        lock (_sync)
        {
            // The same torrent can come from two indexers under two links.
            if (_matches.Any(existing => existing.CandidateMetadata.InfoHashHex is { } hash &&
                                         hash == metadata.InfoHashHex))
            {
                return;
            }

            _matches.Add(
                new CrossSeedScanResult
                {
                    SourceQueryTitle = searchedFor,
                    CandidateResult = release,
                    CandidateMetadata = metadata,
                    CandidateTorrentBytes = bytes,
                    Match = match,
                    SeedingTorrents = seeding,
                    SameTrackerTorrents =
                        seeding
                            .Where(torrent =>
                                TrackerDomain(torrent.Tracker) is { } domain &&
                                releaseTrackers.Contains(domain))
                            .ToList()
                });

            SaveFound();
        }

        if (Progress is { } progress)
        {
            Progress = progress with { Found = Matches.Count };
        }

        Changed?.Invoke();
    }

    // Under _sync.
    private void Reject(string key)
    {
        _history.Rejected[key] = DateTime.UtcNow;

        // Old ones go, so the file doesn't grow for ever.
        foreach (var old in _history.Rejected.Where(pair => DateTime.UtcNow - pair.Value >= RememberRejected).Select(pair => pair.Key).ToList())
        {
            _history.Rejected.Remove(old);
        }

        SaveHistory();
    }

    private void Report(
        int done,
        int total,
        string torrentName)
    {
        // A whole-library search counts folders, not the one it's on.
        if (LibraryScan is { State: LibraryScanState.Running } library)
        {
            (done, total) = (library.Done, library.Total);
        }

        Progress =
            new CrossSeedScanProgress(done, total, torrentName, Matches.Count);

        Changed?.Invoke();
    }

    private void Finish(
        bool succeeded,
        string message)
    {
        lock (_sync)
        {
            IsScanning = false;

            _cancellation?.Dispose();
            _cancellation = null;
        }

        Progress = null;
        LastSucceeded = succeeded;
        LastMessage = message;

        Changed?.Invoke();
    }

    // Under _sync.
    private void SaveHistory()
    {
        if (_dataFolder is not null)
        {
            JsonFileStore.Save(Path.Combine(_dataFolder, HistoryFileName), _history);
        }
    }

    // Under _sync. Each match's .torrent is kept beside the list.
    private void SaveFound()
    {
        if (_dataFolder is null)
        {
            return;
        }

        var folder = Path.Combine(_dataFolder, FoundFolderName);

        try
        {
            Directory.CreateDirectory(folder);

            var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var match in _matches)
            {
                var file = Path.Combine(folder, Found.FileFor(match));

                kept.Add(file);

                if (!File.Exists(file))
                {
                    File.WriteAllBytes(file, match.CandidateTorrentBytes);
                }
            }

            foreach (var file in Directory.EnumerateFiles(folder, "*.torrent").Where(file => !kept.Contains(file)).ToList())
            {
                File.Delete(file);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("Couldn't save the cross-seed matches.", exception);
        }

        JsonFileStore.Save(Path.Combine(_dataFolder, FoundFileName), _matches.Select(Found.From).ToList());
    }

    private List<CrossSeedScanResult> LoadFound()
    {
        if (_dataFolder is null)
        {
            return [];
        }

        var folder = Path.Combine(_dataFolder, FoundFolderName);
        var found = JsonFileStore.Load<List<Found>>(Path.Combine(_dataFolder, FoundFileName)) ?? [];

        var matches = new List<CrossSeedScanResult>();

        foreach (var entry in found)
        {
            try
            {
                var bytes = File.ReadAllBytes(Path.Combine(folder, entry.TorrentFile));

                if (BencodeTorrentReader.TryParse(bytes) is { } metadata)
                {
                    matches.Add(entry.ToResult(bytes, metadata));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Its .torrent has gone: so has the match.
            }
        }

        return matches;
    }

    /// <summary>Its files are on disk and the client isn't busy with it.</summary>
    public static bool IsSearchable(TorrentRecord torrent) =>
        (File.Exists(torrent.ContentPath) || Directory.Exists(torrent.ContentPath)) &&
        IsSettled(torrent);

    private static bool IsSettled(
        TorrentRecord torrent)
    {
        return torrent.Status is not (TorrentStatus.Checking or TorrentStatus.Error or TorrentStatus.Preparing or TorrentStatus.Moving or TorrentStatus.Unknown);
    }

    /// <summary>
    /// The torrents in the client whose data holds any of the matched
    /// files - what these bytes are being seeded as today.
    /// </summary>
    private static List<TorrentRecord> FindSeedingTorrents(
        WholeTorrentMatchResult match,
        IReadOnlyCollection<TorrentRecord> allTorrents)
    {
        var matchedPaths =
            match.EntryMatches
                .Select(entry => NormalizePath(entry.ResolvedPath))
                .ToList();

        return allTorrents
            .Where(torrent =>
            {
                if (string.IsNullOrWhiteSpace(torrent.ContentPath))
                {
                    return false;
                }

                var content = NormalizePath(torrent.ContentPath);
                var contentAsFolder = content + Path.DirectorySeparatorChar;

                return matchedPaths.Any(path =>
                    string.Equals(path, content, StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith(contentAsFolder, StringComparison.OrdinalIgnoreCase));
            })
            .ToList();
    }

    private static string NormalizePath(
        string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd('\\', '/');
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    /// <summary>
    /// The last two parts of a tracker's host name, so tracker.example.org
    /// and announce.example.org count as the same tracker.
    /// </summary>
    public static string? TrackerDomain(
        string trackerUrl)
    {
        if (!Uri.TryCreate(trackerUrl, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (uri.HostNameType != UriHostNameType.Dns)
        {
            return uri.Host;
        }

        var labels = uri.Host.Split('.');

        return labels.Length <= 2
            ? uri.Host
            : string.Join('.', labels[^2..]);
    }

    /// <summary>What has been searched, what wasn't a match, when it last ran by itself.</summary>
    private sealed class History
    {
        /// <summary>Torrent hash -> when it was last searched for.</summary>
        public Dictionary<string, DateTime> Searched { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Indexer, title and size -> when it was downloaded and wasn't a match.</summary>
        public Dictionary<string, DateTime> Rejected { get; set; } = new(StringComparer.Ordinal);

        public DateTime? LastAutomaticUtc { get; set; }
    }

    /// <summary>A match as kept on disk; its .torrent is a file of its own.</summary>
    private sealed class Found
    {
        public string TorrentFile { get; set; } = string.Empty;

        public string SearchedFor { get; set; } = string.Empty;

        public ProwlarrSearchResult Release { get; set; } = new();

        public List<string> Paths { get; set; } = [];

        public bool Partial { get; set; }

        public List<TorrentRecord> Seeding { get; set; } = [];

        public List<TorrentRecord> SameTracker { get; set; } = [];

        public DateTime FoundUtc { get; set; }

        public static string FileFor(CrossSeedScanResult match) =>
            (match.CandidateMetadata.InfoHashHex ?? Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(match.CandidateTorrentBytes))) + ".torrent";

        public static Found From(CrossSeedScanResult match) =>
            new()
            {
                TorrentFile = FileFor(match),
                SearchedFor = match.SourceQueryTitle,
                Release = match.CandidateResult,
                Paths = match.Match.EntryMatches.Select(entry => entry.ResolvedPath).ToList(),
                Partial = match.Match.IsPartialMatch,
                Seeding = match.SeedingTorrents,
                SameTracker = match.SameTrackerTorrents,
                FoundUtc = match.FoundUtc
            };

        public CrossSeedScanResult ToResult(byte[] bytes, TorrentMetadata metadata) =>
            new()
            {
                SourceQueryTitle = SearchedFor,
                CandidateResult = Release,
                CandidateMetadata = metadata,
                CandidateTorrentBytes = bytes,
                Match = new WholeTorrentMatchResult
                {
                    IsPartialMatch = Partial,
                    IsFullMatch = !Partial,
                    EntryMatches = Paths.Select(path => new FileEntryMatch { ResolvedPath = path }).ToList(),
                    MissingEntries = Partial ? Missing(metadata, Paths) : []
                },
                SeedingTorrents = Seeding,
                SameTrackerTorrents = SameTracker,
                NeedsRecheck = true,
                FoundUtc = FoundUtc
            };

        // Roughly: the files that weren't linked. Only shown; adding proves it again.
        private static List<TorrentFileEntry> Missing(TorrentMetadata metadata, List<string> paths) =>
            metadata.Files.Count <= paths.Count
                ? []
                : metadata.Files.Where(WholeTorrentCandidateService.IsSmallExtra).Take(metadata.Files.Count - paths.Count).ToList();
    }
}
