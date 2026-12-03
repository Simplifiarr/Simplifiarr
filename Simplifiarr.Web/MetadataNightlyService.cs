using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Services.Metadata;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Web;

/// <summary>
/// Checks the Metadata tabs that are set to it once a night, at the chosen
/// time, one tab after another, and (when that's on) applies the exact
/// matches by themselves. Everything else waits on the review list, and
/// every change can be undone like one applied by hand. Never while a
/// library scan is running; it tries again later that night.
/// </summary>
public sealed class MetadataNightlyService : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(5);

    // How long after the chosen time the night's check may still start.
    private static readonly TimeSpan Window = TimeSpan.FromHours(3);

    private static readonly MetadataKind[] Order = [MetadataKind.Movies, MetadataKind.Tv, MetadataKind.Music, MetadataKind.Books];

    private readonly IMetadataFixerService _fixer;
    private readonly ISettingsService _settings;
    private readonly IScanCoordinator _scans;

    private DateOnly? _lastNight;

    public MetadataNightlyService(IMetadataFixerService fixer, ISettingsService settings, IScanCoordinator scans)
    {
        _fixer = fixer;
        _settings = settings;
        _scans = scans;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);

            using var timer = new PeriodicTimer(Tick);

            do
            {
                try
                {
                    await RunAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    AppLog.Warn("The nightly metadata check failed.", exception);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        var rules = (await _settings.GetSettingsAsync()).MetadataRules;
        var kinds = Order.Where(kind => rules.Kinds.TryGetValue(kind, out var kindRules) && kindRules.CheckNightly).ToList();

        if (kinds.Count == 0 || !TimeOnly.TryParse(rules.NightlyTime, out var at))
        {
            return;
        }

        var now = DateTime.Now;
        var today = DateOnly.FromDateTime(now);
        var start = today.ToDateTime(at);

        if (_lastNight == today || now < start || now >= start + Window || _scans.Progress.IsRunning)
        {
            return;
        }

        _lastNight = today;

        foreach (var kind in kinds)
        {
            stoppingToken.ThrowIfCancellationRequested();

            if (_fixer.State(kind).Running)
            {
                continue;
            }

            await _fixer.ScanAsync(kind, stoppingToken);

            var state = _fixer.State(kind);

            if (state.Error is { } error)
            {
                AppLog.Warn($"Nightly {kind} metadata check: {error}");

                continue;
            }

            if (!rules.ApplyExactNightly)
            {
                AppLog.Info($"Nightly {kind} metadata check: {MetadataLists.ToReview(state.Reviews)} to review.");

                continue;
            }

            var exact = NightlyApply.Exact(state.Reviews);
            var result = exact.Count > 0 ? await _fixer.ApplyAsync(kind, exact) : new MetadataApplyResult(0, []);

            AppLog.Info(
                $"Nightly {kind} metadata check: applied {result.Fixed} exact match(es); {MetadataLists.ToReview(state.Reviews)} left to review." +
                (result.Problems.Count > 0 ? $" Not applied: {string.Join(" ", result.Problems.Take(5))}" : string.Empty));
        }
    }
}
