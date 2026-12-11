using System.Reflection;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;

namespace Simplifiarr.Tests;

[TestClass]
public class SeedCheckTests : TempFolderTest
{
    private static readonly string[] NoTags = [];

    private static TorrentRecord Torrent(
        string hash = "a1",
        TorrentStatus status = TorrentStatus.Seeding,
        double hours = 10,
        double? limitHours = 72,
        double ratio = 0.2,
        double? ratioLimit = null,
        bool both = true,
        string tags = "",
        bool? isPrivate = true,
        double progress = 1) =>
        new()
        {
            TorrentHash = hash,
            Name = $"Harbour Lights {hash}",
            Status = status,
            State = status.ToString(),
            SeedingTime = TimeSpan.FromHours(hours),
            SeedTimeLimit = limitHours is { } limit ? TimeSpan.FromHours(limit) : null,
            Ratio = ratio,
            SeedRatioLimit = ratioLimit,
            LimitsNeedBoth = both,
            Tags = tags,
            IsPrivate = isPrivate,
            Progress = progress
        };

    private static readonly TorrentTracker Fine = new("https://tracker.example.org/announce", true, string.Empty);

    [TestMethod]
    public void Limits_are_met_by_time_by_ratio_or_by_both()
    {
        Assert.IsFalse(SeedCheckService.Met(Torrent(hours: 71), NoTags));
        Assert.IsTrue(SeedCheckService.Met(Torrent(hours: 72), NoTags));

        // Either one will do...
        Assert.IsTrue(SeedCheckService.Met(Torrent(hours: 1, ratio: 1.6, ratioLimit: 1.5, both: false), NoTags));

        // ...unless both are needed.
        Assert.IsFalse(SeedCheckService.Met(Torrent(hours: 1, ratio: 1.6, ratioLimit: 1.5, both: true), NoTags));

        Assert.IsNull(SeedCheckService.Met(Torrent(limitHours: null), NoTags), "No limit: nothing to go by.");
        Assert.IsTrue(SeedCheckService.Met(Torrent(limitHours: null, tags: "music, Min Met"), ["min met"]), "A done tag counts.");
    }

    [TestMethod]
    public void A_stopped_or_queued_torrent_short_of_its_limit_is_at_risk()
    {
        var stopped = SeedCheckService.Classify(Torrent(status: TorrentStatus.Stopped, hours: 50), [Fine], NoTags);

        Assert.AreEqual(SeedCheckState.AtRisk, stopped.State);
        Assert.AreEqual(TimeSpan.FromHours(22), stopped.TimeOwed);

        Assert.AreEqual(SeedCheckState.AtRisk, SeedCheckService.Classify(Torrent(status: TorrentStatus.Queued), [Fine], NoTags).State);
        Assert.AreEqual(SeedCheckState.AtRisk, SeedCheckService.Classify(Torrent(status: TorrentStatus.Error), [Fine], NoTags).State);

        Assert.AreEqual(SeedCheckState.Seeding, SeedCheckService.Classify(Torrent(hours: 50), [Fine], NoTags).State);
        Assert.AreEqual(SeedCheckState.Done, SeedCheckService.Classify(Torrent(status: TorrentStatus.Stopped, hours: 75), [Fine], NoTags).State);
        Assert.AreEqual(SeedCheckState.NoRule, SeedCheckService.Classify(Torrent(limitHours: null), [Fine], NoTags).State);
    }

    [TestMethod]
    public void A_tracker_refusing_it_is_shown_but_connection_trouble_is_not()
    {
        var refused = new TorrentTracker("https://tracker.example.org/announce", false, "info hash is not authorized with this tracker");

        Assert.AreEqual(SeedCheckState.TrackerProblem, SeedCheckService.Classify(Torrent(), [refused], NoTags).State);

        Assert.IsNull(SeedCheckService.TrackerSaid([new("https://a.example/announce", false, "timed out")]));
        Assert.IsNull(SeedCheckService.TrackerSaid([new("https://a.example/announce", false, "No such host is known")]));
        Assert.IsNull(SeedCheckService.TrackerSaid([refused, Fine]), "Another tracker still works.");

        var stopped = SeedCheckService.Classify(Torrent(status: TorrentStatus.Stopped), [refused], NoTags);

        Assert.AreEqual(SeedCheckState.AtRisk, stopped.State, "At risk comes first.");
        StringAssert.Contains(stopped.Note, "not authorized");
    }

    [TestMethod]
    public async Task Public_and_unfinished_torrents_are_left_out_and_early_removals_are_kept()
    {
        var client = FakeClient.Create(
            Torrent("keep", hours: 10),
            Torrent("gone", hours: 20),
            Torrent("done", hours: 80),
            Torrent("open", isPrivate: false),
            Torrent("half", progress: 0.5));

        var service = new SeedCheckService(client, Path.Combine(Folder, "seed-check.json"));

        await service.CheckAsync();

        Assert.HasCount(3, service.Store.Items);
        Assert.AreEqual(2, service.Store.Skipped);

        // "gone" (short of its limit) and "done" (past it) are removed.
        FakeClient.Of(client).Torrents.RemoveAll(torrent => torrent.TorrentHash is "gone" or "done");
        await service.CheckAsync();

        Assert.AreEqual("gone", service.Store.Removed.Single().Hash);
        Assert.AreEqual(SeedCheckState.RemovedEarly, service.Store.Removed[0].State);

        // Kept across a restart, until dismissed.
        var again = new SeedCheckService(client, Path.Combine(Folder, "seed-check.json"));
        Assert.HasCount(1, again.Store.Removed);

        again.Dismiss("gone");
        Assert.IsEmpty(again.Store.Removed);
    }

    [TestMethod]
    public async Task An_empty_client_isnt_taken_as_everything_removed()
    {
        var client = FakeClient.Create(Torrent("keep", hours: 10));
        var service = new SeedCheckService(client, Path.Combine(Folder, "seed-check.json"));

        await service.CheckAsync();
        FakeClient.Of(client).Torrents.Clear();
        await service.CheckAsync();

        Assert.IsEmpty(service.Store.Removed);
    }

    /// <summary>A torrent client holding the torrents given, every tracker working.</summary>
    public class FakeClient : DispatchProxy
    {
        public List<TorrentRecord> Torrents { get; } = [];

        public static ITorrentClient Create(params TorrentRecord[] torrents)
        {
            var client = Create<ITorrentClient, FakeClient>();
            Of(client).Torrents.AddRange(torrents);

            return client;
        }

        public static FakeClient Of(ITorrentClient client) => (FakeClient)(object)client;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name switch
            {
                "get_Name" => "qBittorrent",
                nameof(ITorrentClient.TryGetTorrentsAsync) => Task.FromResult<List<TorrentRecord>?>([.. Torrents]),
                nameof(ITorrentClient.GetTrackersAsync) => Task.FromResult<List<TorrentTracker>?>([Fine]),
                nameof(ITorrentClient.StartTorrentAsync) => Task.FromResult<string?>(null),
                _ => throw new NotSupportedException(targetMethod?.Name)
            };
    }
}
