using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Services.Metadata;

namespace Simplifiarr.Tests;

/// <summary>
/// Stands in for Jellyfin, TMDB, fanart.tv and the picture sites. Jellyfin
/// keeps each item as JSON, so an update can be read back.
/// </summary>
internal sealed class FakeMetadataWeb : HttpMessageHandler
{
    public static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 5, 6, 7, 8];

    public Dictionary<string, JsonObject> Items { get; } = [];

    /// <summary>"item id/type" -> how many pictures of it Jellyfin has.</summary>
    public Dictionary<string, int> Pictures { get; } = [];

    /// <summary>TMDB path and query (without the key) -> JSON.</summary>
    public Dictionary<string, string> Tmdb { get; } = [];

    public Dictionary<string, string> Fanart { get; } = [];

    /// <summary>TVDB path and query (after /v4) -> JSON.</summary>
    public Dictionary<string, string> Tvdb { get; } = [];

    public int TvdbLogins { get; private set; }

    public List<string> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;

        Requests.Add($"{request.Method} {uri}");

        switch (uri.Host)
        {
            case "api.themoviedb.org":
            {
                var query = string.Join('&', uri.Query.TrimStart('?').Split('&').Where(part => !part.StartsWith("api_key=")));
                var key = uri.AbsolutePath[3..] + (query.Length > 0 ? "?" + query : string.Empty);

                return Tmdb.TryGetValue(key, out var json) ? Json(json) : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            case "api4.thetvdb.com":
            {
                var path = uri.PathAndQuery[3..];

                if (path == "/login" && request.Method == HttpMethod.Post)
                {
                    TvdbLogins++;

                    return Json("{\"status\":\"success\",\"data\":{\"token\":\"tvdb-token\"}}");
                }

                if (request.Headers.Authorization?.Parameter != "tvdb-token")
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                return Tvdb.TryGetValue(path, out var tvdb) ? Json(tvdb) : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            case "webservice.fanart.tv":
                return Fanart.TryGetValue(uri.AbsolutePath.Split('/')[^1], out var art) ? Json(art) : new HttpResponseMessage(HttpStatusCode.NotFound);
            case "image.tmdb.org":
            case "assets.fanart.tv":
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Jpeg) };
        }

        var parts = uri.AbsolutePath.Trim('/').Split('/');

        if (parts is ["Users"])
        {
            return Json("""[{"Id":"admin","Policy":{"IsAdministrator":true}}]""");
        }

        if (parts is ["Items"] && request.Method == HttpMethod.Get)
        {
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            var start = int.Parse(query["StartIndex"] ?? "0");
            var wanted = query["IncludeItemTypes"] ?? "Movie";
            var parent = query["ParentId"];

            // An item with no Type is a film.
            var items =
                Items.Values
                    .Where(item => (item["Type"]?.GetValue<string>() ?? "Movie") == wanted)
                    .Where(item => parent is null || item["SeriesId"]?.GetValue<string>() == parent);

            return Json(new JsonObject { ["Items"] = new JsonArray(items.Skip(start).Select(item => (JsonNode?)item.DeepClone()).ToArray()) }.ToJsonString());
        }

        if (parts is ["Users", _, "Items", var itemId])
        {
            return Items.TryGetValue(itemId, out var item) ? Json(item.ToJsonString()) : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (parts is ["Items", var updated] && request.Method == HttpMethod.Post)
        {
            Items[updated] = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();

            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        if (parts is ["Items", var pictured, "Images", var type, ..])
        {
            var key = $"{pictured}/{type}";

            Pictures[key] = Pictures.GetValueOrDefault(key) + (request.Method == HttpMethod.Delete ? -1 : 1);

            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        if (parts is ["Library", "Media", "Updated"])
        {
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

[TestClass]
public class MetadataPlannerTests
{
    private static readonly IReadOnlyList<MetadataField> Fields = MetadataFields.Movie;

    private static MetadataItem Item(Dictionary<string, List<string>> current, params string[] lockedFields) =>
        new()
        {
            Id = "1",
            Kind = MetadataKind.Movies,
            Name = "Lantern Bay",
            Year = 2019,
            Path = @"X:\Films\Lantern Bay (2019)\Lantern Bay (2019).mkv",
            Current = current,
            LockedFields = lockedFields
        };

    private static MetadataFound Found(string source, Dictionary<string, List<string>> values) =>
        new() { Source = source, Values = values };

    [TestMethod]
    public void Only_empty_fields_are_filled_unless_the_tab_overwrites()
    {
        var item = Item(new() { [MetadataFields.Title] = ["Lantern Bay"], [MetadataFields.Genres] = ["Drama"] });

        var tmdb = Found("TMDB", new()
        {
            [MetadataFields.Title] = ["Lantern Bay"],
            [MetadataFields.Genres] = ["Drama", "Mystery"],
            [MetadataFields.Plot] = ["A keeper finds a letter."]
        });

        var fill = MetadataPlanner.Plan(item, new MetadataKindRules(), Fields, ["TMDB"], [tmdb]);

        CollectionAssert.AreEquivalent(new[] { MetadataFields.Plot }, fill.Changes.Select(change => change.Field).ToList());

        var overwrite = MetadataPlanner.Plan(item, new MetadataKindRules { Overwrite = true }, Fields, ["TMDB"], [tmdb]);

        CollectionAssert.AreEquivalent(
            new[] { MetadataFields.Plot, MetadataFields.Genres },
            overwrite.Changes.Select(change => change.Field).ToList(),
            "The same title isn't a change; the longer genre list is.");
    }

    [TestMethod]
    public void Case_spacing_and_list_order_do_not_count_as_different()
    {
        var item = Item(new()
        {
            [MetadataFields.Genres] = ["mystery", "Drama"],
            [MetadataFields.Plot] = ["A  keeper finds a letter."],
            [MetadataFields.Rating] = ["7.25"]
        });

        var tmdb = Found("TMDB", new()
        {
            [MetadataFields.Genres] = ["Drama", "Mystery"],
            [MetadataFields.Plot] = ["A keeper finds a letter."],
            [MetadataFields.Rating] = ["7.2"]
        });

        var review = MetadataPlanner.Plan(item, new MetadataKindRules { Overwrite = true }, Fields, ["TMDB"], [tmdb]);

        Assert.IsEmpty(review.Changes, string.Join(", ", review.Changes.Select(change => change.Field)));
    }

    [TestMethod]
    public void Fields_turned_off_or_locked_in_the_server_are_left_alone()
    {
        var item = Item([], MetadataFields.Plot);

        var tmdb = Found("TMDB", new()
        {
            [MetadataFields.Plot] = ["A keeper finds a letter."],
            [MetadataFields.Tagline] = ["Some letters wait."],
            [MetadataFields.Genres] = ["Drama"]
        });

        var rules = new MetadataKindRules { Off = [MetadataFields.Tagline] };

        var review = MetadataPlanner.Plan(item, rules, Fields, ["TMDB"], [tmdb]);

        CollectionAssert.AreEquivalent(new[] { MetadataFields.Genres }, review.Changes.Select(change => change.Field).ToList());
    }

    [TestMethod]
    public void A_picture_is_added_only_where_there_is_none_even_when_overwriting()
    {
        var item = Item(new() { [MetadataFields.Poster] = [JellyfinMetadataMap.Has] });

        var tmdb = Found("TMDB", new()
        {
            [MetadataFields.Poster] = ["https://image.tmdb.org/t/p/original/a.jpg"],
            [MetadataFields.Backdrop] = ["https://image.tmdb.org/t/p/original/b.jpg"]
        });

        var review = MetadataPlanner.Plan(item, new MetadataKindRules { Overwrite = true }, Fields, ["TMDB"], [tmdb]);

        CollectionAssert.AreEquivalent(new[] { MetadataFields.Backdrop }, review.Changes.Select(change => change.Field).ToList());
    }

    [TestMethod]
    public void The_source_chosen_first_for_a_field_wins_and_others_fill_in()
    {
        var item = Item([]);

        var tmdb = Found("TMDB", new()
        {
            [MetadataFields.Poster] = ["https://image.tmdb.org/t/p/original/a.jpg"],
            [MetadataFields.Backdrop] = ["https://image.tmdb.org/t/p/original/b.jpg"]
        });

        var fanart = Found("fanart.tv", new() { [MetadataFields.Poster] = ["https://assets.fanart.tv/fanart/p.jpg"] });

        var rules = new MetadataKindRules { SourceOrder = { [MetadataFields.Poster] = ["fanart.tv"], [MetadataFields.Backdrop] = ["fanart.tv"] } };

        var review = MetadataPlanner.Plan(item, rules, Fields, ["TMDB", "fanart.tv"], [tmdb, fanart]);

        Assert.AreEqual("fanart.tv", review.Changes.Single(change => change.Field == MetadataFields.Poster).Source);
        Assert.AreEqual("TMDB", review.Changes.Single(change => change.Field == MetadataFields.Backdrop).Source, "fanart.tv has no backdrop, so TMDB's is used.");
    }

    [TestMethod]
    public void Missing_ids_are_added_and_the_ones_there_are_kept()
    {
        var item = Item(new() { [MetadataFields.Ids] = ["imdb:tt0000001", "tvdb:55"], [MetadataFields.Title] = ["Lantern Bay"] });

        var tmdb = Found("TMDB", new() { [MetadataFields.Ids] = ["tmdb:42", "imdb:tt0000001"] });

        var review = MetadataPlanner.Plan(item, new MetadataKindRules(), Fields, ["TMDB"], [tmdb]);

        CollectionAssert.AreEquivalent(new[] { "imdb:tt0000001", "tvdb:55", "tmdb:42" }, review.Changes.Single().New.ToList());
    }

    [TestMethod]
    public void Nothing_is_proposed_when_the_title_was_not_found()
    {
        var review = MetadataPlanner.Plan(Item([]), new MetadataKindRules(), Fields, ["TMDB"], [new MetadataFound { Source = "TMDB", Match = MetadataMatch.None }]);

        Assert.AreEqual(MetadataMatch.None, review.Match);
        Assert.IsEmpty(review.Changes);
    }
}

[TestClass]
public class TmdbMovieSourceTests
{
    [TestMethod]
    public void One_result_with_the_same_name_and_year_is_exact_anything_else_is_to_check()
    {
        var results = new List<(string, string, string, int?)>
        {
            ("1", "Lantern Bay", "Lantern Bay", 1987),
            ("2", "Lantern Bay", "Lantern Bay", 2019),
            ("3", "Lantern Bay: The Return", "Lantern Bay: The Return", 2021)
        };

        Assert.AreEqual(("2", MetadataMatch.Exact), TmdbMovieSource.Pick(results, "Lantern  Bay", 2019));
        Assert.AreEqual(("2", MetadataMatch.Unsure), TmdbMovieSource.Pick(results, "Lantern Bay", 2020), "A year out is close, not exact.");
        Assert.AreEqual(("1", MetadataMatch.Unsure), TmdbMovieSource.Pick(results, "Lantern Bay", null));
        Assert.IsNull(TmdbMovieSource.Pick([], "Lantern Bay", 2019));
    }

    [TestMethod]
    public void A_title_and_year_come_from_a_folder_name()
    {
        Assert.AreEqual(("Lantern Bay", (int?)2019), TmdbMovieSource.FromFolder(@"X:\Films\Lantern Bay (2019)\film.mkv"));
        Assert.AreEqual(("Lantern Bay", (int?)2019), TmdbMovieSource.FromFolder(@"X:\Films\Lantern.Bay.2019.1080p.BluRay\film.mkv"));
        Assert.IsNull(TmdbMovieSource.FromFolder(@"X:\Films\Lantern Bay\film.mkv"));
    }

    [TestMethod]
    public void A_films_details_become_fields()
    {
        using var document = JsonDocument.Parse(TestMovieJson);

        var values = TmdbMovieSource.Values(document.RootElement, "US");

        Assert.AreEqual("Lantern Bay", values[MetadataFields.Title].Single());
        Assert.AreEqual("2019", values[MetadataFields.Year].Single());
        Assert.AreEqual("PG-13", values[MetadataFields.ContentRating].Single(), "The theatrical rating, not the TV one.");
        Assert.AreEqual("7.3", values[MetadataFields.Rating].Single());
        CollectionAssert.AreEqual(new[] { "Drama", "Mystery" }, values[MetadataFields.Genres]);
        CollectionAssert.AreEqual(new[] { "Ada Moss|Nell", "Bo Finch" }, values[MetadataFields.Cast]);
        CollectionAssert.AreEqual(new[] { "Cy Hart" }, values[MetadataFields.Directors]);
        CollectionAssert.AreEqual(new[] { "Di Lane" }, values[MetadataFields.Writers]);
        CollectionAssert.AreEqual(new[] { "tmdb:42", "imdb:tt0000042" }, values[MetadataFields.Ids]);
        Assert.AreEqual("https://image.tmdb.org/t/p/original/poster.jpg", values[MetadataFields.Poster].Single());
    }

    internal const string TestMovieJson = """
        {
          "id": 42, "imdb_id": "tt0000042", "title": "Lantern Bay", "original_title": "Lantern Bay",
          "release_date": "2019-05-03", "overview": "A keeper finds a letter.", "tagline": "Some letters wait.",
          "genres": [{"id":1,"name":"Drama"},{"id":2,"name":"Mystery"}],
          "production_companies": [{"name":"Gull Pictures"}],
          "vote_average": 7.31, "vote_count": 120,
          "poster_path": "/poster.jpg", "backdrop_path": "/backdrop.jpg",
          "release_dates": {"results": [
            {"iso_3166_1":"GB","release_dates":[{"certification":"12A","type":3}]},
            {"iso_3166_1":"US","release_dates":[{"certification":"TV-14","type":6},{"certification":"PG-13","type":3}]}
          ]},
          "credits": {
            "cast": [{"name":"Ada Moss","character":"Nell"},{"name":"Bo Finch","character":""}],
            "crew": [{"name":"Cy Hart","job":"Director","department":"Directing"},{"name":"Di Lane","job":"Screenplay","department":"Writing"},{"name":"Di Lane","job":"Story","department":"Writing"}]
          }
        }
        """;
}

[TestClass]
public class MovieNfoWriterTests : TempFolderTest
{
    [TestMethod]
    public void An_existing_nfo_keeps_everything_but_the_fields_changed()
    {
        const string existing = """
            <?xml version="1.0" encoding="utf-8"?>
            <movie>
              <title>Lantern Bay</title>
              <genre>Drama</genre>
              <genre>Old</genre>
              <fileinfo><streamdetails><video><codec>hevc</codec></video></streamdetails></fileinfo>
              <custom>kept</custom>
            </movie>
            """;

        var text =
            MovieNfoWriter.Write(
                existing,
                [
                    new MetadataChange(MetadataFields.Genres, ["Drama", "Old"], ["Drama", "Mystery"], "TMDB"),
                    new MetadataChange(MetadataFields.Plot, [], ["A keeper finds a letter."], "TMDB"),
                    new MetadataChange(MetadataFields.Cast, [], ["Ada Moss|Nell"], "TMDB"),
                    new MetadataChange(MetadataFields.Ids, [], ["tmdb:42", "imdb:tt0000042"], "TMDB")
                ]);

        var movie = XDocument.Parse(text).Root!;

        CollectionAssert.AreEqual(new[] { "Drama", "Mystery" }, movie.Elements("genre").Select(genre => genre.Value).ToList());
        Assert.AreEqual("A keeper finds a letter.", movie.Element("plot")!.Value);
        Assert.AreEqual("hevc", movie.Element("fileinfo")!.Descendants("codec").Single().Value);
        Assert.AreEqual("kept", movie.Element("custom")!.Value);
        Assert.AreEqual("Lantern Bay", movie.Element("title")!.Value);
        Assert.AreEqual("Nell", movie.Element("actor")!.Element("role")!.Value);
        Assert.AreEqual("true", movie.Elements("uniqueid").Single(id => id.Attribute("type")!.Value == "tmdb").Attribute("default")!.Value);
    }

    [TestMethod]
    public void A_releases_text_notes_are_never_written_over()
    {
        var folder = Path.Combine(Folder, "Lantern Bay (2019)");
        Directory.CreateDirectory(folder);

        var video = Path.Combine(folder, "Lantern Bay (2019).mkv");
        File.WriteAllText(video, "x");
        File.WriteAllText(Path.Combine(folder, "Lantern Bay (2019).nfo"), "GROUP presents ... release notes");

        Assert.AreEqual(Path.Combine(folder, "movie.nfo"), MovieNfoWriter.PathFor(video, out _));

        File.WriteAllText(Path.Combine(folder, "Other Film.mkv"), "x");

        Assert.IsNull(MovieNfoWriter.PathFor(video, out var problem), "Two films share the folder, so movie.nfo would be wrong.");
        Assert.IsNotNull(problem);
    }

    [TestMethod]
    public void A_films_own_nfo_is_used_when_there_is_one()
    {
        var folder = Path.Combine(Folder, "Lantern Bay (2019)");
        Directory.CreateDirectory(folder);

        var video = Path.Combine(folder, "Lantern Bay (2019).mkv");
        File.WriteAllText(video, "x");
        File.WriteAllText(Path.Combine(folder, "movie.nfo"), "<movie><title>Lantern Bay</title></movie>");

        Assert.AreEqual(Path.Combine(folder, "movie.nfo"), MovieNfoWriter.PathFor(video, out _));
    }
}

[TestClass]
public class JellyfinMetadataMapTests
{
    [TestMethod]
    public void An_items_fields_and_locks_are_read()
    {
        using var document = JsonDocument.Parse("""
            {
              "Id": "9", "Name": "Lantern Bay", "ProductionYear": 2019, "Path": "X:\\f.mkv",
              "Genres": ["Drama"], "Studios": [{"Name":"Gull Pictures"}], "CommunityRating": 7.25,
              "People": [{"Name":"Ada Moss","Role":"Nell","Type":"Actor"},{"Name":"Cy Hart","Type":"Director"},{"Name":"Ed Pike","Type":"Producer"}],
              "ProviderIds": {"Tmdb":"42","Imdb":""},
              "ImageTags": {"Primary":"abc"}, "BackdropImageTags": [],
              "LockedFields": ["Overview"]
            }
            """);

        var item = JellyfinMetadataMap.FromJellyfin(document.RootElement, MetadataKind.Movies);

        Assert.AreEqual("Lantern Bay", item.Name);
        Assert.AreEqual(2019, item.Year);
        CollectionAssert.AreEqual(new[] { "Ada Moss|Nell" }, item.Get(MetadataFields.Cast).ToList());
        CollectionAssert.AreEqual(new[] { "Cy Hart" }, item.Get(MetadataFields.Directors).ToList());
        CollectionAssert.AreEqual(new[] { "tmdb:42" }, item.Get(MetadataFields.Ids).ToList(), "An empty id isn't an id.");
        Assert.AreEqual(JellyfinMetadataMap.Has, item.Get(MetadataFields.Poster).Single());
        Assert.IsEmpty(item.Get(MetadataFields.Backdrop));
        Assert.IsTrue(item.LockedFields.Contains(MetadataFields.Plot));
        Assert.AreEqual("7.3", item.Get(MetadataFields.Rating).Single());
    }

    [TestMethod]
    public void Changing_actors_keeps_the_other_people_and_every_other_field()
    {
        const string json = """
            {"Id":"9","Name":"Lantern Bay","Overview":"old","Custom":{"a":1},
             "People":[{"Name":"Ada Moss","Id":"p1","Type":"Actor","Role":"Nell"},{"Name":"Cy Hart","Type":"Director"}],
             "ProviderIds":{"Imdb":"tt0000042"}}
            """;

        var updated =
            JsonNode.Parse(
                JellyfinMetadataMap.Apply(
                    json,
                    [
                        new MetadataChange(MetadataFields.Cast, [], ["Ada Moss|Nell Grey", "Bo Finch"], "TMDB"),
                        new MetadataChange(MetadataFields.Plot, [], ["A keeper finds a letter."], "TMDB"),
                        new MetadataChange(MetadataFields.Ids, [], ["imdb:tt0000042", "tmdb:42"], "TMDB")
                    ]))!.AsObject();

        var people = updated["People"]!.AsArray().Select(person => person!.AsObject()).ToList();

        Assert.AreEqual("A keeper finds a letter.", updated["Overview"]!.GetValue<string>());
        Assert.AreEqual(1, updated["Custom"]!["a"]!.GetValue<int>());
        Assert.AreEqual("Cy Hart", people.Single(person => person["Type"]!.GetValue<string>() == "Director")["Name"]!.GetValue<string>());
        Assert.AreEqual("p1", people.Single(person => person["Name"]!.GetValue<string>() == "Ada Moss")["Id"]!.GetValue<string>(), "Someone already there keeps their id.");
        Assert.AreEqual("Nell Grey", people.Single(person => person["Name"]!.GetValue<string>() == "Ada Moss")["Role"]!.GetValue<string>());
        Assert.AreEqual("42", updated["ProviderIds"]!["Tmdb"]!.GetValue<string>());
        Assert.AreEqual("tt0000042", updated["ProviderIds"]!["Imdb"]!.GetValue<string>());
    }
}

[TestClass]
public class MetadataFixerServiceTests : TempFolderTest
{
    private FakeMetadataWeb _web = default!;
    private JellyfinSettings _settings = default!;
    private MetadataFixerService _fixer = default!;
    private string _video = string.Empty;

    [TestInitialize]
    public void Build()
    {
        _web = new FakeMetadataWeb();
        _settings = new JellyfinSettings();
        _settings.Settings.TmdbApiKey = "0123456789abcdef0123456789abcdef";
        _settings.Settings.FanartApiKey = "fanart-key";

        var http = new HttpClient(_web);

        _fixer =
            new MetadataFixerService(
                new JellyfinClient(http, _settings),
                _settings,
                new HistoryService(_settings),
                http,
                [new TmdbMovieSource(http), new FanartMovieSource(http)],
                Path.Combine(Folder, "data"));

        var folder = Path.Combine(Folder, "Lantern Bay (2019)");
        Directory.CreateDirectory(folder);
        _video = Path.Combine(folder, "Lantern Bay (2019).mkv");
        File.WriteAllText(_video, "film");

        _web.Items["9"] = new JsonObject
        {
            ["Id"] = "9",
            ["Name"] = "Lantern Bay",
            ["ProductionYear"] = 2019,
            ["Path"] = _video,
            ["Genres"] = new JsonArray("Drama", "Mystery"),
            ["ProviderIds"] = new JsonObject(),
            ["People"] = new JsonArray(),
            ["Keep"] = "this"
        };

        _web.Tmdb["search/movie?query=Lantern%20Bay&include_adult=false&language=en-US&year=2019"] =
            """{"results":[{"id":42,"title":"Lantern Bay","original_title":"Lantern Bay","release_date":"2019-05-03"}]}""";
        _web.Tmdb["movie/42?append_to_response=credits,release_dates,external_ids&language=en-US"] = TmdbMovieSourceTests.TestMovieJson;
        _web.Fanart["42"] = """{"movieposter":[{"url":"https://assets.fanart.tv/fanart/p.jpg","lang":"en","likes":"3"}]}""";
    }

    [TestMethod]
    public async Task A_check_finds_what_is_missing_and_apply_writes_the_nfo_the_poster_and_jellyfin_then_undo_puts_it_back()
    {
        await _fixer.ScanAsync(MetadataKind.Movies);

        var state = _fixer.State(MetadataKind.Movies);
        Assert.IsNull(state.Error, state.Error);

        var review = state.Reviews.Single();

        Assert.AreEqual(MetadataMatch.Exact, review.Match);
        Assert.IsFalse(review.Changes.Any(change => change.Field == MetadataFields.Genres), "It already has genres.");
        Assert.AreEqual("TMDB", review.Changes.Single(change => change.Field == MetadataFields.Poster).Source, "TMDB comes first unless the rules say otherwise.");

        var result = await _fixer.ApplyAsync(MetadataKind.Movies, [new MetadataApply(review, [MetadataFields.Plot, MetadataFields.Poster, MetadataFields.Ids])]);

        Assert.AreEqual(1, result.Fixed, string.Join(" ", result.Problems));

        var nfo = Path.Combine(Path.GetDirectoryName(_video)!, "Lantern Bay (2019).nfo");
        var movie = XDocument.Load(nfo).Root!;

        Assert.AreEqual("A keeper finds a letter.", movie.Element("plot")!.Value);
        Assert.IsNull(movie.Element("tagline"), "Only the ticked fields are written.");
        Assert.IsTrue(File.Exists(Path.Combine(Path.GetDirectoryName(_video)!, "poster.jpg")));
        Assert.AreEqual(1, _web.Pictures["9/Primary"]);
        Assert.AreEqual("A keeper finds a letter.", _web.Items["9"]["Overview"]!.GetValue<string>());
        Assert.AreEqual("42", _web.Items["9"]["ProviderIds"]!["Tmdb"]!.GetValue<string>());
        Assert.AreEqual("this", _web.Items["9"]["Keep"]!.GetValue<string>());

        var left = state.Reviews.Single();
        Assert.IsFalse(left.Changes.Any(change => change.Field == MetadataFields.Plot), "What was applied isn't waiting any more.");
        Assert.IsTrue(left.Changes.Any(change => change.Field == MetadataFields.Tagline));

        var undo = _fixer.Undos(MetadataKind.Movies).Single();
        var (done, message) = await _fixer.UndoAsync(undo.Id);

        Assert.IsTrue(done, message);
        Assert.IsFalse(File.Exists(nfo));
        Assert.IsFalse(File.Exists(Path.Combine(Path.GetDirectoryName(_video)!, "poster.jpg")));
        Assert.AreEqual(0, _web.Pictures["9/Primary"]);
        Assert.IsNull(_web.Items["9"]["Overview"]);
        Assert.IsEmpty(_fixer.Undos(MetadataKind.Movies));
    }

    [TestMethod]
    public async Task A_locked_title_is_never_looked_up_and_a_complete_one_costs_no_lookups()
    {
        _fixer.Lock(MetadataKind.Movies, _video);

        await _fixer.ScanAsync(MetadataKind.Movies);

        Assert.AreEqual(0, _fixer.State(MetadataKind.Movies).Total);
        Assert.IsFalse(_web.Requests.Any(request => request.Contains("themoviedb")));

        _fixer.Unlock(MetadataKind.Movies, _video);

        // Every field on is already filled.
        _settings.Settings.MetadataRules.For(MetadataKind.Movies).Off =
            MetadataFields.Movie.Select(field => field.Key).Where(key => key != MetadataFields.Genres).ToList();

        await _fixer.ScanAsync(MetadataKind.Movies);

        Assert.AreEqual(1, _fixer.State(MetadataKind.Movies).Complete);
        Assert.IsFalse(_web.Requests.Any(request => request.Contains("themoviedb")));
    }

    [TestMethod]
    public async Task Details_typed_in_are_saved_but_not_for_a_film_whose_file_is_gone()
    {
        var item = (await _fixer.ItemToEditAsync(MetadataKind.Movies, "9"))!;
        var change = new MetadataChange(MetadataFields.Title, ["Lantern Bay"], ["Lantern Bay Again"], MetadataEdit.ByHand);

        Assert.IsNull(MetadataFixerService.NotOnDisk(MetadataKind.Movies, item));
        Assert.IsTrue((await _fixer.EditAsync(MetadataKind.Movies, item, [change])).Saved);
        Assert.AreEqual("Lantern Bay Again", _web.Items["9"]["Name"]!.GetValue<string>());

        // Its drive was emptied: Jellyfin still lists it.
        File.Delete(_video);
        _web.Requests.Clear();

        var result = await _fixer.EditAsync(MetadataKind.Movies, item, [change with { New = ["Pier"] }]);

        Assert.IsFalse(result.Saved);
        StringAssert.Contains(result.Message, _video);
        Assert.IsEmpty(_web.Requests, "Nothing is looked up or written.");
        Assert.AreEqual("Lantern Bay Again", _web.Items["9"]["Name"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task A_title_can_be_pointed_at_the_right_film_by_hand()
    {
        _web.Tmdb["movie/77?append_to_response=credits,release_dates,external_ids&language=en-US"] =
            TmdbMovieSourceTests.TestMovieJson.Replace("\"id\": 42", "\"id\": 77").Replace("Lantern Bay", "Lantern Bay Redux");

        var review = await _fixer.RecheckAsync(MetadataKind.Movies, "9", "77");

        Assert.AreEqual(MetadataMatch.Exact, review.Match);
        Assert.AreEqual("Lantern Bay Redux (2019)", review.FoundAs);
        Assert.IsTrue(review.Changes.Single(change => change.Field == MetadataFields.Ids).New.Contains("tmdb:77"));
    }

    [TestMethod]
    public async Task A_folders_own_id_is_used_before_any_search()
    {
        var folder = Path.Combine(Folder, "Lantern Bay Directors Cut [tmdbid-42]");
        Directory.CreateDirectory(folder);
        _web.Items["9"]["Path"] = Path.Combine(folder, "Lantern Bay Directors Cut.mkv");
        _web.Items["9"]["Name"] = "Lantern Bay Directors Cut";

        await _fixer.ScanAsync(MetadataKind.Movies);

        var review = _fixer.State(MetadataKind.Movies).Reviews.Single();

        Assert.AreEqual(MetadataMatch.Exact, review.Match);
        Assert.AreEqual("TMDB", review.MatchSource);
        Assert.IsFalse(_web.Requests.Any(request => request.Contains("search/movie")), "Its id said which film: no search.");
        Assert.IsTrue(review.Changes.Single(change => change.Field == MetadataFields.Ids).New.Contains("tmdb:42"));
    }

    [TestMethod]
    public async Task A_folders_id_wins_over_a_different_one_the_server_has()
    {
        var folder = Path.Combine(Folder, "Lantern Bay (2019) [tmdbid-42]");
        Directory.CreateDirectory(folder);
        _web.Items["9"]["Path"] = Path.Combine(folder, "Lantern Bay (2019).mkv");
        _web.Items["9"]["ProviderIds"] = new JsonObject { ["Tmdb"] = "99", ["Imdb"] = "tt0000099" };

        // Every field on is filled: it'd be skipped, but for the ids disagreeing.
        _settings.Settings.MetadataRules.For(MetadataKind.Movies).Off =
            MetadataFields.Movie.Select(field => field.Key).Where(key => key != MetadataFields.Genres && key != MetadataFields.Ids).ToList();

        await _fixer.ScanAsync(MetadataKind.Movies);

        var review = _fixer.State(MetadataKind.Movies).Reviews.Single();

        Assert.AreEqual(MetadataMatch.Exact, review.Match);
        Assert.IsFalse(_web.Requests.Any(request => request.Contains("movie/99")), "The server's id is the wrong film's.");

        var ids = review.Changes.Single(change => change.Field == MetadataFields.Ids);
        Assert.IsTrue(ids.New.Contains("tmdb:42"));
        Assert.IsFalse(ids.New.Contains("tmdb:99"));
    }

    [TestMethod]
    public async Task Without_a_tmdb_key_the_check_says_what_to_do()
    {
        _settings.Settings.TmdbApiKey = string.Empty;

        await _fixer.ScanAsync(MetadataKind.Movies);

        StringAssert.Contains(_fixer.State(MetadataKind.Movies).Error, "TMDB API key");
    }
}
