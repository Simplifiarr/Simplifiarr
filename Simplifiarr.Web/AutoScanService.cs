using Simplifiarr.Core.Services;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Web;

/// <summary>
/// Starts Scan by itself on the schedule set in Settings, and afterwards a
/// cross-seed search if that is ticked too. It only finds things, except
/// that Storage's suggested moves are queued when you have ticked that.
/// </summary>
public sealed class AutoScanService : BackgroundService
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);

    // Lets the service settle after starting before a missed scan catches up.
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);

    private readonly ISettingsService _settings;
    private readonly IScanCoordinator _scans;
    private readonly ICrossSeedScanService _crossSeed;
    private readonly ISizeReductionCandidateService _sizeReduction;
    private readonly IStorageService _storage;
    private readonly IStorageMoveService _mover;
    private readonly IWatchHistoryService _watch;

    private DateTime? _lastAutoStartLocal;

    // When an automatic search last started per drive, so one that fails
    // isn't retried every half-minute.
    private readonly Dictionary<string, DateTime> _sizeReductionAttempts = new(StringComparer.OrdinalIgnoreCase);

    public AutoScanService(
        ISettingsService settings,
        IScanCoordinator scans,
        ICrossSeedScanService crossSeed,
        ISizeReductionCandidateService sizeReduction,
        IStorageService storage,
        IStorageMoveService mover,
        IWatchHistoryService watch)
    {
        _settings = settings;
        _scans = scans;
        _crossSeed = crossSeed;
        _sizeReduction = sizeReduction;
        _storage = storage;
        _mover = mover;
        _watch = watch;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);

            using var timer = new PeriodicTimer(CheckEvery);

            do
            {
                try
                {
                    await RunIfDueAsync(stoppingToken);
                    await ResumeLibrarySearchIfDueAsync();
                    await SearchCrossSeedsIfDueAsync(stoppingToken);
                    await SearchSizeReductionIfDueAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    AppLog.Warn("Automatic scan failed.", exception);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // The app is shutting down.
        }
    }

    private async Task RunIfDueAsync(CancellationToken stoppingToken)
    {
        if (_scans.Progress.IsRunning || _crossSeed.IsScanning)
        {
            return;
        }

        var settings = await _settings.GetSettingsAsync();

        var now = DateTime.Now;

        var next =
            AutoScanSchedule.NextRunLocal(settings, LastScanLocal(), now);

        if (next is null || next > now)
        {
            return;
        }

        if (!_scans.Start())
        {
            return;
        }

        _lastAutoStartLocal = now;

        AppLog.Info("Automatic scan started.");

        await _scans.WhenIdleAsync().WaitAsync(stoppingToken);

        await MoveOffFullDrivesAsync();
    }

    /// <summary>
    /// With "Move titles off full drives by itself" ticked, queues Storage's
    /// suggested moves once the scan has measured the drives. Each move is
    /// still copied, checked and recorded in History as if you had pressed
    /// Move all.
    /// </summary>
    private async Task MoveOffFullDrivesAsync()
    {
        var settings = await _settings.GetSettingsAsync();

        if (!settings.StorageAutoMove || _mover.Current is not null || _mover.Queue.Count > 0)
        {
            return;
        }

        var suggestions = await _storage.GetSuggestionsAsync(_watch.Find);

        if (suggestions.Count == 0)
        {
            return;
        }

        AppLog.Info($"Storage: queued {suggestions.Count} automatic move(s) off full drives.");

        _mover.Enqueue(suggestions.Select(suggestion => new StorageMoveRequest(suggestion.Title, suggestion.ToLibraryPath)));
    }

    /// <summary>
    /// With "Carry on by itself" ticked, a whole-library cross-seed search
    /// that a restart or refusing trackers stopped is resumed once it's due.
    /// It runs on in the background for hours, so it isn't waited for.
    /// </summary>
    private async Task ResumeLibrarySearchIfDueAsync()
    {
        var settings = await _settings.GetSettingsAsync();

        if (!settings.CrossSeedLibraryAutoResume ||
            _crossSeed.LibraryScan is not { State: LibraryScanState.Paused, ResumeAfterUtc: { } due } ||
            due > DateTime.UtcNow ||
            _scans.Progress.IsRunning || _crossSeed.IsScanning || _sizeReduction.IsSearching)
        {
            return;
        }

        AppLog.Info("Whole-library cross-seed search resumed by itself.");

        _ = _crossSeed.ResumeLibraryScanAsync();
    }

    /// <summary>
    /// Searches for cross-seeds every few hours, as set on the Cross-Seed
    /// page, skipping torrents searched lately. With "Add by themselves"
    /// ticked, fully proven matches for a new tracker are added, stopped.
    /// </summary>
    private async Task SearchCrossSeedsIfDueAsync(CancellationToken stoppingToken)
    {
        var settings = await _settings.GetSettingsAsync();
        var hours = settings.CrossSeedEffectiveHours;

        if (hours <= 0 ||
            string.IsNullOrWhiteSpace(settings.ProwlarrApiKey) ||
            _scans.Progress.IsRunning || _crossSeed.IsScanning || _sizeReduction.IsSearching ||
            _crossSeed.LastAutomaticUtc is { } last && DateTime.UtcNow - last < TimeSpan.FromHours(hours))
        {
            return;
        }

        AppLog.Info("Automatic cross-seed search started.");

        await _crossSeed.ScanAsync(automatic: true).WaitAsync(stoppingToken);

        if (!settings.CrossSeedAutoAdd)
        {
            return;
        }

        var ready =
            _crossSeed.Matches
                .Where(match => match.Match.IsFullMatch && !match.IsAlreadySeededOnSameTracker && !match.NeedsRecheck)
                .ToList();

        if (ready.Count > 0)
        {
            var summary = await _crossSeed.AddAsync(ready);

            AppLog.Info($"Cross-seed: added {summary.AddedToClient} proven match(es) by themselves, stopped.");
        }
    }

    /// <summary>
    /// Searches the indexers for smaller releases on each chosen drive
    /// whose turn has come, one drive at a time. Results are saved as if
    /// you had pressed Search on the Size Reduction page.
    /// </summary>
    private async Task SearchSizeReductionIfDueAsync(CancellationToken stoppingToken)
    {
        var settings = await _settings.GetSettingsAsync();

        if (settings.SizeReductionAuto == Simplifiarr.Core.Models.AutoScanMode.Off ||
            string.IsNullOrWhiteSpace(settings.ProwlarrApiKey))
        {
            return;
        }

        var drives =
            settings.DriveProfiles
                .Where(profile => profile.Enabled)
                .Where(profile =>
                    settings.SizeReductionDrives.Count == 0 ||
                    settings.SizeReductionDrives.Contains(profile.Name, StringComparer.OrdinalIgnoreCase))
                .Select(profile => profile.Name)
                .ToList();

        // Longest since its last search goes first, so a drive at the end
        // of the list isn't left out when the earlier ones run long.
        var due =
            AutoScanSchedule.DueInTurn(
                drives,
                LastSizeReductionLocal,
                settings.SizeReductionAuto,
                settings.SizeReductionEveryHours,
                settings.SizeReductionDailyTime,
                DateTime.Now);

        foreach (var drive in due)
        {
            if (stoppingToken.IsCancellationRequested ||
                _scans.Progress.IsRunning || _crossSeed.IsScanning || _sizeReduction.IsSearching)
            {
                return;
            }

            _sizeReductionAttempts[drive] = DateTime.Now;

            AppLog.Info($"Automatic Size Reduction search started for {drive}.");

            await _sizeReduction.SearchAsync(drive).WaitAsync(stoppingToken);
        }
    }

    /// <summary>The later of a drive's last saved search and the last one this service started.</summary>
    private DateTime? LastSizeReductionLocal(string drive)
    {
        var lastSearch = _sizeReduction.GetLastSearchUtc(drive)?.ToLocalTime();

        return _sizeReductionAttempts.TryGetValue(drive, out var attempt) && (lastSearch is null || attempt > lastSearch)
            ? attempt
            : lastSearch;
    }

    /// <summary>
    /// The later of the last scan anyone started and the last one this
    /// service started, so a scan that ended oddly isn't retried every
    /// half-minute.
    /// </summary>
    private DateTime? LastScanLocal()
    {
        var lastSummary = _scans.LastSummary?.StartedUtc.ToLocalTime();

        return (lastSummary, _lastAutoStartLocal) switch
        {
            ({ } a, { } b) => a > b ? a : b,
            ({ } a, null) => a,
            (null, { } b) => b,
            _ => null
        };
    }
}
