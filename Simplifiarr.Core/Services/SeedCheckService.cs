using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Checks each private torrent against the seeding limits set on it in the
/// torrent client (by hand, or by a script that sets them per tracker): what
/// is seeded fully, what still has time to go, and what has stopped or gone
/// before its limit, which is when a hit-and-run comes. Only reads, except
/// Start when you press it.
/// </summary>
public interface ISeedCheckService
{
    SeedCheckStore Store { get; }

    bool IsChecking { get; }

    event Action? Changed;

    /// <summary>Reads the client again and sorts every private torrent.</summary>
    Task CheckAsync();

    /// <summary>Starts a stopped torrent again so it goes on seeding. Returns a problem, or null.</summary>
    Task<string?> StartAsync(string hash);

    /// <summary>Forgets a torrent that was removed early.</summary>
    void Dismiss(string hash);

    void SetDoneTags(IEnumerable<string> tags);
}

public sealed partial class SeedCheckService : ISeedCheckService
{
    private readonly ITorrentClient _client;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _checking = new(1, 1);

    public SeedCheckService(ITorrentClient client, string? file = null)
    {
        _client = client;
        File = file ?? AppPaths.DataFile("seed-check.json");
        Store = JsonFileStore.Load<SeedCheckStore>(File) ?? new SeedCheckStore();
    }

    public string File { get; }

    public SeedCheckStore Store { get; }

    public bool IsChecking { get; private set; }

    public event Action? Changed;

    public async Task CheckAsync()
    {
        if (!await _checking.WaitAsync(0))
        {
            return;
        }

        IsChecking = true;
        Changed?.Invoke();

        try
        {
            var torrents = await _client.TryGetTorrentsAsync();

            if (torrents is null)
            {
                lock (_sync)
                {
                    Store.Problem = $"Couldn't read {_client.Name}. Check it's running, and its address in Settings.";
                    Persist();
                }

                return;
            }

            var items = new List<SeedCheckItem>();
            var skipped = 0;

            foreach (var torrent in torrents)
            {
                // Rules only apply to private trackers, and only once it's whole.
                if (torrent.IsPrivate == false || torrent.Progress < 1)
                {
                    skipped++;

                    continue;
                }

                var trackers = await _client.GetTrackersAsync(torrent.TorrentHash) ?? [];

                items.Add(Classify(torrent, trackers, Store.DoneTags));
            }

            lock (_sync)
            {
                var now = DateTime.UtcNow;

                // An empty list when there were torrents before is more likely
                // a client that's still starting than everything removed at once.
                if (torrents.Count > 0)
                {
                    var here = torrents.Select(torrent => torrent.TorrentHash).ToHashSet(StringComparer.OrdinalIgnoreCase);

                    foreach (var gone in Store.Items.Where(item => item.State is SeedCheckState.AtRisk or SeedCheckState.Seeding && !here.Contains(item.Hash)))
                    {
                        if (Store.Removed.Any(item => string.Equals(item.Hash, gone.Hash, StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        gone.State = SeedCheckState.RemovedEarly;
                        gone.RemovedUtc = now;
                        gone.Note = "Removed from the client before its seeding limit was reached.";
                        Store.Removed.Add(gone);
                    }

                    // One added back is no longer gone.
                    Store.Removed.RemoveAll(item => here.Contains(item.Hash));
                }

                Store.Items = items;
                Store.Skipped = skipped;
                Store.LastCheckUtc = now;
                Store.Problem = null;
                Persist();
            }

            var risks = items.Count(item => item.State == SeedCheckState.AtRisk);

            AppLog.Info($"Seed check: {items.Count:N0} private torrent(s), {risks:N0} at risk of a hit-and-run, {Store.Removed.Count:N0} removed early.");
        }
        finally
        {
            IsChecking = false;
            _checking.Release();
            Changed?.Invoke();
        }
    }

    public async Task<string?> StartAsync(string hash)
    {
        var problem = await _client.StartTorrentAsync(hash);

        if (problem is null)
        {
            lock (_sync)
            {
                if (Store.Items.FirstOrDefault(item => string.Equals(item.Hash, hash, StringComparison.OrdinalIgnoreCase)) is { } item)
                {
                    item.Status = TorrentStatus.Seeding;
                    item.State = SeedCheckState.Seeding;
                    item.Note = "Started again.";
                }

                Persist();
            }
        }

        return problem;
    }

    public void Dismiss(string hash)
    {
        lock (_sync)
        {
            Store.Removed.RemoveAll(item => string.Equals(item.Hash, hash, StringComparison.OrdinalIgnoreCase));
            Persist();
        }
    }

    public void SetDoneTags(IEnumerable<string> tags)
    {
        lock (_sync)
        {
            Store.DoneTags = tags.Select(tag => tag.Trim()).Where(tag => tag.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            Persist();
        }
    }

    private void Persist()
    {
        JsonFileStore.Save(File, Store);
        Changed?.Invoke();
    }

    // ------------------------------------------------------------ sorting

    /// <summary>Where one finished private torrent stands against its limits.</summary>
    public static SeedCheckItem Classify(TorrentRecord torrent, IReadOnlyList<TorrentTracker> trackers, IReadOnlyCollection<string> doneTags)
    {
        var item = new SeedCheckItem
        {
            Hash = torrent.TorrentHash,
            Name = torrent.Name,
            Tracker = HostOf(trackers.FirstOrDefault(tracker => tracker.Working)?.Url ?? trackers.FirstOrDefault()?.Url ?? torrent.Tracker),
            Status = torrent.Status,
            Ratio = torrent.Ratio,
            SeedingTime = torrent.SeedingTime,
            RatioLimit = torrent.SeedRatioLimit,
            TimeLimit = torrent.SeedTimeLimit,
            LimitsNeedBoth = torrent.LimitsNeedBoth
        };

        var met = Met(torrent, doneTags);

        if (met == false)
        {
            item.TimeOwed = torrent.SeedTimeLimit is { } time && torrent.SeedingTime < time ? time - torrent.SeedingTime : null;
            item.RatioOwed = torrent.SeedRatioLimit is { } ratio && torrent.Ratio < ratio ? ratio - torrent.Ratio : null;
        }

        var said = TrackerSaid(trackers);
        var seeding = torrent.Status is TorrentStatus.Seeding or TorrentStatus.Checking or TorrentStatus.Moving or TorrentStatus.Preparing;

        if (met == false && !seeding)
        {
            item.State = SeedCheckState.AtRisk;
            item.Note =
                (torrent.Status switch
                {
                    TorrentStatus.Queued => "Queued, so it isn't seeding and its time isn't counting.",
                    TorrentStatus.Error => $"In error ({torrent.State}), so it isn't seeding.",
                    _ => "Stopped before its seeding limit."
                }) +
                (said is null ? string.Empty : $" The tracker says: {said}");
        }
        else if (said is not null)
        {
            item.State = SeedCheckState.TrackerProblem;
            item.Note = said;
        }
        else if (met == true)
        {
            item.State = SeedCheckState.Done;
            item.Note = seeding ? "Still seeding; safe to remove." : "Stopped after its limit; safe to remove.";
        }
        else if (met == false)
        {
            item.State = SeedCheckState.Seeding;
        }
        else
        {
            item.State = SeedCheckState.NoRule;
            item.Note = seeding ? "No seeding limit: it seeds until you stop it." : "No seeding limit, and it's stopped.";
        }

        return item;
    }

    /// <summary>
    /// Whether its limits are met: true or false, or null when it has no
    /// limit and no "done" tag to go by.
    /// </summary>
    public static bool? Met(TorrentRecord torrent, IReadOnlyCollection<string> doneTags)
    {
        if (doneTags.Count > 0 &&
            torrent.Tags.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Any(tag => doneTags.Contains(tag, StringComparer.OrdinalIgnoreCase)))
        {
            return true;
        }

        var ratio = torrent.SeedRatioLimit;
        var time = torrent.SeedTimeLimit;

        if (ratio is null && time is null)
        {
            return null;
        }

        var ratioMet = ratio is { } r && torrent.Ratio >= r;
        var timeMet = time is { } t && torrent.SeedingTime >= t;

        return torrent.LimitsNeedBoth
            ? (ratio is null || ratioMet) && (time is null || timeMet)
            : ratioMet || timeMet;
    }

    /// <summary>
    /// What the trackers said when none of them is working and it wasn't
    /// just a connection problem ("unregistered torrent", "Forbidden"); null
    /// otherwise.
    /// </summary>
    public static string? TrackerSaid(IReadOnlyList<TorrentTracker> trackers)
    {
        if (trackers.Count == 0 || trackers.Any(tracker => tracker.Working))
        {
            return null;
        }

        return trackers
            .Select(tracker => tracker.Message.Trim())
            .FirstOrDefault(message => message.Length > 0 && message != "<none>" && !ConnectionTrouble().IsMatch(message));
    }

    public static string HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;

    // Messages about reaching the tracker rather than from it.
    [GeneratedRegex(@"timed? ?out|host|connect|address|refused|unreachable|network|resolve|reset|ssl|tls|certificate|socket|closed", RegexOptions.IgnoreCase)]
    private static partial Regex ConnectionTrouble();
}
