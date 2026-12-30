using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Services.Metadata;

namespace Simplifiarr.Tests;

[TestClass]
public class EpisodeNumberTests
{
    // Season 1 has 26 episodes, season 2 has 30: 27 to 30 fit both ways.
    private static readonly EpisodeList Anime =
        new("Sonarr", true, [.. Enumerable.Range(1, 26).Select(number => Listed(1, number, number)), .. Enumerable.Range(1, 30).Select(number => Listed(2, number, 26 + number)), new ListedEpisode(0, 1, null, "2019-01-01", "1", "Extra")]);

    private static ListedEpisode Listed(int season, int number, int? running) =>
        new(season, number, running, string.Empty, $"{season}{number:000}", $"Lantern tale {season} {number}");

    private static MetadataItem Item(string path, int? season = null, int? episode = null, string title = "", string show = "Lantern Guild", string id = "") =>
        new()
        {
            Id = "e", Kind = MetadataKind.Tv, Level = MetadataLevel.Episode, Name = title, Path = path, SeriesName = show, Season = season, Episode = episode,
            Current = new() { [MetadataFields.Title] = [title], [MetadataFields.Ids] = id.Length > 0 ? [$"tvdb:{id}"] : [] }
        };

    private static string? Resolved(MetadataItem item, EpisodeList? list, bool anime = true, params string[] beside) =>
        EpisodeNumbers.Resolve(item, list, anime, beside)?.Episode?.Code;

    [TestMethod]
    [DataRow("Lantern Guild 027.mkv", 27)]
    [DataRow("Lantern.Guild.027.1080p.WEB.mkv", 27)]
    [DataRow("[Group] Lantern Guild - 27v2 [1080p][ABCD1234].mkv", 27)]
    [DataRow("[Group] Lantern Guild - 105 (BD 1920x1080 x265).mkv", 105)]
    [DataRow("027 - The Harbour.mkv", 27)]
    [DataRow("Lantern Guild Episode 27.mkv", 27)]
    [DataRow("[Group] Lantern Guild [27].mkv", 27)]
    [DataRow("Lantern Guild 027 500 Lamps.mkv", 27)]
    [DataRow("Lantern Guild 1.11 - The Film.mkv", null)]
    [DataRow("Lantern Guild - 13.5.mkv", null)]
    [DataRow("Lantern Guild OVA 2.mkv", null)]
    [DataRow("Lantern Guild 2019.mkv", null)]
    [DataRow("Lantern Guild.mkv", null)]
    public void The_running_number_is_read_from_a_name(string name, int? number) =>
        Assert.AreEqual(number, EpisodeNumbers.RunningNumberIn("/tv/x/" + name, "Lantern Guild"));

    [TestMethod]
    public void A_number_in_the_shows_own_name_is_not_an_episodes()
    {
        Assert.AreEqual(5, EpisodeNumbers.RunningNumberIn("/tv/x/Route 100 05.mkv", "Route 100"));
        Assert.AreEqual((1, 2, 2), EpisodeNumbers.CodeIn("/tv/x/3x3 Lamps - 1x02.mkv", "3x3 Lamps"));
    }

    [TestMethod]
    [DataRow("Show 03x11 40,000 Boats.mkv", 3, 11, 11)]
    [DataRow("Show 06x22 4410 Lamps.mkv", 6, 22, 22)]
    [DataRow("Show.S02E05.1080p.mkv", 2, 5, 5)]
    [DataRow("Show S02E05-E06.mkv", 2, 5, 6)]
    [DataRow("Show 1x05-06.mkv", 1, 5, 6)]
    [DataRow("Show S01E05-105.mkv", 1, 5, 5)]
    public void The_season_and_episode_are_read_from_a_name(string name, int season, int first, int last) =>
        Assert.AreEqual((season, first, last), EpisodeNumbers.CodeIn("/tv/x/" + name));

    [TestMethod]
    public void A_picture_size_is_not_an_episode() =>
        Assert.IsNull(EpisodeNumbers.CodeIn("/tv/x/Show 1920x1080.mkv"));

    [TestMethod]
    public void A_running_number_past_season_1_is_the_right_episode_of_a_later_season()
    {
        Assert.AreEqual("S02E01", Resolved(Item("/tv/x/Lantern Guild 027.mkv"), Anime));
        Assert.AreEqual("S02E01", Resolved(Item("/tv/x/Season 01/Lantern Guild 027.mkv", null, 27), Anime));
        Assert.AreEqual("S02E01", Resolved(Item("/tv/x/Season 01/Lantern Guild S01E27.mkv", 1, 27), Anime));
        Assert.AreEqual("S01E05", Resolved(Item("/tv/x/Season 01/Lantern Guild 005.mkv", 1, 5), Anime));
        Assert.IsNull(Resolved(Item("/tv/x/Lantern Guild 099.mkv"), Anime));
    }

    [TestMethod]
    public void In_a_later_seasons_folder_the_other_files_tell_what_the_numbers_count()
    {
        var item = Item("/tv/x/Season 02/Lantern Guild - 28.mkv", 2, 28);

        Assert.AreEqual("S02E02", Resolved(item, Anime, true, "/tv/x/Season 02/Lantern Guild - 27.mkv", "/tv/x/Season 02/Lantern Guild - 40.mkv"));
        Assert.AreEqual("S02E28", Resolved(item, Anime, true, "/tv/x/Season 02/Lantern Guild - 01.mkv", "/tv/x/Season 02/Lantern Guild - 28.mkv"));
        Assert.AreEqual("S02E03", Resolved(Item("/tv/x/Season 02/Lantern Guild - 03.mkv", 2, 3), Anime), "Running number 3 isn't in season 2.");

        var unsure = EpisodeNumbers.Resolve(item, Anime, true, [])!;

        Assert.IsNull(unsure.Episode);
        StringAssert.Contains(unsure.Why, "S02E28");
        StringAssert.Contains(unsure.Why, "S02E02");
    }

    [TestMethod]
    public void Sonarrs_own_match_comes_first_and_a_file_with_several_is_said_to_be()
    {
        var list = Anime with
        {
            Files = new Dictionary<string, IReadOnlyList<ListedEpisode>>
            {
                [EpisodeNumbers.PathKey(@"X:\TV\Guild\Lantern Guild 030.mkv")] = [Listed(2, 9, 35)],
                [EpisodeNumbers.PathKey(@"X:\TV\Guild\Lantern Guild 031.mkv")] = [Listed(2, 1, 27), Listed(2, 2, 28)]
            }
        };

        Assert.AreEqual("S02E09", Resolved(Item(@"x:\tv\guild\Lantern Guild 030.mkv"), list));
        Assert.IsTrue(EpisodeNumbers.Resolve(Item(@"X:\TV\Guild\Lantern Guild 031.mkv"), list, true, [])!.IsSeveral);
    }

    [TestMethod]
    public void Another_show_only_goes_by_a_lone_number_with_the_title_to_match()
    {
        var list = Anime with { IsAnime = false };

        Assert.IsNull(Resolved(Item("/tv/x/Lantern Guild 027.mkv", title: "Something Else"), list, anime: false));
        Assert.AreEqual("S02E01", Resolved(Item("/tv/x/Lantern Guild 027.mkv", title: "Lantern Tale 2 1"), list, anime: false));
    }

    [TestMethod]
    public void Without_running_numbers_in_the_list_the_episodes_are_counted_but_need_a_look()
    {
        var list = new EpisodeList("TVDB", false, [Listed(1, 1, null), Listed(1, 2, null), Listed(2, 1, null)]);

        var plain = EpisodeNumbers.Resolve(Item("/tv/x/Lantern Guild 003.mkv"), list, true, [])!;
        var titled = EpisodeNumbers.Resolve(Item("/tv/x/Lantern Guild 003.mkv", title: "Lantern tale 2 1"), list, true, [])!;

        Assert.AreEqual("S02E01", plain.Episode!.Code);
        Assert.IsFalse(plain.IsCertain);
        Assert.IsTrue(titled.IsCertain);
    }

    [TestMethod]
    public void A_typed_number_is_read_in_the_usual_ways()
    {
        Assert.AreEqual((3, 11), EpisodeNumbers.Parse("S03E11"));
        Assert.AreEqual((3, 11), EpisodeNumbers.Parse(" 3x11 "));
        Assert.IsNull(EpisodeNumbers.Parse("eleven"));
        Assert.IsNull(EpisodeNumbers.Parse(null));
    }

    [TestMethod]
    public async Task Sonarrs_list_has_running_numbers_dates_and_which_file_holds_what()
    {
        var web = new FakeSonarrLists();
        var settings = new JellyfinSettings();
        settings.Settings.SonarrUrl = "http://sonarr.test";
        settings.Settings.SonarrApiKey = "key";

        var lists = new SonarrEpisodeLists(new HttpClient(web), settings);
        var show = (await lists.GetShowsAsync(CancellationToken.None)).Single();
        var list = await lists.GetAsync(show, CancellationToken.None);

        Assert.IsTrue(show.IsAnime);
        Assert.AreEqual("7001", show.TvdbId);
        Assert.AreEqual(new ListedEpisode(2, 1, 27, "2021-10-10", "8827", "The Harbour"), list.Episodes[1]);
        Assert.IsNull(list.Episodes[0].Absolute);
        Assert.AreEqual("S02E01", list.Files[EpisodeNumbers.PathKey(@"x:\tv\Guild\Lantern Guild 027.mkv")].Single().Code);
    }

    private sealed class FakeSonarrLists : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    request.RequestUri!.AbsolutePath switch
                    {
                        "/api/v3/series" => """[{"id":3,"title":"Lantern Guild","path":"X:\\TV\\Guild","tvdbId":7001,"seriesType":"anime"}]""",
                        "/api/v3/episodefile" => """[{"id":50,"path":"X:\\TV\\Guild\\Lantern Guild 027.mkv"}]""",
                        _ => """
                             [{"seasonNumber":0,"episodeNumber":1,"title":"Extra","tvdbId":8800,"episodeFileId":0},
                              {"seasonNumber":2,"episodeNumber":1,"absoluteEpisodeNumber":27,"title":"The Harbour","airDate":"2021-10-10","tvdbId":8827,"episodeFileId":50}]
                             """
                    },
                    Encoding.UTF8,
                    "application/json")
            });
    }
}

/// <summary>The whole way through the Metadata Fixer: checked, applied, undone.</summary>
[TestClass]
public class EpisodeNumberFixerTests : TempFolderTest
{
    private sealed class Lists(EpisodeList list) : ISonarrEpisodeLists
    {
        public bool Fails { get; set; }

        public Task<IReadOnlyList<SonarrListedShow>> GetShowsAsync(CancellationToken cancellationToken) =>
            Fails ? throw new HttpRequestException("down") : Task.FromResult<IReadOnlyList<SonarrListedShow>>([new(3, string.Empty, "7001", list.IsAnime)]);

        public Task<EpisodeList> GetAsync(SonarrListedShow show, CancellationToken cancellationToken) => Task.FromResult(list);
    }

    private readonly FakeMetadataWeb _web = new();
    private readonly JellyfinSettings _settings = new();
    private string _show = string.Empty;

    private static readonly EpisodeList Listed =
        new("Sonarr", true,
        [
            new(1, 1, 1, "2016-02-23", "8801", "The Long Night"),
            new(1, 2, 2, "2016-03-01", "8802", "Low Tide"),
            new(2, 1, 3, "2017-03-01", "8803", "High Water"),
            new(2, 2, 4, "2017-03-08", "8804", "40,000 Boats")
        ]);

    [TestInitialize]
    public void Build()
    {
        _settings.Settings.TmdbApiKey = "0123456789abcdef0123456789abcdef";
        _settings.Settings.TvdbApiKey = "tvdb-key";
        _show = Path.Combine(Folder, "Harbour Lights (2016)");
        Directory.CreateDirectory(_show);

        _web.Items["s1"] = new JsonObject
        {
            ["Id"] = "s1", ["Type"] = "Series", ["Name"] = "Harbour Lights", ["Path"] = _show,
            ["Genres"] = new JsonArray("Anime"), ["ProviderIds"] = new JsonObject { ["Tvdb"] = "7001", ["Tmdb"] = "500" }, ["People"] = new JsonArray()
        };
        _web.Tvdb["/series/7001/extended?meta=translations"] = TvTestData.TvdbShow;
        _web.Tvdb["/series/7001/episodes/default/eng?page=0"] =
            """
            {"data":{"episodes":[
              {"id":8801,"seasonNumber":1,"number":1,"absoluteNumber":1,"name":"The Long Night","overview":"A storm hits.","aired":"2016-02-23"},
              {"id":8802,"seasonNumber":1,"number":2,"absoluteNumber":2,"name":"Low Tide","overview":"The water goes out.","aired":"2016-03-01"},
              {"id":8803,"seasonNumber":2,"number":1,"absoluteNumber":3,"name":"High Water","overview":"It comes back.","aired":"2017-03-01"},
              {"id":8804,"seasonNumber":2,"number":2,"absoluteNumber":4,"name":"40,000 Boats","overview":"They all come home.","aired":"2017-03-08"}
            ]},"links":{"next":null}}
            """;
    }

    private MetadataFixerService Fixer(ISonarrEpisodeLists? lists, bool tvdb = true)
    {
        var http = new HttpClient(_web);

        return new MetadataFixerService(
            new JellyfinClient(http, _settings), _settings, new HistoryService(_settings), http,
            tvdb ? [new TvdbSource(http), new TmdbTvSource(new TmdbClient(http))] : [new TmdbTvSource(new TmdbClient(http))],
            Path.Combine(Folder, "data"), sonarrLists: lists);
    }

    private string Episode(string id, string file, string title, int? season = null, int? number = null, string tvdb = "")
    {
        var path = Path.Combine(_show, file);
        File.WriteAllText(path, "episode");

        var item = new JsonObject
        {
            ["Id"] = id, ["Type"] = "Episode", ["Name"] = title, ["Path"] = path, ["SeriesId"] = "s1", ["SeriesName"] = "Harbour Lights",
            ["ProviderIds"] = tvdb.Length > 0 ? new JsonObject { ["Tvdb"] = tvdb } : new JsonObject(), ["People"] = new JsonArray()
        };

        if (season is not null)
        {
            item["ParentIndexNumber"] = season;
        }

        if (number is not null)
        {
            item["IndexNumber"] = number;
        }

        _web.Items[id] = item;

        return path;
    }

    private static async Task<MetadataReview> CheckAsync(MetadataFixerService fixer, string id)
    {
        await fixer.ScanAsync(MetadataKind.Tv);

        var state = fixer.State(MetadataKind.Tv);
        Assert.IsNull(state.Error, state.Error);

        return state.Reviews.Single(review => review.Item.Id == id);
    }

    private static string? New(MetadataReview review, string field) =>
        review.Changes.SingleOrDefault(change => change.Field == field)?.New.FirstOrDefault();

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task An_anime_file_with_a_running_number_gets_its_season_and_episode_which_can_be_undone(bool sonarrFails)
    {
        var path = Episode("e3", "Harbour Lights 003.mkv", "High Water");
        var fixer = Fixer(new Lists(Listed) { Fails = sonarrFails });
        var review = await CheckAsync(fixer, "e3");

        Assert.AreEqual(MetadataMatch.Exact, review.Match, review.Problem);
        Assert.IsNull(review.Problem);
        Assert.AreEqual("S02E01", New(review, MetadataFields.Number));
        Assert.AreEqual("It comes back.", New(review, MetadataFields.Plot));

        var result = await fixer.ApplyAsync(MetadataKind.Tv, NightlyApply.Exact([review]));

        Assert.AreEqual(1, result.Fixed, string.Join(" ", result.Problems));

        var nfo = XDocument.Load(Path.ChangeExtension(path, ".nfo")).Root!;
        Assert.AreEqual("2", nfo.Elements("season").Single().Value);
        Assert.AreEqual("1", nfo.Elements("episode").Single().Value);
        Assert.AreEqual(2, _web.Items["e3"]["ParentIndexNumber"]!.GetValue<int>());
        Assert.AreEqual(1, _web.Items["e3"]["IndexNumber"]!.GetValue<int>());

        await fixer.ScanAsync(MetadataKind.Tv);
        Assert.IsFalse(fixer.State(MetadataKind.Tv).Reviews.Any(entry => entry.Item.Id == "e3" && New(entry, MetadataFields.Number) is not null), "It isn't offered twice.");

        var (done, message) = await fixer.UndoAsync(fixer.Undos(MetadataKind.Tv).First(undo => undo.ItemId == "e3").Id);

        Assert.IsTrue(done, message);
        Assert.IsFalse(_web.Items["e3"].ContainsKey("IndexNumber"));
        Assert.IsFalse(File.Exists(Path.ChangeExtension(path, ".nfo")));
    }

    [TestMethod]
    public async Task A_running_number_in_season_1_no_longer_needs_checking()
    {
        Episode("e2", "Harbour Lights 002.mkv", "Low Tide", 1, 2);

        var review = await CheckAsync(Fixer(new Lists(Listed)), "e2");

        Assert.AreEqual(MetadataMatch.Exact, review.Match, review.Problem);
        Assert.IsNull(New(review, MetadataFields.Number));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task A_daily_shows_file_is_found_by_the_day_it_aired(bool tvdb)
    {
        _web.Items["s1"]["Genres"] = new JsonArray("Talk Show");
        _web.Tmdb["tv/500?language=en-US"] = """{"seasons":[{"season_number":1,"air_date":"2016-02-23"}]}""";
        _web.Tmdb["tv/500/season/1?language=en-US"] = TvTestData.TmdbSeason1;
        _web.Tmdb["tv/500?append_to_response=credits,content_ratings,external_ids&language=en-US"] = TvTestData.TmdbShow;
        Episode("d1", "Harbour.Lights.2016.03.01.Ivy.Holt.720p.WEB.h264.mkv", "Ivy Holt");

        var review = await CheckAsync(Fixer(null, tvdb), "d1");

        Assert.AreEqual(MetadataMatch.Exact, review.Match, review.Problem);
        Assert.AreEqual("S01E02", New(review, MetadataFields.Number));
        StringAssert.Contains(review.FoundAs, "S01E02 Low Tide");
    }

    [TestMethod]
    public async Task A_day_nothing_aired_on_says_so()
    {
        Episode("d1", "Harbour.Lights.2016.03.02.Ivy.Holt.mkv", "Ivy Holt");

        var review = await CheckAsync(Fixer(null), "d1");

        Assert.AreEqual(MetadataMatch.None, review.Match);
        StringAssert.Contains(review.Problem, "aired on 2016-03-02");
    }

    [TestMethod]
    public async Task A_number_in_the_title_that_the_server_took_for_the_episode_is_put_right()
    {
        _web.Items["s1"]["Genres"] = new JsonArray("Drama");
        Episode("n1", "Harbour Lights 02x02 40,000 Boats.mkv", "40,000 Boats", null, 40);

        var review = await CheckAsync(Fixer(new Lists(Listed with { IsAnime = false })), "n1");

        Assert.AreEqual(MetadataMatch.Exact, review.Match, review.Problem);
        Assert.AreEqual("S02E02", New(review, MetadataFields.Number));
        Assert.IsNull(New(review, MetadataFields.Title), "Its title was right all along.");
    }

    [TestMethod]
    public async Task Another_episodes_number_and_details_are_replaced_but_only_after_a_look()
    {
        Episode("w1", "Harbour Lights - 03.mkv", "Low Tide", 1, 2, "8802");
        _web.Items["w1"]["Overview"] = "The water goes out.";

        var review = await CheckAsync(Fixer(new Lists(Listed)), "w1");

        Assert.AreEqual(MetadataMatch.Unsure, review.Match);
        StringAssert.Contains(review.Problem, "Jellyfin has it as S01E02");
        Assert.IsEmpty(NightlyApply.Exact([review]));
        Assert.AreEqual("S02E01", New(review, MetadataFields.Number));
        Assert.AreEqual("High Water", New(review, MetadataFields.Title));
        Assert.AreEqual("It comes back.", New(review, MetadataFields.Plot));
        CollectionAssert.Contains(review.Changes.Single(change => change.Field == MetadataFields.Ids).New.ToList(), "tvdb:8803");
    }

    [TestMethod]
    [DataRow("Harbour Lights - S01E02 - Low Tide.mkv", true)]
    [DataRow("Harbour Lights - S01E02 - High Water.mkv", false, DisplayName = "The name says it is the other one")]
    [DataRow("Harbour Lights - S01E02.mkv", false, DisplayName = "Nothing tells")]
    public async Task Details_of_the_next_episode_are_replaced_when_the_number_is_right(string file, bool replaced)
    {
        // The site counts the two-parter as one, so its episode 2 is Sonarr's 3.
        var list = new EpisodeList("Sonarr", false,
            [new(1, 1, null, "2016-02-23", "8801", "The Long Night"), new(1, 2, null, "2016-03-01", "8802", "Low Tide"), new(1, 3, null, "2017-03-01", "8803", "High Water")]);

        _web.Items["s1"]["Genres"] = new JsonArray("Drama");
        Episode("w2", file, "High Water", 1, 2, "8803");
        _web.Items["w2"]["Overview"] = "It comes back.";

        var fixer = Fixer(new Lists(list));
        await fixer.ScanAsync(MetadataKind.Tv);
        var review = fixer.State(MetadataKind.Tv).Reviews.SingleOrDefault(entry => entry.Item.Id == "w2");

        if (!replaced)
        {
            Assert.IsNull(review is null ? null : New(review, MetadataFields.Title));

            return;
        }

        Assert.AreEqual(MetadataMatch.Unsure, review!.Match);
        StringAssert.Contains(review.Problem, "another episode's");
        Assert.IsNull(New(review, MetadataFields.Number), "The number was right.");
        Assert.AreEqual("Low Tide", New(review, MetadataFields.Title));
        Assert.AreEqual("The water goes out.", New(review, MetadataFields.Plot));
    }

    [TestMethod]
    [DataRow(true, "The first ship. / The second ship.")]
    [DataRow(false, "Both ships.", DisplayName = "TMDB has the two parts as one")]
    public async Task A_double_with_the_next_episodes_details_gets_its_own(bool tvdb, string plot)
    {
        var list = new EpisodeList("Sonarr", false,
            [new(1, 1, null, "2016-02-23", "8801", "Two Ships (1)"), new(1, 2, null, "2016-02-23", "8802", "Two Ships (2)"), new(1, 3, null, "2016-03-01", "8803", "Low Tide")]);

        _web.Tvdb["/series/7001/episodes/default/eng?page=0"] =
            """
            {"data":{"episodes":[
              {"id":8801,"seasonNumber":1,"number":1,"name":"Two Ships (1)","overview":"The first ship.","aired":"2016-02-23"},
              {"id":8802,"seasonNumber":1,"number":2,"name":"Two Ships (2)","overview":"The second ship.","aired":"2016-02-23"},
              {"id":8803,"seasonNumber":1,"number":3,"name":"Low Tide","overview":"The water goes out.","aired":"2016-03-01"}
            ]},"links":{"next":null}}
            """;
        _web.Tmdb["tv/500?language=en-US"] = """{"seasons":[{"season_number":1,"air_date":"2016-02-23"}]}""";
        _web.Tmdb["tv/500/season/1?language=en-US"] =
            """
            {"episodes":[
              {"id":9001,"season_number":1,"episode_number":1,"name":"Two Ships","overview":"Both ships.","air_date":"2016-02-23"},
              {"id":9002,"season_number":1,"episode_number":2,"name":"Low Tide","overview":"The water goes out.","air_date":"2016-03-01"}
            ]}
            """;
        _web.Tmdb["tv/500?append_to_response=credits,content_ratings,external_ids&language=en-US"] = TvTestData.TmdbShow;
        _web.Items["s1"]["Genres"] = new JsonArray("Drama");

        var path = Episode("w1", "Harbour Lights - S01E01-E02 - Two Ships - DVD.mkv", "Two Ships / Low Tide", 1, 1);
        _web.Items["w1"]["IndexNumberEnd"] = 2;
        _web.Items["w1"]["Overview"] = "Both ships. / The water goes out.";

        var fixer = Fixer(new Lists(list), tvdb);
        var review = await CheckAsync(fixer, "w1");

        Assert.AreEqual(MetadataMatch.Unsure, review.Match);
        StringAssert.Contains(review.Problem, "\"Low Tide\" is S01E03");
        Assert.IsNull(New(review, MetadataFields.Number));
        Assert.AreEqual("Two Ships", New(review, MetadataFields.Title));
        Assert.AreEqual(plot, New(review, MetadataFields.Plot));

        var result = await fixer.ApplyAsync(MetadataKind.Tv, [new MetadataApply(review, [MetadataFields.Title, MetadataFields.Plot])]);

        Assert.AreEqual(1, result.Fixed, string.Join(" ", result.Problems));

        var nfo = XDocument.Load(Path.ChangeExtension(path, ".nfo")).Root!;
        Assert.AreEqual("1", nfo.Elements("episode").Single().Value);
        Assert.AreEqual("2", nfo.Elements("episodenumberend").Single().Value);
        Assert.AreEqual("Two Ships", _web.Items["w1"]["Name"]!.GetValue<string>());

        await fixer.ScanAsync(MetadataKind.Tv);
        Assert.IsFalse(fixer.State(MetadataKind.Tv).Reviews.Any(entry => entry.Item.Id == "w1"), "Put right, it isn't offered again.");
    }

    [TestMethod]
    [DataRow("Harbour Lights - S01E01-E02 - Two Ships.mkv", "Two Ships", DisplayName = "Its own title")]
    [DataRow("Harbour Lights - S01E01-E02 - Two Ships.mkv", "Two Ships (1) / Two Ships (2)", DisplayName = "Both parts")]
    [DataRow("Harbour Lights - S01E01-E02 - Two Ships.mkv", "A Title of Your Own", DisplayName = "In no list")]
    [DataRow("Harbour Lights - S01E01-E02.mkv", "Two Ships / Low Tide", DisplayName = "Nothing tells")]
    public void A_double_is_left_alone_unless_it_surely_has_anothers_title(string file, string title)
    {
        var list = new EpisodeList("Sonarr", false,
            [new(1, 1, null, "", "8801", "Two Ships (1)"), new(1, 2, null, "", "8802", "Two Ships (2)"), new(1, 3, null, "", "8803", "Low Tide")]);
        var item = new MetadataItem
        {
            Id = "w1", Kind = MetadataKind.Tv, Level = MetadataLevel.Episode, Name = title, Path = file, SeriesName = "Harbour Lights",
            Season = 1, Episode = 1, EpisodeEnd = 2, Current = new() { [MetadataFields.Title] = [title] }
        };

        Assert.IsNull(EpisodeNumbers.SeveralWithOthersDetails(item, list));
        Assert.AreEqual("S01E01-E02", item.EpisodeCodes);
    }

    [TestMethod]
    public async Task A_number_typed_in_by_hand_stands()
    {
        Episode("t1", "Harbour Lights 003.mkv", "High Water");

        var fixer = Fixer(new Lists(Listed));
        var item = (await fixer.ItemToEditAsync(MetadataKind.Tv, "t1"))!;
        var changes = MetadataEdit.Changes(item, MetadataFields.Episode, new Dictionary<string, string> { [MetadataFields.Number] = "1x2" }, "tvdb");

        Assert.AreEqual("S01E02", changes.Single().New.Single());
        Assert.IsTrue((await fixer.EditAsync(MetadataKind.Tv, item, changes)).Saved);

        await fixer.ScanAsync(MetadataKind.Tv);

        Assert.IsFalse(fixer.State(MetadataKind.Tv).Reviews.Any(review => New(review, MetadataFields.Number) is not null));
        Assert.AreEqual(2, _web.Items["t1"]["IndexNumber"]!.GetValue<int>());
    }

    [TestMethod]
    public async Task A_show_the_server_lists_in_running_order_keeps_its_numbers()
    {
        _web.Items["s1"]["DisplayOrder"] = "absolute";
        Episode("a1", "Harbour Lights 003.mkv", "High Water", 1, 3);

        var fixer = Fixer(new Lists(Listed));
        await fixer.ScanAsync(MetadataKind.Tv);

        Assert.IsFalse(fixer.State(MetadataKind.Tv).Reviews.Any(review => New(review, MetadataFields.Number) is not null));
    }

    [TestMethod]
    public async Task An_episode_nothing_tells_apart_says_what_is_missing()
    {
        Episode("u1", "Harbour Lights extra.mkv", "Something");

        var review = await CheckAsync(Fixer(new Lists(Listed)), "u1");

        Assert.AreEqual(MetadataMatch.None, review.Match);
        StringAssert.Contains(review.Problem, "no season and episode");
    }
}
