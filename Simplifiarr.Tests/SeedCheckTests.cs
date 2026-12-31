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

        var service = new SeedCheckService(client, file: Path.Combine(Folder, "seed-check.json"), sitesFile: Path.Combine(Folder, "tracker-sites.json"));

        await service.CheckAsync();

        Assert.HasCount(3, service.Store.Items);
        Assert.AreEqual(2, service.Store.Skipped);

        // "gone" (short of its limit) and "done" (past it) are removed.
        FakeClient.Of(client).Torrents.RemoveAll(torrent => torrent.TorrentHash is "gone" or "done");
        await service.CheckAsync();

        Assert.AreEqual("gone", service.Store.Removed.Single().Hash);
        Assert.AreEqual(SeedCheckState.RemovedEarly, service.Store.Removed[0].State);

        // Kept across a restart, until dismissed.
        var again = new SeedCheckService(client, file: Path.Combine(Folder, "seed-check.json"), sitesFile: Path.Combine(Folder, "tracker-sites.json"));
        Assert.HasCount(1, again.Store.Removed);

        again.Dismiss("gone");
        Assert.IsEmpty(again.Store.Removed);
    }

    [TestMethod]
    public void A_trackers_minimum_is_used_instead_of_the_torrents_own_limits()
    {
        var week = TimeSpan.FromDays(7);

        // Past its own limit, but short of the tracker's minimum.
        var item = SeedCheckService.Classify(Torrent(status: TorrentStatus.Stopped, hours: 100), [Fine], NoTags, week);

        Assert.AreEqual(SeedCheckState.AtRisk, item.State);
        Assert.AreEqual(TimeSpan.FromHours(68), item.TimeOwed);
        Assert.AreEqual(week, item.TimeLimit);
        Assert.IsTrue(item.FromTracker);

        // No limit of its own at all: the minimum is enough to check it by.
        Assert.AreEqual(SeedCheckState.Seeding, SeedCheckService.Classify(Torrent(limitHours: null), [Fine], NoTags, week).State);
        Assert.AreEqual(SeedCheckState.Done, SeedCheckService.Classify(Torrent(limitHours: null, hours: 168), [Fine], NoTags, week).State);

        // It goes by time only, and a done tag still counts.
        Assert.IsFalse(SeedCheckService.Met(Torrent(ratio: 5, ratioLimit: 1, both: false), NoTags, week));
        Assert.IsTrue(SeedCheckService.Met(Torrent(tags: "Min Met"), ["min met"], week));

        // qBittorrent will stop it too soon.
        StringAssert.Contains(SeedCheckService.Classify(Torrent(limitHours: 72), [Fine], NoTags, week).Note, "Raise that limit");
        Assert.AreEqual(string.Empty, SeedCheckService.Classify(Torrent(limitHours: 200), [Fine], NoTags, week).Note);
    }

    [TestMethod]
    public async Task A_minimum_covers_any_tracker_applies_at_once_and_is_kept()
    {
        var client = FakeClient.Create(Torrent("a", hours: 80));
        SeedCheckService Service() => new(client, file: Path.Combine(Folder, "seed-check.json"), sitesFile: Path.Combine(Folder, "tracker-sites.json"));

        var service = Service();

        Assert.IsEmpty(service.Store.Minimums, "None are built in.");
        await service.CheckAsync();
        Assert.AreEqual(SeedCheckState.Done, service.Store.Items.Single().State, "By its own 72 hours.");

        // Set for the site, it covers its announce address, without another check.
        Assert.IsNull(service.SetMinimum("https://example.org/rules", TimeSpan.FromDays(10)));
        Assert.AreEqual(SeedCheckState.Seeding, service.Store.Items.Single().State);

        // Kept across a restart, and used by the next check.
        service = Service();
        Assert.AreEqual(TimeSpan.FromDays(10), service.MinimumFor("tracker.example.org"));
        await service.CheckAsync();
        Assert.AreEqual(SeedCheckState.Seeding, service.Store.Items.Single().State);

        // Another tracker's minimum changes nothing here, and clearing goes back to the torrent's limit.
        Assert.IsNull(service.SetMinimum("tracker.example.net:2710", TimeSpan.FromDays(1)));
        Assert.IsNull(service.SetMinimum("example.org", null));
        Assert.AreEqual("example.net", service.Store.Minimums.Single().Tracker);
        Assert.AreEqual(SeedCheckState.Done, service.Store.Items.Single().State);

        Assert.IsNotNull(service.SetMinimum("", TimeSpan.FromDays(1)));
        Assert.IsNotNull(service.SetMinimum("not a tracker", TimeSpan.FromDays(1)));
        Assert.IsNotNull(service.SetMinimum("example.org", TimeSpan.FromDays(9999)));
    }

    [TestMethod]
    [DataRow("tracker.example.org", "example.org")]
    [DataRow("https://example.org", "example.org")]
    [DataRow("udp://tracker.example.org:2710/announce", "example.org")]
    [DataRow("tracker.example.co.uk", "example.co.uk")]
    [DataRow("other.co.uk", "other.co.uk")]
    [DataRow("http://10.0.0.5:8080/announce", "10.0.0.5")]
    [DataRow("nothing", null)]
    public void A_trackers_domain_is_read_from_any_address(string given, string? domain) =>
        Assert.AreEqual(domain, SeedCheckService.TrackerDomain(given));

    [TestMethod]
    public async Task An_empty_client_isnt_taken_as_everything_removed()
    {
        var client = FakeClient.Create(Torrent("keep", hours: 10));
        var service = new SeedCheckService(client, file: Path.Combine(Folder, "seed-check.json"), sitesFile: Path.Combine(Folder, "tracker-sites.json"));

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

[TestClass]
public class TrackerSiteTests : TempFolderTest
{
    [TestMethod]
    public void Unit3d_accounts_are_read_flat_wrapped_or_with_numbers_as_strings()
    {
        var flat = TrackerSiteClient.ParseUnit3d("""{"username":"gulls","ratio":"3.99","seeding":156,"leeching":2,"hit_and_runs":1}""");

        Assert.AreEqual(1, flat?.HitAndRuns);
        Assert.IsNull(flat?.ActiveHitAndRuns, "UNIT3D's API only gives the all-time count.");
        Assert.AreEqual(156, flat?.Seeding);
        Assert.AreEqual(3.99, flat?.Ratio);

        var wrapped = TrackerSiteClient.ParseUnit3d("""{"data":{"ratio":2.5,"seeding":"12","hit_and_runs":"0"}}""");

        Assert.AreEqual(0, wrapped?.HitAndRuns);
        Assert.AreEqual(12, wrapped?.Seeding);

        Assert.IsNull(TrackerSiteClient.ParseUnit3d("""{"message":"Unauthenticated."}"""));
        Assert.IsNull(TrackerSiteClient.ParseUnit3d("not json"));
    }

    [TestMethod]
    public void DigitalCore_accounts_are_read_from_the_status_user()
    {
        var account = TrackerSiteClient.ParseDigitalCore(
            """{"user":{"id":7,"uploaded":3000,"downloaded":1000,"warned":"no","hnr_warned":"yes","hit_and_run_total":2,"hnr":1,"myseedstotal":40},"settings":{"serverTime":1}}""");

        Assert.AreEqual(2, account?.HitAndRuns, "All time.");
        Assert.AreEqual(1, account?.ActiveHitAndRuns, "Still standing.");
        Assert.IsTrue(account?.HitAndRunWarned);
        Assert.IsFalse(account?.Warned);
        Assert.AreEqual(3.0, account?.Ratio);
        Assert.AreEqual(40, account?.Seeding);

        Assert.IsNull(TrackerSiteClient.ParseDigitalCore("""{"error":"no"}"""));
    }

    [TestMethod]
    public void A_site_needs_https_and_its_key_or_cookies()
    {
        Assert.IsNotNull(TrackerSiteClient.Problem(new TrackerSite { Url = "http://tracker.example.org", ApiKey = "k" }));
        Assert.IsNotNull(TrackerSiteClient.Problem(new TrackerSite { Url = "https://tracker.example.org" }));
        Assert.IsNull(TrackerSiteClient.Problem(new TrackerSite { Url = "https://tracker.example.org", ApiKey = "k" }));

        var cookies = new TrackerSite { Kind = TrackerSiteKind.DigitalCore, Url = "https://dc.example.org", CookieUid = "12", CookiePass = "ab;cd" };
        Assert.IsNotNull(TrackerSiteClient.Problem(cookies), "A semicolon can't be in a cookie.");

        cookies.CookiePass = "abcd";
        Assert.IsNull(TrackerSiteClient.Problem(cookies));
    }

    [TestMethod]
    public async Task Only_a_rise_in_hit_and_runs_or_a_new_warning_needs_attention()
    {
        var reader = new FakeReader { Account = new TrackerAccount(2, false, false, 1.2, 10) };
        var client = SeedCheckTests.FakeClient.Create(new TorrentRecord { TorrentHash = "a", IsPrivate = true, Progress = 1, Status = TorrentStatus.Seeding, Tracker = "https://announce.example.org/x" });
        var service = new SeedCheckService(client, reader, Path.Combine(Folder, "seed-check.json"), Path.Combine(Folder, "tracker-sites.json"));

        Assert.IsNull(service.SaveSite(new TrackerSite { Url = "https://example.org", ApiKey = "key" }));
        Assert.AreEqual("example.org", service.Sites[0].Name);

        await service.CheckAsync();
        var status = service.Store.Sites.Single();

        Assert.IsFalse(status.NeedsAttention, "The first count is taken as already seen.");
        Assert.AreEqual(1, status.SeedingHere, "Its announce address is on the same site.");

        reader.Account = reader.Account with { HitAndRuns = 3 };
        await service.CheckAsync();
        Assert.IsTrue(service.Store.Sites[0].NeedsAttention);

        service.MarkSeen(service.Sites[0].Id);
        Assert.IsFalse(service.Store.Sites[0].NeedsAttention);

        reader.Account = reader.Account with { Warned = true };
        await service.CheckAsync();
        Assert.IsTrue(service.Store.Sites[0].NeedsAttention, "A new warning.");

        // The key stays in its own file, not with the results.
        StringAssert.Contains(File.ReadAllText(Path.Combine(Folder, "tracker-sites.json")), "key");
        Assert.DoesNotContain("\"key\"", File.ReadAllText(Path.Combine(Folder, "seed-check.json")));
    }

    private sealed class FakeReader : ITrackerSiteClient
    {
        public TrackerAccount Account { get; set; } = new(0, null, null, null, null);

        public Task<(TrackerAccount? Account, string? Problem)> ReadAsync(TrackerSite site) =>
            Task.FromResult<(TrackerAccount?, string?)>((Account, null));
    }
}

[TestClass]
public class TrackerSiteEditTests : TempFolderTest
{
    [TestMethod]
    public void Gazelle_accounts_are_read_from_the_index_and_profile()
    {
        var index = TrackerSiteClient.ParseGazelleIndex(
            """{"status":"success","response":{"username":"gulls","id":42,"userstats":{"uploaded":500,"downloaded":1000,"ratio":0.5,"requiredratio":0.6,"class":"Member","seedingcount":7}}}""");

        Assert.AreEqual(42, index?.Id);
        Assert.AreEqual(0.5, index?.Account.Ratio);
        Assert.AreEqual(0.6, index?.Account.RequiredRatio);
        Assert.AreEqual(7, index?.Account.Seeding);
        Assert.IsNull(index?.Account.HitAndRuns, "Gazelle has no hit-and-runs.");

        Assert.IsNull(TrackerSiteClient.ParseGazelleIndex("""{"status":"failure","error":"bad token"}"""));

        var user = TrackerSiteClient.ParseGazelleUser("""{"status":"success","response":{"personal":{"warned":true},"community":{"seeding":null}}}""");

        Assert.IsTrue(user?.Warned);
        Assert.IsNull(user?.Seeding, "Hidden by the site's privacy setting.");

        var watch = new TrackerSiteStatus { Ratio = 0.5, RequiredRatio = 0.6 };
        Assert.IsTrue(watch.OnRatioWatch);
        Assert.IsTrue(watch.NeedsAttention);
    }

    [TestMethod]
    public void Changing_a_site_keeps_a_blank_key_and_starts_afresh_on_a_new_kind()
    {
        var service = new SeedCheckService(SeedCheckTests.FakeClient.Create(), null, Path.Combine(Folder, "seed-check.json"), Path.Combine(Folder, "tracker-sites.json"));
        var site = new TrackerSite { Url = "https://tracker.example.org", ApiKey = "first-key" };

        Assert.IsNull(service.SaveSite(site));
        service.Store.Sites.Add(new TrackerSiteStatus { SiteId = site.Id, HitAndRuns = 1 });

        // Renamed, key left blank: the saved key stays, and so do its readings.
        Assert.IsNull(service.SaveSite(new TrackerSite { Id = site.Id, Name = "Pier", Url = site.Url }));
        Assert.AreEqual("first-key", service.Sites.Single().ApiKey);
        Assert.AreEqual("Pier", service.Sites[0].Name);
        Assert.HasCount(1, service.Store.Sites);

        // Another kind: same key, readings start afresh.
        Assert.IsNull(service.SaveSite(new TrackerSite { Id = site.Id, Name = "Pier", Url = site.Url, Kind = TrackerSiteKind.Gazelle }));
        Assert.AreEqual("first-key", service.Sites[0].ApiKey);
        Assert.IsEmpty(service.Store.Sites);

        // A new key replaces it.
        Assert.IsNull(service.SaveSite(new TrackerSite { Id = site.Id, Name = "Pier", Url = site.Url, Kind = TrackerSiteKind.Gazelle, ApiKey = "second-key" }));
        Assert.AreEqual("second-key", service.Sites[0].ApiKey);

        // Cookies are needed when it becomes DigitalCore.
        Assert.IsNotNull(service.SaveSite(new TrackerSite { Id = site.Id, Url = site.Url, Kind = TrackerSiteKind.DigitalCore }));
    }
}
