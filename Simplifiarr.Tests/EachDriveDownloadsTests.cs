using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;

namespace Simplifiarr.Tests;

/// <summary>Setup when Settings has "Each drive has its own downloads".</summary>
[TestClass]
public class EachDriveDownloadsTests
{
    // Radarr with libraries on C, D and E, and one film on each of D and E.
    private sealed class FakeRadarr : HttpMessageHandler
    {
        public Dictionary<string, string> Answers { get; } = new()
        {
            ["/api/v3/config/mediamanagement"] = """{"id":1,"copyUsingHardlinks":true}""",
            ["/api/v3/rootfolder"] = """[{"path":"C:\\Movies"},{"path":"D:\\Movies"},{"path":"E:\\Movies"}]""",
            ["/api/v3/downloadclient"] = Clients(("Main", "movies", null), ("D drive", "movies-d", 4), ("E drive", "movies-e", 5)),
            ["/api/v3/movie"] =
                """
                [{"id":1,"path":"D:\\Movies\\Night Pier (2021)","rootFolderPath":"D:\\Movies","tags":[4]},
                 {"id":2,"path":"E:\\Movies\\Harbour (2019)","rootFolderPath":"E:\\Movies","tags":[5]}]
                """,
            ["/api/v3/autotagging"] = "[]",
            ["/api/v3/tag"] = """[{"id":4,"label":"d"},{"id":5,"label":"e"}]"""
        };

        public List<(string Method, string Path, JsonObject Body)> Sent { get; } = [];

        /// <summary>What it says of a new download client instead of keeping it.</summary>
        public string? Refusal { get; set; }

        public static string Clients(params (string Name, string Category, int? Tag)[] clients) =>
            new JsonArray(
                clients
                    .Select(client => (JsonNode)new JsonObject
                    {
                        ["name"] = client.Name,
                        ["enable"] = true,
                        ["implementation"] = "QBittorrent",
                        ["tags"] = client.Tag is { } tag ? new JsonArray(tag) : new JsonArray(),
                        ["fields"] = new JsonArray(new JsonObject { ["name"] = "movieCategory", ["value"] = client.Category })
                    })
                    .ToArray()).ToJsonString();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;

            if (request.Method != HttpMethod.Get)
            {
                var body = (JsonObject)JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;

                Sent.Add((request.Method.Method, request.RequestUri.PathAndQuery, body));

                if (path == "/api/v3/downloadclient" && Refusal is not null && !request.RequestUri.Query.Contains("forceSave=true"))
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(Refusal) };
                }

                // What's added is there the next time it's asked for.
                if (request.Method == HttpMethod.Post && path is "/api/v3/downloadclient" or "/api/v3/tag" or "/api/v3/autotagging")
                {
                    var all = JsonNode.Parse(Answers[path])!.AsArray();
                    var kept = body.DeepClone();

                    kept["id"] = 100 + all.Count;
                    all.Add(kept);
                    Answers[path] = all.ToJsonString();
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            }

            return Answers.TryGetValue(path, out var answer)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private readonly FakeRadarr _radarr = new();

    private readonly SimplifiarrSettings _settings = new()
    {
        RadarrUrl = "http://radarr",
        RadarrApiKey = "key",
        DriveProfiles =
        [
            new DriveProfile { Name = "C", DownloadPath = @"C:\Torrents", MovieLibraryPath = @"C:\Movies" },
            new DriveProfile { Name = "D", DownloadPath = @"D:\Torrents", MovieLibraryPath = @"D:\Movies" },
            new DriveProfile { Name = "E", DownloadPath = @"E:\Torrents", MovieLibraryPath = @"E:\Movies" }
        ]
    };

    private bool _movesWithCategory = true;
    private bool _ignoresCategoryFolders;

    private FakeTorrentClient? _client;

    private StackSetupService Setup() =>
        new(
            new HttpClient(_radarr),
            new DriveSettings(_settings),
            _client ??= new FakeTorrentClient
            {
                Layout =
                    new TorrentClientLayout(
                        @"C:\Torrents",
                        new Dictionary<string, string> { ["movies"] = "", ["movies-d"] = "D:/Torrents", ["movies-e"] = "E:/Torrents", ["done"] = "", ["done-d"] = "D:/Done" })
                    {
                        MovesWithCategory = _movesWithCategory,
                        IgnoresCategoryFolders = _ignoresCategoryFolders
                    }
            },
            JellyfinOnlyTests.Stub.Of<IJellyfinClient>().Fake);

    private async Task<SetupCheck> CheckAsync(string id) =>
        (await Setup().CheckAsync()).Single(check => check.Id == id);

    [TestMethod]
    public async Task Downloads_on_each_drive_is_not_a_problem()
    {
        await Setup().FixAsync("movies-autotag");
        _radarr.Answers["/api/v3/autotagging"] = new JsonArray(_radarr.Sent.Select(sent => sent.Body.DeepClone()).ToArray()).ToJsonString();

        var checks = await Setup().CheckAsync();

        Assert.IsFalse(checks.Any(check => check.Id == "downloads-drive"), "Leaving it on each drive is a choice, not something to finish.");

        Assert.AreEqual(
            string.Empty,
            string.Join("\n", checks.Where(check => check.Status is SetupStatus.CanFix or SetupStatus.Manual)));
    }

    [TestMethod]
    public async Task A_picked_drive_that_is_gone_is_pointed_out()
    {
        _settings.DownloadsDrive = "Old drive";

        var check = await CheckAsync("downloads-drive");

        Assert.AreEqual(SetupStatus.Manual, check.Status);
        StringAssert.Contains(check.Detail, "Old drive");
    }

    [TestMethod]
    public async Task A_library_drive_nothing_downloads_to_is_named_with_its_folder()
    {
        _radarr.Answers["/api/v3/downloadclient"] = FakeRadarr.Clients(("Main", "movies", null), ("D drive", "movies-d", 4));

        var check = await CheckAsync("movies-client");

        Assert.AreEqual(SetupStatus.CanFix, check.Status);
        StringAssert.Contains(check.Detail, @"E:\ (E:\Torrents)");
        Assert.IsFalse(check.Detail.Contains(@"D:\"), check.Detail);
    }

    [TestMethod]
    public async Task Clients_without_tags_on_two_drives_are_pointed_out()
    {
        _radarr.Answers["/api/v3/downloadclient"] =
            FakeRadarr.Clients(("Main", "movies", null), ("D drive", "movies-d", null), ("E drive", "movies-e", 5));

        var check = await CheckAsync("movies-client");

        Assert.AreEqual(SetupStatus.Manual, check.Status);
        StringAssert.Contains(check.Detail, "no tags but save to different drives");
    }

    [TestMethod]
    public async Task Titles_are_still_retagged_when_every_client_has_a_tag()
    {
        _radarr.Answers["/api/v3/downloadclient"] =
            FakeRadarr.Clients(("Main", "movies", 3), ("D drive", "movies-d", 4), ("E drive", "movies-e", 5));
        _radarr.Answers["/api/v3/movie"] = """[{"id":1,"path":"D:\\Movies\\Night Pier (2021)","rootFolderPath":"D:\\Movies","tags":[5]}]""";

        Assert.AreEqual(SetupStatus.CanFix, (await CheckAsync("movies-tags")).Status);
        Assert.IsNull(await Setup().FixAsync("movies-tags"));

        CollectionAssert.AreEqual(
            new[] { "remove 5", "add 4" },
            _radarr.Sent.Select(sent => $"{sent.Body["applyTags"]} {sent.Body["tags"]![0]}").ToArray());
    }

    [TestMethod]
    public async Task New_titles_get_their_drives_tag_from_an_auto_tagging_rule()
    {
        Assert.AreEqual(SetupStatus.CanFix, (await CheckAsync("movies-autotag")).Status);
        Assert.IsNull(await Setup().FixAsync("movies-autotag"));

        // C is where titles without a tag go, so it needs no rule.
        CollectionAssert.AreEqual(
            new[] { @"D:\Movies 4", @"E:\Movies 5" },
            _radarr.Sent.Select(sent => $"{sent.Body["specifications"]![0]!["fields"]![0]!["value"]} {sent.Body["tags"]![0]}").ToArray());

        Assert.IsTrue(_radarr.Sent.All(sent => sent is { Method: "POST", Path: "/api/v3/autotagging" }));
        Assert.IsTrue(_radarr.Sent.All(sent => !sent.Body["removeTagsAutomatically"]!.GetValue<bool>()));
    }

    [TestMethod]
    public async Task A_rule_made_before_is_put_right_rather_than_added_twice()
    {
        _radarr.Answers["/api/v3/autotagging"] =
            """
            [{"id":7,"name":"Simplifiarr: D:\\Movies","tags":[99],
              "specifications":[{"implementation":"RootFolderSpecification","negate":false,"fields":[{"name":"value","value":"D:\\Movies"}]}]},
             {"id":8,"name":"Mine","tags":[5],
              "specifications":[{"implementation":"RootFolderSpecification","negate":false,"fields":[{"name":"value","value":"E:\\Movies\\"}]}]}]
            """;

        Assert.IsNull(await Setup().FixAsync("movies-autotag"));

        var sent = _radarr.Sent.Single();

        Assert.AreEqual("PUT", sent.Method);
        Assert.AreEqual("/api/v3/autotagging/7", sent.Path);
        Assert.AreEqual(7, sent.Body["id"]!.GetValue<int>());
        Assert.AreEqual(4, sent.Body["tags"]![0]!.GetValue<int>());
    }

    [TestMethod]
    public async Task A_Radarr_without_auto_tagging_is_not_a_failure()
    {
        _radarr.Answers.Remove("/api/v3/autotagging");

        Assert.AreEqual(SetupStatus.Skipped, (await CheckAsync("movies-autotag")).Status);
    }

    [TestMethod]
    public async Task With_one_downloads_drive_a_library_elsewhere_gets_its_tag_too()
    {
        _settings.DownloadsDrive = "C";

        var check = await CheckAsync("movies-autotag");

        Assert.AreEqual(SetupStatus.CanFix, check.Status);
        StringAssert.Contains(check.Detail, @"D:\Movies, E:\Movies");
    }

    // Only C has a client, which signs in; the film on D has no tag yet.
    private void OnlyMain()
    {
        var clients = JsonNode.Parse(FakeRadarr.Clients(("Main", "movies", null)))!.AsArray();

        clients[0]!["id"] = 1;

        foreach (var (name, value) in new[] { ("movieImportedCategory", "done"), ("username", "someone"), ("password", "********"), ("apiKey", "") })
        {
            clients[0]!["fields"]!.AsArray().Add(new JsonObject { ["name"] = name, ["value"] = value });
        }

        _radarr.Answers["/api/v3/downloadclient"] = clients.ToJsonString();
        _radarr.Answers["/api/v3/movie"] = """[{"id":1,"path":"D:\\Movies\\Night Pier (2021)","rootFolderPath":"D:\\Movies","tags":[]}]""";
        _settings.TorrentClientUsername = "someone";
        _settings.TorrentClientPassword = "made-up";
    }

    private List<JsonObject> SentTo(string path) =>
        _radarr.Sent.Where(sent => sent.Path == path).Select(sent => sent.Body).ToList();

    private static string FieldOf(JsonObject client, string name) =>
        client["fields"]!.AsArray().Single(field => field!["name"]!.GetValue<string>() == name)!["value"]!.GetValue<string>();

    [TestMethod]
    public async Task One_press_adds_what_each_drive_needs()
    {
        OnlyMain();

        Assert.AreEqual("Add 2 download client(s)", (await CheckAsync("movies-client")).FixLabel);
        Assert.IsNull(await Setup().FixAsync("movies-client"));

        Assert.AreEqual(@"D:\Torrents", _client!.Layout!.Categories["radarr-d"]);
        Assert.AreEqual(@"E:\Torrents", _client.Layout.Categories["radarr-e"]);

        var clients = SentTo("/api/v3/downloadclient");

        CollectionAssert.AreEqual(new[] { "Main (D)", "Main (E)" }, clients.Select(client => client["name"]!.GetValue<string>()).ToArray());
        CollectionAssert.AreEqual(new[] { "radarr-d", "radarr-e" }, clients.Select(client => FieldOf(client, "movieCategory")).ToArray());

        foreach (var client in clients)
        {
            Assert.IsFalse(client.ContainsKey("id"), "A new one, not a change to the one copied.");
            Assert.AreEqual("made-up", FieldOf(client, "password"), "Never the stars Radarr shows.");
            Assert.AreEqual(string.Empty, FieldOf(client, "movieImportedCategory"), "That could move it to another drive.");
        }

        Assert.AreNotEqual(clients[0]["tags"]![0]!.GetValue<int>(), clients[1]["tags"]![0]!.GetValue<int>());

        // The film on D is tagged, and new ones will be.
        Assert.AreEqual(clients[0]["tags"]![0]!.GetValue<int>(), SentTo("/api/v3/movie/editor").Single()["tags"]![0]!.GetValue<int>());
        Assert.HasCount(2, SentTo("/api/v3/autotagging"));

        Assert.AreEqual(SetupStatus.Ok, (await CheckAsync("movies-client")).Status);
        Assert.AreEqual(SetupStatus.Ok, (await CheckAsync("movies-autotag")).Status);
    }

    [TestMethod]
    public async Task A_refused_client_says_why_and_trying_again_reuses_what_was_made()
    {
        OnlyMain();
        _radarr.Refusal = """[{"errorMessage":"Authentication failure","attemptedValue":"made-up","isWarning":false}]""";

        var problem = await Setup().FixAsync("movies-client");

        StringAssert.Contains(problem, "Authentication failure");
        Assert.IsFalse(problem!.Contains("made-up"), "The login stays out of messages.");
        Assert.IsEmpty(SentTo("/api/v3/autotagging"));

        _radarr.Refusal = null;
        Assert.IsNull(await Setup().FixAsync("movies-client"));

        Assert.HasCount(2, SentTo("/api/v3/tag"));
        CollectionAssert.DoesNotContain(_client!.Layout!.Categories.Keys.ToList(), "radarr-d-2");
    }

    [TestMethod]
    public async Task What_Radarr_only_warns_about_does_not_stop_it()
    {
        OnlyMain();
        _radarr.Refusal = """[{"errorMessage":"Queueing is off","isWarning":true}]""";

        Assert.IsNull(await Setup().FixAsync("movies-client"));
        Assert.HasCount(2, SentTo("/api/v3/downloadclient?forceSave=true"));
    }

    [TestMethod]
    public async Task A_category_of_that_name_for_another_folder_is_left_alone()
    {
        OnlyMain();
        Setup();
        await _client!.CreateCategoryAsync("radarr-d", @"C:\Elsewhere");

        Assert.IsNull(await Setup().FixAsync("movies-client"));

        Assert.AreEqual(@"C:\Elsewhere", _client.Layout!.Categories["radarr-d"]);
        Assert.AreEqual(@"D:\Torrents", _client.Layout.Categories["radarr-d-2"]);
    }

    [TestMethod]
    public async Task A_drive_without_a_downloads_folder_asks_for_one()
    {
        OnlyMain();

        foreach (var profile in _settings.DriveProfiles.Skip(1))
        {
            profile.DownloadPath = string.Empty;
        }

        var check = await CheckAsync("movies-client");

        Assert.AreEqual(SetupStatus.Manual, check.Status);
        StringAssert.Contains(check.Detail, "Set a downloads folder for");
    }

    // "D drive" gives what it imported this category.
    private void PostImportCategory(string category)
    {
        var clients = JsonNode.Parse(_radarr.Answers["/api/v3/downloadclient"])!.AsArray();

        clients[1]!["fields"]!.AsArray().Add(new JsonObject { ["name"] = "movieImportedCategory", ["value"] = category });
        _radarr.Answers["/api/v3/downloadclient"] = clients.ToJsonString();
    }

    [TestMethod]
    public async Task A_post_import_category_that_moves_downloads_to_another_drive_is_pointed_out()
    {
        // No folder of its own, so it follows the default one, on C.
        PostImportCategory("done");

        var check = await CheckAsync("movies-imported");

        Assert.AreEqual(SetupStatus.Manual, check.Status);
        StringAssert.Contains(check.Detail, "\"D drive\"");
        StringAssert.Contains(check.Detail, @"C:\Torrents");
    }

    [TestMethod]
    [DataRow("done-d", true)]
    [DataRow("done", false)]
    public async Task A_post_import_category_that_moves_nothing_elsewhere_is_fine(string category, bool movesWithCategory)
    {
        _movesWithCategory = movesWithCategory;
        PostImportCategory(category);

        Assert.AreEqual(SetupStatus.Ok, (await CheckAsync("movies-imported")).Status);
    }

    [TestMethod]
    public async Task A_client_that_ignores_category_folders_can_be_fixed()
    {
        _ignoresCategoryFolders = true;

        var check = await CheckAsync("client-categories");

        Assert.AreEqual(SetupStatus.CanFix, check.Status);
        StringAssert.Contains(check.Detail, "\"movies-d\"");
    }

    [TestMethod]
    public void A_tag_that_already_fits_the_drive_stays()
    {
        // Tag 1 -> C (a library of your own there), tags 2 and 3 -> F.
        var routing = new Dictionary<int, string> { [1] = @"C:\", [2] = @"F:\", [3] = @"F:\" };

        var plan =
            StackSetupService.PlanRetag(
                [
                    new(1, @"C:\Holiday\Snow Day (2015)", @"C:\Holiday", [1]),
                    new(2, @"F:\Holiday\Gift Night (2018)", @"F:\Holiday", [2, 3])
                ],
                routing,
                @"C:\");

        Assert.AreEqual(0, plan.Titles);
    }
}
