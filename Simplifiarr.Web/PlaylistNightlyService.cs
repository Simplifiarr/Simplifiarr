using Simplifiarr.Core.Services;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Web;

/// <summary>
/// Sends the rules playlists that keep themselves up to date again once a
/// night, at the time set on the Playlists page, so music added during the
/// day joins them without a Scan. Waits while a Scan runs: that updates
/// them itself.
/// </summary>
public sealed class PlaylistNightlyService : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

    private readonly IPlaylistService _playlists;
    private readonly IScanCoordinator _scans;

    public PlaylistNightlyService(IPlaylistService playlists, IScanCoordinator scans)
    {
        _playlists = playlists;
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
                    if (!_scans.Progress.IsRunning)
                    {
                        await _playlists.RunNightlyIfDueAsync(DateTime.Now).WaitAsync(stoppingToken);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    AppLog.Warn("The nightly playlist update failed.", exception);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }
}
