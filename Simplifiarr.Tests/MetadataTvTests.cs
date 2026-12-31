using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Services.Metadata;

namespace Simplifiarr.Tests;

/// <summary>Made-up shows only: "Harbour Lights" (2016) and its episodes.</summary>
internal static class TvTestData
{
    public const string TmdbShow = """
        {
          "id": 500,
          "name": "Harbour Lights",
          "original_name": "Harbour Lights",
          "overview": "A coastguard town keeps its secrets.",
          "first_air_date": "2016-02-23",
          "genres": [{ "id": 1, "name": "Drama" }, { "id": 2, "name": "Mystery" }],
          "networks": [{ "id": 3, "name": "Coast One" }],
          "vote_count": 120,
          "vote_average": 7.84,
          "poster_path": "/show.jpg",
          "backdrop_path": "/wide.jpg",
          "content_ratings": { "results": [{ "iso_3166_1": "GB", "rating": "15" }, { "iso_3166_1": "US", "rating": "TV-14" }] },
          "credits": { "cast": [{ "name": "Ana Ruiz", "character": "Mara" }, { "name": "Tom Vale", "character": "" }] },
          "external_ids": { "imdb_id": "tt7000001", "tvdb_id": 7001 }
        }
        """;

    public const string TmdbSeason1 = """
        {
          "season_number": 1,
          "episodes": [
            {
              "id": 9001,
              "episode_number": 1,
              "name": "The Long Night",
              "overview": "A storm cuts the town off.",
              "air_date": "2016-02-23",
              "vote_count": 10,
              "vote_average": 8.0,
              "still_path": "/still1.jpg",
              "crew": [
                { "name": "Jo Penn", "job": "Director", "department": "Directing" },
                { "name": "Lee Marsh", "job": "Writer", "department": "Writing" }
              ],
              "guest_stars": [{ "name": "Ivy Holt", "character": "Ferry captain" }]
            },
            { "id": 9002, "episode_number": 2, "name": "Low Tide", "overview": "", "air_date": "2016-03-01" }
          ]
        }
        """;

    public const string TvdbShow = """
        {
          "status": "success",
          "data": {
            "id": 7001,
            "name": "Harbour Lights",
            "year": "2016",
            "firstAired": "2016-02-23",
            "image": "https://artworks.thetvdb.com/banners/posters/7001-1.jpg",
            "genres": [{ "name": "Drama" }],
            "originalNetwork": { "name": "Coast One HD" },
            "contentRatings": [{ "name": "TV-14", "country": "usa" }],
            "characters": [
              { "name": "Mara", "personName": "Ana Ruiz", "peopleType": "Actor", "sort": 1 },
              { "name": "", "personName": "Jo Penn", "peopleType": "Director", "sort": 0 }
            ],
            "artworks": [
              { "image": "https://artworks.thetvdb.com/banners/fanart/7001-2.jpg", "type": 3, "language": null, "score": 5 },
              { "image": "https://artworks.thetvdb.com/banners/posters/7001-9.jpg", "type": 2, "language": "eng", "score": 9 }
            ],
            "remoteIds": [{ "id": "tt7000001", "sourceName": "IMDB" }, { "id": "500", "sourceName": "TheMovieDB.com" }],
            "translations": {
              "nameTranslations": [{ "name": "Harbour Lights", "language": "eng" }],
              "overviewTranslations": [{ "overview": "A town on the coast keeps its secrets.", "language": "eng" }]
            }
          }
        }
        """;

    public const string TvdbEpisodes = """
        {
          "status": "success",
          "data": {
            "episodes": [
              { "id": 8801, "seasonNumber": 1, "number": 1, "name": "The Long Night", "overview": "A storm hits.", "aired": "2016-02-23", "image": "/banners/episodes/8801.jpg" },
              { "id": 8802, "seasonNumber": 1, "number": 2, "name": "Low Tide", "overview": "The water goes out.", "aired": "2016-03-01", "image": "" }
            ]
          },
          "links": { "next": null }
        }
        """;

    public const string AniDbAnime = """
        <anime id="321" restricted="false">
          <type>TV Series</type>
          <startdate>2014-04-06</startdate>
          <titles>
            <title xml:lang="x-jat" type="main">Kumo no Machi</title>
            <title xml:lang="en" type="official">Town of Clouds</title>
            <title xml:lang="ja" type="official">雲の町</title>
          </titles>
          <description>http://anidb.net/ch100 [Sora] moves to a town above the clouds.

        Source: a publisher</description>
          <ratings><permanent count="900">7.91</permanent></ratings>
          <picture>12345.jpg</picture>
          <creators><name id="1" type="Animation Work">Studio Nimbus</name><name id="2" type="Direction">Someone</name></creators>
          <characters>
            <character id="100" type="main character in"><name>Sora</name><seiyuu id="5">Aki Mori</seiyuu></character>
            <character id="101" type="appears in"><name>Cat</name><seiyuu id="6">Nobody</seiyuu></character>
          </characters>
          <episodes>
            <episode id="7771"><epno type="1">1</epno><airdate>2014-04-06</airdate><title xml:lang="en">Arrival</title><summary>Sora arrives.</summary><rating votes="5">8.10</rating></episode>
            <episode id="7772"><epno type="2">S1</epno><title xml:lang="en">Special</title></episode>
          </episodes>
        </anime>
        """;
}

[TestClass]
public class MetadataTvSourceTests
{
    [TestMethod]
    public void A_shows_tmdb_details_become_fields()
    {
        using var document = JsonDocument.Parse(TvTestData.TmdbShow);

        var values = TmdbTvSource.SeriesValues(document.RootElement, "US");

        Assert.AreEqual("Harbour Lights", values[MetadataFields.Title].Single());
        Assert.AreEqual("2016", values[MetadataFields.Year].Single());
        Assert.AreEqual("Coast One", values[MetadataFields.Studios].Single());
        Assert.AreEqual("TV-14", values[MetadataFields.ContentRating].Single());
        Assert.AreEqual("7.8", values[MetadataFields.Rating].Single());
        CollectionAssert.AreEqual(new[] { "Ana Ruiz|Mara", "Tom Vale" }, values[MetadataFields.Cast]);
        CollectionAssert.AreEquivalent(new[] { "tmdb:500", "tvdb:7001", "imdb:tt7000001" }, values[MetadataFields.Ids]);
        Assert.AreEqual("https://image.tmdb.org/t/p/original/show.jpg", values[MetadataFields.Poster].Single());
    }

    [TestMethod]
    public void An_episode_from_a_tmdb_season_becomes_fields()
    {
        using var document = JsonDocument.Parse(TvTestData.TmdbSeason1);

        var values = TmdbTvSource.EpisodeValues(document.RootElement.GetProperty("episodes")[0]);

        Assert.AreEqual("The Long Night", values[MetadataFields.Title].Single());
        Assert.AreEqual("2016-02-23", values[MetadataFields.Aired].Single());
        Assert.AreEqual("Jo Penn", values[MetadataFields.Directors].Single());
        Assert.AreEqual("Lee Marsh", values[MetadataFields.Writers].Single());
        Assert.AreEqual("Ivy Holt|Ferry captain", values[MetadataFields.Cast].Single());
        Assert.AreEqual("tmdb:9001", values[MetadataFields.Ids].Single());
        Assert.AreEqual("https://image.tmdb.org/t/p/original/still1.jpg", values[MetadataFields.Thumb].Single());
    }

    [TestMethod]
    public void A_shows_tvdb_record_becomes_fields_in_the_chosen_language()
    {
        using var document = JsonDocument.Parse(TvTestData.TvdbShow);

        var values = TvdbSource.SeriesValues(document.RootElement.GetProperty("data"), "eng", "US");

        Assert.AreEqual("A town on the coast keeps its secrets.", values[MetadataFields.Plot].Single());
        Assert.AreEqual("Coast One HD", values[MetadataFields.Studios].Single());
        Assert.AreEqual("TV-14", values[MetadataFields.ContentRating].Single());
        CollectionAssert.AreEqual(new[] { "Ana Ruiz|Mara" }, values[MetadataFields.Cast], "Only actors, not the director.");
        CollectionAssert.AreEquivalent(new[] { "tvdb:7001", "imdb:tt7000001", "tmdb:500" }, values[MetadataFields.Ids]);
        Assert.AreEqual("https://artworks.thetvdb.com/banners/posters/7001-9.jpg", values[MetadataFields.Poster].Single(), "The best-scored poster in the language.");
        Assert.AreEqual("https://artworks.thetvdb.com/banners/fanart/7001-2.jpg", values[MetadataFields.Backdrop].Single());
    }

    [TestMethod]
    public void A_tvdb_episode_picture_path_becomes_an_address()
    {
        using var document = JsonDocument.Parse(TvTestData.TvdbEpisodes);

        var values = TvdbSource.EpisodeValues(document.RootElement.GetProperty("data").GetProperty("episodes")[0]);

        Assert.AreEqual("https://artworks.thetvdb.com/banners/episodes/8801.jpg", values[MetadataFields.Thumb].Single());
        Assert.AreEqual("tvdb:8801", values[MetadataFields.Ids].Single());
    }

    [TestMethod]
    public void An_anime_record_from_anidb_becomes_fields_without_its_link_markup()
    {
        var values = AniDbSource.SeriesValues(XDocument.Parse(TvTestData.AniDbAnime), "en");

        Assert.AreEqual("Town of Clouds", values[MetadataFields.Title].Single());
        Assert.AreEqual("雲の町", values[MetadataFields.OriginalTitle].Single());
        Assert.AreEqual("Sora moves to a town above the clouds.", values[MetadataFields.Plot].Single());
        Assert.AreEqual("2014", values[MetadataFields.Year].Single());
        Assert.AreEqual("7.9", values[MetadataFields.Rating].Single());
        Assert.AreEqual("Studio Nimbus", values[MetadataFields.Studios].Single());
        CollectionAssert.AreEqual(new[] { "Aki Mori|Sora" }, values[MetadataFields.Cast]);
        Assert.AreEqual("anidb:321", values[MetadataFields.Ids].Single());
        Assert.AreEqual("https://cdn-eu.anidb.net/images/main/12345.jpg", values[MetadataFields.Poster].Single());

        var episode = XDocument.Parse(TvTestData.AniDbAnime).Root!.Element("episodes")!.Elements("episode").First();
        var episodeValues = AniDbSource.EpisodeValues(episode, "en");

        Assert.AreEqual("Arrival", episodeValues[MetadataFields.Title].Single());
        Assert.AreEqual("8.1", episodeValues[MetadataFields.Rating].Single());
    }

    [TestMethod]
    public void Anidb_answers_are_unzipped_and_only_anime_is_sent_there()
    {
        using var zipped = new MemoryStream();

        using (var gzip = new GZipStream(zipped, CompressionMode.Compress, leaveOpen: true))
        {
            gzip.Write(Encoding.UTF8.GetBytes("<anime id=\"1\"/>"));
        }

        Assert.AreEqual("<anime id=\"1\"/>", AniDbSource.Unzipped(zipped.ToArray()));

        MetadataItem Show(string genre, string original) =>
            new()
            {
                Id = "1",
                Kind = MetadataKind.Tv,
                Name = "Kumo",
                Path = @"X:\TV\Kumo",
                Level = MetadataLevel.Series,
                Current = new() { [MetadataFields.Genres] = [genre], [MetadataFields.OriginalTitle] = [original] }
            };

        Assert.IsTrue(AniDbSource.IsAnime(Show("Anime", "Kumo")));
        Assert.IsTrue(AniDbSource.IsAnime(Show("Animation", "雲の町")));
        Assert.IsFalse(AniDbSource.IsAnime(Show("Animation", "Kumo")), "Animation that isn't Japanese isn't anime.");
        Assert.IsFalse(AniDbSource.IsAnime(Show("Drama", "雲の町")));
    }

    [TestMethod]
    public void An_episode_named_after_its_file_counts_as_having_no_title()
    {
        MetadataItem Episode(string name) =>
            new()
            {
                Id = "1",
                Kind = MetadataKind.Tv,
                Name = name,
                Path = @"X:\TV\Harbour Lights\Season 01\Harbour.Lights.S01E01.1080p.mkv",
                Level = MetadataLevel.Episode,
                Current = new() { [MetadataFields.Title] = [name] }
            };

        Assert.IsTrue(MetadataPlanner.HasPlaceholderTitle(Episode("Harbour.Lights.S01E01.1080p")));
        Assert.IsTrue(MetadataPlanner.HasPlaceholderTitle(Episode("Episode 1")));
        Assert.IsTrue(MetadataPlanner.HasPlaceholderTitle(Episode("Harbour Lights S01E01")));
        Assert.IsFalse(MetadataPlanner.HasPlaceholderTitle(Episode("The Long Night")));
    }

    [TestMethod]
    public void An_episodes_file_name_must_say_which_episode_it_is()
    {
        MetadataItem Episode(string file, int season, int episode) =>
            new() { Id = "1", Kind = MetadataKind.Tv, Name = "x", Path = $@"X:\TV\Show\{file}.mkv", Level = MetadataLevel.Episode, Season = season, Episode = episode };

        Assert.IsTrue(MetadataPlanner.FileNameHasEpisode(Episode("Harbour.Lights.S01E11.1080p", 1, 11)));
        Assert.IsTrue(MetadataPlanner.FileNameHasEpisode(Episode("Harbour Lights 1x11", 1, 11)));
        Assert.IsTrue(MetadataPlanner.FileNameHasEpisode(Episode("[Group] Kumo - 11 [1080p]", 1, 11)));
        Assert.IsTrue(MetadataPlanner.FileNameHasEpisode(Episode("Harbour Lights Episode 11", 1, 11)));
        Assert.IsFalse(MetadataPlanner.FileNameHasEpisode(Episode("[Group] Harbour Lights 1.11 - The Film", 1, 11)), "A film numbered 1.11 isn't episode 11.");
        Assert.IsFalse(MetadataPlanner.FileNameHasEpisode(Episode("Harbour.Lights.S01E12.1080p", 1, 11)));
    }

    [TestMethod]
    public void An_episode_whose_date_or_title_disagrees_with_the_source_is_doubted()
    {
        MetadataItem Episode(string title, string? aired) =>
            new()
            {
                Id = "1",
                Kind = MetadataKind.Tv,
                Name = title,
                Path = @"X:\TV\Show\Show.S02E05.mkv",
                Level = MetadataLevel.Episode,
                Season = 2,
                Episode = 5,
                Current = aired is null
                    ? new() { [MetadataFields.Title] = [title] }
                    : new() { [MetadataFields.Title] = [title], [MetadataFields.Aired] = [aired] }
            };

        var found = new MetadataFound { Source = "TMDB", Values = new() { [MetadataFields.Title] = ["Low Tide"], [MetadataFields.Aired] = ["2016-03-01"] } };

        Assert.IsNull(MetadataPlanner.EpisodeDoubt(Episode("Low Tide (Part 1)", "2016-03-02"), found));
        Assert.IsNull(MetadataPlanner.EpisodeDoubt(Episode("Something Else", "2016-03-01"), found), "Same day: just named differently.");
        Assert.IsNotNull(MetadataPlanner.EpisodeDoubt(Episode("Low Tide", "2016-04-12"), found));
        Assert.IsNotNull(MetadataPlanner.EpisodeDoubt(Episode("The Long Night", null), found));
        Assert.IsNull(MetadataPlanner.EpisodeDoubt(Episode("Show.S02E05", null), found), "A file-name title says nothing.");
    }

    [TestMethod]
    public void A_films_name_and_year_are_guessed_from_its_file_and_made_into_a_folder()
    {
        Assert.AreEqual(("Harbour Lights 1.11 - The Lantern Film", (int?)null, "The Lantern Film"), FilmInShowFolder.Guess("[Group] Harbour Lights 1.11 - The Lantern Film"));
        Assert.AreEqual(("Harbour Lights The Last Tide", (int?)2009, (string?)null), FilmInShowFolder.Guess("Harbour.Lights.The.Last.Tide.2009.1080p.BluRay.x265-GRP"));
        Assert.AreEqual(("Harbour Lights - 25'", (int?)null, (string?)null), FilmInShowFolder.Guess("[Group] Harbour Lights - 25'"));
        Assert.AreEqual("2001 Tides", FilmInShowFolder.Guess("2001 Tides").Title, "A year at the start is the title.");

        Assert.AreEqual("Harbour Lights - The Last Tide (2009)", FilmInShowFolder.FolderName("Harbour Lights: The Last Tide", 2009));
        Assert.AreEqual("What If (2001)", FilmInShowFolder.FolderName("What If?", 2001));
    }

    [TestMethod]
    public void A_film_goes_to_the_movies_library_on_its_own_drive_or_nowhere()
    {
        var profiles = new[]
        {
            new DriveProfile { Name = "Y", Enabled = true, TvLibraryPath = @"Y:\TV", MovieLibraryPath = @"Y:\Movies" },
            new DriveProfile { Name = "X", Enabled = true, TvLibraryPath = @"X:\TV", MovieLibraryPath = @"X:\Movies" }
        };

        var (target, problem) = FilmInShowFolder.Target(@"X:\TV\Harbour Lights\Specials\film.mkv", "Harbour Lights - The Last Tide (2009)", profiles);

        Assert.AreEqual(@"X:\Movies\Harbour Lights - The Last Tide (2009)\film.mkv", target);
        Assert.IsNull(problem);

        (target, problem) = FilmInShowFolder.Target(@"Z:\TV\Show\film.mkv", "Film (2009)", profiles);

        Assert.IsNull(target);
        StringAssert.Contains(problem, "no Movies library on Z:");
    }

    [TestMethod]
    public void A_second_matcher_decides_when_the_first_found_nothing()
    {
        var item = new MetadataItem { Id = "1", Kind = MetadataKind.Tv, Name = "Harbour Lights", Path = @"X:\TV\Harbour Lights", Level = MetadataLevel.Series };

        var review =
            MetadataPlanner.Plan(
                item,
                new MetadataKindRules(),
                MetadataFields.Series,
                ["TVDB", "TMDB"],
                [
                    new MetadataFound { Source = "TVDB", Match = MetadataMatch.None },
                    new MetadataFound { Source = "TMDB", Match = MetadataMatch.Unsure, FoundAs = "Harbour Lights (2016)", Values = new() { [MetadataFields.Plot] = ["A town."] } }
                ]);

        Assert.AreEqual("TMDB", review.MatchSource);
        Assert.AreEqual(MetadataMatch.Unsure, review.Match);
        Assert.AreEqual("A town.", review.Changes.Single(change => change.Field == MetadataFields.Plot).New.Single());
    }

    [TestMethod]
    public void A_network_is_added_to_the_studios_never_replacing_them()
    {
        MetadataReview Plan(params string[] now) =>
            MetadataPlanner.Plan(
                new MetadataItem
                {
                    Id = "1", Kind = MetadataKind.Tv, Name = "Harbour Lights", Path = @"X:\TV\Harbour Lights", Level = MetadataLevel.Series,
                    Current = new() { [MetadataFields.Studios] = [..now] }
                },
                new MetadataKindRules { Overwrite = true },
                MetadataFields.Series,
                ["TVDB"],
                [new MetadataFound { Source = "TVDB", Match = MetadataMatch.Exact, Values = new() { [MetadataFields.Studios] = ["Harbour TV"] } }]);

        // Already there, among production companies: nothing to change.
        Assert.IsFalse(Plan("Harbour TV", "Tide Productions", "Lighthouse Studios").Changes.Any(change => change.Field == MetadataFields.Studios));

        // Missing: added, and the companies stay.
        var change = Plan("Tide Productions").Changes.Single(change => change.Field == MetadataFields.Studios);
        CollectionAssert.AreEqual(new[] { "Tide Productions", "Harbour TV" }, change.New.ToArray());
    }
}

[TestClass]
public class TvNfoWriterTests : TempFolderTest
{
    [TestMethod]
    public void A_new_episode_nfo_says_which_episode_it_is_and_marks_the_tvdb_id()
    {
        var episode = new MetadataItem { Id = "1", Kind = MetadataKind.Tv, Name = "x", Path = @"X:\a.mkv", Level = MetadataLevel.Episode, Season = 1, Episode = 3 };

        var text =
            TvNfoWriter.WriteEpisode(
                null,
                [
                    new MetadataChange(MetadataFields.Title, [], ["The Long Night"], "TVDB"),
                    new MetadataChange(MetadataFields.Aired, [], ["2016-02-23"], "TVDB"),
                    new MetadataChange(MetadataFields.Ids, [], ["tvdb:8801", "tmdb:9001"], "TVDB")
                ],
                episode);

        var root = XDocument.Parse(text).Root!;

        Assert.AreEqual("episodedetails", root.Name.LocalName);
        Assert.AreEqual("1", root.Element("season")!.Value);
        Assert.AreEqual("3", root.Element("episode")!.Value);
        Assert.AreEqual("2016-02-23", root.Element("aired")!.Value);
        Assert.AreEqual("true", root.Elements("uniqueid").Single(id => (string?)id.Attribute("type") == "tvdb").Attribute("default")!.Value);
    }

    [TestMethod]
    public void A_release_note_with_the_episodes_name_and_a_foreign_tvshow_nfo_are_left_alone()
    {
        var video = Path.Combine(Folder, "Harbour.Lights.S01E01.mkv");
        File.WriteAllText(video, "x");
        File.WriteAllText(Path.Combine(Folder, "Harbour.Lights.S01E01.nfo"), "Release notes, not XML");
        File.WriteAllText(Path.Combine(Folder, "tvshow.nfo"), "<movie><title>Wrong</title></movie>");

        Assert.IsNull(TvNfoWriter.EpisodeNfoPath(video, out var episodeProblem));
        Assert.IsNotNull(episodeProblem);
        Assert.IsNull(TvNfoWriter.SeriesNfoPath(Folder, out var seriesProblem));
        Assert.IsNotNull(seriesProblem);

        File.WriteAllText(Path.Combine(Folder, "tvshow.nfo"), "<tvshow><title>Harbour Lights</title><premiered>2016-02-23</premiered></tvshow>");

        var path = TvNfoWriter.SeriesNfoPath(Folder, out _)!;
        var written = TvNfoWriter.WriteSeries(File.ReadAllText(path), [new MetadataChange(MetadataFields.Plot, [], ["A town."], "TMDB")]);

        Assert.AreEqual("2016-02-23", XDocument.Parse(written).Root!.Element("premiered")!.Value, "What it had stays.");
    }

    [TestMethod]
    public void An_episode_is_read_from_jellyfin_with_its_show_and_numbers()
    {
        using var document = JsonDocument.Parse("""
            {
              "Id": "e1", "Type": "Episode", "Name": "Episode 1", "Path": "X:\\TV\\a.mkv",
              "SeriesId": "s1", "SeriesName": "Harbour Lights", "ParentIndexNumber": 1, "IndexNumber": 2,
              "PremiereDate": "2016-03-01T00:00:00.0000000Z", "ImageTags": { "Primary": "abc" }
            }
            """);

        var item = JellyfinMetadataMap.FromJellyfin(document.RootElement, MetadataKind.Tv);

        Assert.AreEqual(MetadataLevel.Episode, item.Level);
        Assert.AreEqual("s1", item.SeriesId);
        Assert.AreEqual("S01E02", item.EpisodeCode);
        Assert.AreEqual("2016-03-01", item.Get(MetadataFields.Aired).Single());
        Assert.AreEqual(JellyfinMetadataMap.Has, item.Get(MetadataFields.Thumb).Single(), "An episode's picture is a still, not a poster.");
        Assert.IsEmpty(item.Get(MetadataFields.Poster));

        var updated = JsonNode.Parse(JellyfinMetadataMap.Apply("{}", [new MetadataChange(MetadataFields.Aired, [], ["2016-03-08"], "TVDB")]))!;

        StringAssert.StartsWith(updated["PremiereDate"]!.GetValue<string>(), "2016-03-08");
        Assert.AreEqual(2016, updated["ProductionYear"]!.GetValue<int>());
    }
}

[TestClass]
public class MetadataFixerTvTests : TempFolderTest
{
    private FakeMetadataWeb _web = default!;
    private JellyfinSettings _settings = default!;
    private MetadataFixerService _fixer = default!;
    private string _show = string.Empty;
    private string _episode = string.Empty;

    [TestInitialize]
    public void Build()
    {
        _web = new FakeMetadataWeb();
        _settings = new JellyfinSettings();
        _settings.Settings.TmdbApiKey = "0123456789abcdef0123456789abcdef";

        var http = new HttpClient(_web);
        var tmdb = new TmdbClient(http);

        _fixer =
            new MetadataFixerService(
                new JellyfinClient(http, _settings),
                _settings,
                new HistoryService(_settings),
                http,
                [new TvdbSource(http), new TmdbTvSource(tmdb), new FanartTvSource(http)],
                Path.Combine(Folder, "data"));

        _show = Path.Combine(Folder, "Harbour Lights (2016)");
        Directory.CreateDirectory(Path.Combine(_show, "Season 01"));
        _episode = Path.Combine(_show, "Season 01", "Harbour.Lights.S01E01.1080p.mkv");
        File.WriteAllText(_episode, "episode");

        _web.Items["s1"] = new JsonObject
        {
            ["Id"] = "s1",
            ["Type"] = "Series",
            ["Name"] = "Harbour Lights",
            ["ProductionYear"] = 2016,
            ["Path"] = _show,
            ["Genres"] = new JsonArray("Drama"),
            ["ProviderIds"] = new JsonObject(),
            ["People"] = new JsonArray()
        };

        _web.Items["e1"] = new JsonObject
        {
            ["Id"] = "e1",
            ["Type"] = "Episode",
            ["Name"] = "Harbour.Lights.S01E01.1080p",
            ["Path"] = _episode,
            ["SeriesId"] = "s1",
            ["SeriesName"] = "Harbour Lights",
            ["ParentIndexNumber"] = 1,
            ["IndexNumber"] = 1,
            ["ProviderIds"] = new JsonObject(),
            ["People"] = new JsonArray(),
            ["Keep"] = "this"
        };

        _web.Tmdb["search/tv?query=Harbour%20Lights&include_adult=false&language=en-US&first_air_date_year=2016"] =
            """{"results":[{"id":500,"name":"Harbour Lights","original_name":"Harbour Lights","first_air_date":"2016-02-23"}]}""";
        _web.Tmdb["tv/500?append_to_response=credits,content_ratings,external_ids&language=en-US"] = TvTestData.TmdbShow;
        _web.Tmdb["tv/500/season/1?language=en-US"] = TvTestData.TmdbSeason1;
    }

    [TestMethod]
    public async Task A_show_and_its_episode_are_found_and_applied_into_tvshow_nfo_the_episode_nfo_and_jellyfin()
    {
        await _fixer.ScanAsync(MetadataKind.Tv);

        var state = _fixer.State(MetadataKind.Tv);
        Assert.IsNull(state.Error, state.Error);

        var show = state.Reviews.Single(review => review.Item.Level == MetadataLevel.Series);
        var episode = state.Reviews.Single(review => review.Item.Level == MetadataLevel.Episode);

        Assert.AreEqual(MetadataMatch.Exact, show.Match);
        Assert.AreEqual("TMDB", show.MatchSource, "Without a TVDB key, TMDB finds it.");
        Assert.AreEqual(MetadataMatch.Exact, episode.Match);
        Assert.AreEqual("The Long Night", episode.Changes.Single(change => change.Field == MetadataFields.Title).New.Single(), "A file-name title counts as none.");
        Assert.IsTrue(episode.Changes.Any(change => change.Field == MetadataFields.Thumb));

        var result =
            await _fixer.ApplyAsync(
                MetadataKind.Tv,
                [
                    new MetadataApply(show, [MetadataFields.Plot, MetadataFields.Poster, MetadataFields.Ids]),
                    new MetadataApply(episode, [MetadataFields.Title, MetadataFields.Aired, MetadataFields.Thumb])
                ]);

        Assert.AreEqual(2, result.Fixed, string.Join(" ", result.Problems));

        var tvshow = XDocument.Load(Path.Combine(_show, "tvshow.nfo")).Root!;
        Assert.AreEqual("tvshow", tvshow.Name.LocalName);
        Assert.AreEqual("A coastguard town keeps its secrets.", tvshow.Element("plot")!.Value);
        Assert.IsTrue(File.Exists(Path.Combine(_show, "poster.jpg")));
        Assert.AreEqual("7001", _web.Items["s1"]["ProviderIds"]!["Tvdb"]!.GetValue<string>());

        var episodeNfo = XDocument.Load(Path.ChangeExtension(_episode, ".nfo")).Root!;
        Assert.AreEqual("episodedetails", episodeNfo.Name.LocalName);
        Assert.AreEqual("The Long Night", episodeNfo.Element("title")!.Value);
        Assert.AreEqual("1", episodeNfo.Element("episode")!.Value);
        Assert.IsTrue(File.Exists(Path.Combine(_show, "Season 01", "Harbour.Lights.S01E01.1080p-thumb.jpg")));
        Assert.AreEqual(1, _web.Pictures["e1/Primary"]);
        Assert.AreEqual("The Long Night", _web.Items["e1"]["Name"]!.GetValue<string>());
        StringAssert.StartsWith(_web.Items["e1"]["PremiereDate"]!.GetValue<string>(), "2016-02-23");
        Assert.AreEqual("this", _web.Items["e1"]["Keep"]!.GetValue<string>());

        var undo = _fixer.Undos(MetadataKind.Tv).First(entry => entry.ItemId == "e1");
        StringAssert.Contains(undo.Name, "S01E01");

        var (done, message) = await _fixer.UndoAsync(undo.Id);

        Assert.IsTrue(done, message);
        Assert.IsFalse(File.Exists(Path.ChangeExtension(_episode, ".nfo")));
        Assert.IsFalse(File.Exists(Path.Combine(_show, "Season 01", "Harbour.Lights.S01E01.1080p-thumb.jpg")));
        Assert.AreEqual(0, _web.Pictures["e1/Primary"]);
        Assert.AreEqual("Harbour.Lights.S01E01.1080p", _web.Items["e1"]["Name"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task With_a_tvdb_key_tvdb_is_asked_first_and_episodes_come_from_its_list()
    {
        _settings.Settings.TvdbApiKey = "tvdb-key";
        _web.Items["s1"]["ProviderIds"] = new JsonObject { ["Tvdb"] = "7001" };
        _web.Tvdb["/series/7001/extended?meta=translations"] = TvTestData.TvdbShow;
        _web.Tvdb["/series/7001/episodes/default/eng?page=0"] = TvTestData.TvdbEpisodes;

        await _fixer.ScanAsync(MetadataKind.Tv);

        var state = _fixer.State(MetadataKind.Tv);
        Assert.IsNull(state.Error, state.Error);

        var show = state.Reviews.Single(review => review.Item.Level == MetadataLevel.Series);
        var episode = state.Reviews.Single(review => review.Item.Level == MetadataLevel.Episode);

        Assert.AreEqual("TVDB", show.MatchSource);
        Assert.AreEqual("TVDB", show.Changes.Single(change => change.Field == MetadataFields.Plot).Source);
        Assert.AreEqual("TMDB", show.Changes.Single(change => change.Field == MetadataFields.Rating).Source, "TVDB has no rating; TMDB fills it.");
        Assert.AreEqual("TVDB", episode.Changes.Single(change => change.Field == MetadataFields.Title).Source);
        Assert.AreEqual("TMDB", episode.Changes.Single(change => change.Field == MetadataFields.Directors).Source);
        Assert.AreEqual(1, _web.TvdbLogins, "One login for the whole check.");
    }

    [TestMethod]
    public async Task When_the_nfo_name_is_taken_by_release_notes_nothing_at_all_is_changed()
    {
        File.WriteAllText(Path.ChangeExtension(_episode, ".nfo"), "Release notes, not XML");

        await _fixer.ScanAsync(MetadataKind.Tv);

        var episode = _fixer.State(MetadataKind.Tv).Reviews.Single(review => review.Item.Level == MetadataLevel.Episode);

        var result = await _fixer.ApplyAsync(MetadataKind.Tv, [new MetadataApply(episode, [MetadataFields.Title, MetadataFields.Thumb])]);

        Assert.AreEqual(0, result.Fixed);
        StringAssert.Contains(result.Problems.Single(), "Nothing was changed");
        Assert.AreEqual("Harbour.Lights.S01E01.1080p", _web.Items["e1"]["Name"]!.GetValue<string>(), "Jellyfin isn't changed either.");
        Assert.IsFalse(_web.Pictures.ContainsKey("e1/Primary"));
        Assert.IsEmpty(_fixer.Undos(MetadataKind.Tv));
    }

    [TestMethod]
    public async Task A_file_with_two_episodes_is_left_out_and_a_film_numbered_as_an_episode_needs_checking()
    {
        _web.Items["e1"]["IndexNumberEnd"] = 2;

        var film = Path.Combine(_show, "[Group] Harbour Lights 1.11 - The Film.mkv");
        File.WriteAllText(film, "film");

        _web.Items["e2"] = new JsonObject
        {
            ["Id"] = "e2",
            ["Type"] = "Episode",
            ["Name"] = "Low Tide",
            ["Path"] = film.Replace("1.11", "1.02"),
            ["SeriesId"] = "s1",
            ["SeriesName"] = "Harbour Lights",
            ["ParentIndexNumber"] = 1,
            ["IndexNumber"] = 2,
            ["ProviderIds"] = new JsonObject(),
            ["People"] = new JsonArray()
        };

        File.WriteAllText(film.Replace("1.11", "1.02"), "film");

        await _fixer.ScanAsync(MetadataKind.Tv);

        var episodes = _fixer.State(MetadataKind.Tv).Reviews.Where(review => review.Item.Level == MetadataLevel.Episode).ToList();

        Assert.IsFalse(episodes.Any(review => review.Item.Id == "e1"), "S01E01E02 holds two episodes.");

        var numbered = episodes.Single(review => review.Item.Id == "e2");

        Assert.AreEqual(MetadataMatch.Unsure, numbered.Match);
        StringAssert.Contains(numbered.Problem, "file name doesn't say");
    }

    [TestMethod]
    public async Task Tmdb_finds_an_episode_by_its_tvdb_id_when_its_numbering_differs()
    {
        // TMDB keeps this episode as season 1 episode 2; TVDB (and Sonarr) as S01E01.
        _web.Items["e1"]["ProviderIds"] = new JsonObject { ["Tvdb"] = "8801" };
        _web.Tmdb["find/8801?external_source=tvdb_id"] = """{"tv_episode_results":[{"id":9002,"show_id":500,"season_number":1,"episode_number":2}]}""";

        await _fixer.ScanAsync(MetadataKind.Tv);

        var episode = _fixer.State(MetadataKind.Tv).Reviews.Single(review => review.Item.Level == MetadataLevel.Episode);

        Assert.AreEqual("Low Tide", episode.Changes.Single(change => change.Field == MetadataFields.Title).New.Single());
        StringAssert.Contains(episode.Link, "/season/1/episode/2");
    }

    [TestMethod]
    public async Task An_episode_the_source_lacks_says_so_and_suggests_tvdb()
    {
        _web.Items["e1"]["IndexNumber"] = 9;
        _web.Items["e1"]["Path"] = _episode.Replace("S01E01", "S01E09");
        File.WriteAllText(_episode.Replace("S01E01", "S01E09"), "episode");

        await _fixer.ScanAsync(MetadataKind.Tv);

        var episode = _fixer.State(MetadataKind.Tv).Reviews.Single(review => review.Item.Level == MetadataLevel.Episode);

        Assert.AreEqual(MetadataMatch.None, episode.Match);
        StringAssert.Contains(episode.Problem, "no S01E09");
        StringAssert.Contains(episode.Problem, "TVDB key");
    }

    private (MetadataFixerService Fixer, FakeTorrentClient Torrents, string Film) FilmSetup()
    {
        var http = new HttpClient(_web);
        var torrents = new FakeTorrentClient();

        _settings.Settings.DriveProfiles =
        [
            new DriveProfile { Name = "X", Enabled = true, TvLibraryPath = Folder, MovieLibraryPath = Path.Combine(Folder, "Movies") }
        ];

        var fixer =
            new MetadataFixerService(
                new JellyfinClient(http, _settings),
                _settings,
                new HistoryService(_settings),
                http,
                [new TmdbMovieSource(http), new TmdbTvSource(new TmdbClient(http))],
                Path.Combine(Folder, "data"),
                torrents);

        var film = Path.Combine(_show, "[Group] Harbour Lights 1.11 - The Lantern Film.mkv");
        File.WriteAllText(film, "film");
        File.WriteAllText(Path.ChangeExtension(film, ".en.srt"), "subtitles");

        _web.Items["f1"] = new JsonObject
        {
            ["Id"] = "f1",
            ["Type"] = "Episode",
            ["Name"] = "The Long Night",
            ["Path"] = film,
            ["SeriesId"] = "s1",
            ["SeriesName"] = "Harbour Lights",
            ["ParentIndexNumber"] = 1,
            ["IndexNumber"] = 11,
            ["ProviderIds"] = new JsonObject(),
            ["People"] = new JsonArray()
        };

        _web.Tmdb["search/movie?query=Harbour%20Lights%201.11%20-%20The%20Lantern%20Film&include_adult=false&language=en-US"] = """{"results":[]}""";
        _web.Tmdb["search/movie?query=The%20Lantern%20Film&include_adult=false&language=en-US"] =
            """{"results":[{"id":77,"title":"Harbour Lights: The Lantern Film","original_title":"Harbour Lights: The Lantern Film","release_date":"2018-06-01"}]}""";
        _web.Tmdb["movie/77?append_to_response=credits,release_dates,external_ids&language=en-US"] =
            """{"id":77,"title":"Harbour Lights: The Lantern Film","release_date":"2018-06-01"}""";

        return (fixer, torrents, film);
    }

    [TestMethod]
    public async Task A_film_among_the_episodes_is_offered_a_move_to_movies_which_can_be_undone()
    {
        var (fixer, _, film) = FilmSetup();

        await fixer.ScanAsync(MetadataKind.Tv);

        var review = fixer.State(MetadataKind.Tv).Reviews.Single(entry => entry.Film is not null);

        Assert.AreEqual("f1", review.Item.Id);
        Assert.IsEmpty(review.Changes, "A film isn't given an episode's details.");
        Assert.AreEqual("Harbour Lights - The Lantern Film (2018)", review.Film!.FolderName);

        var target = Path.Combine(Folder, "Movies", "Harbour Lights - The Lantern Film (2018)", Path.GetFileName(film));
        Assert.AreEqual(target, review.Film.Target);

        var (done, message) = await fixer.MoveToMoviesAsync(review);

        Assert.IsTrue(done, message);
        Assert.IsTrue(File.Exists(target));
        Assert.IsTrue(File.Exists(Path.ChangeExtension(target, ".en.srt")), "Its subtitles go with it.");
        Assert.IsFalse(File.Exists(film));
        Assert.IsTrue(_web.Requests.Any(request => request.Contains("/Library/Media/Updated")), "Jellyfin is told.");
        Assert.IsFalse(fixer.State(MetadataKind.Tv).Reviews.Any(entry => entry.Item.Id == "f1"));

        var undo = fixer.Undos(MetadataKind.Tv).Single();
        Assert.AreEqual("Moved to Movies", MetadataFixerService.Label(MetadataKind.Tv, undo.Fields.Single()));

        (done, message) = await fixer.UndoAsync(undo.Id);

        Assert.IsTrue(done, message);
        Assert.IsTrue(File.Exists(film));
        Assert.IsTrue(File.Exists(Path.ChangeExtension(film, ".en.srt")));
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(target)), "The empty film folder goes too.");
    }

    [TestMethod]
    public async Task A_film_a_torrent_seeds_from_where_it_is_is_not_moved()
    {
        var (fixer, torrents, film) = FilmSetup();

        torrents.Torrents.Add(new TorrentRecord { Name = "Lantern Film", ContentPath = film, Progress = 1, Status = TorrentStatus.Seeding });

        await fixer.ScanAsync(MetadataKind.Tv);

        var (done, message) = await fixer.MoveToMoviesAsync(fixer.State(MetadataKind.Tv).Reviews.Single(entry => entry.Film is not null));

        Assert.IsFalse(done);
        StringAssert.Contains(message, "seeds from this very file");
        Assert.IsTrue(File.Exists(film));
    }

    [TestMethod]
    public async Task A_locked_show_keeps_its_episodes_out_too()
    {
        _fixer.Lock(MetadataKind.Tv, _show);

        await _fixer.ScanAsync(MetadataKind.Tv);

        Assert.AreEqual(0, _fixer.State(MetadataKind.Tv).Total);
        Assert.IsFalse(_web.Requests.Any(request => request.Contains("themoviedb")));
    }

    [TestMethod]
    public async Task Pointing_a_show_at_another_match_looks_its_episodes_up_again()
    {
        _web.Tmdb["tv/600?append_to_response=credits,content_ratings,external_ids&language=en-US"] =
            TvTestData.TmdbShow.Replace("\"id\": 500", "\"id\": 600").Replace("\"tvdb_id\": 7001", "\"tvdb_id\": 7002");
        _web.Tmdb["tv/600/season/1?language=en-US"] = TvTestData.TmdbSeason1.Replace("The Long Night", "The Other Night");

        await _fixer.ScanAsync(MetadataKind.Tv);
        await _fixer.RecheckAsync(MetadataKind.Tv, "s1", "600");

        var episode = _fixer.State(MetadataKind.Tv).Reviews.Single(review => review.Item.Level == MetadataLevel.Episode);

        Assert.AreEqual("The Other Night", episode.Changes.Single(change => change.Field == MetadataFields.Title).New.Single());
    }

    [TestMethod]
    public async Task Checking_a_show_again_asks_the_site_afresh_where_an_ordinary_look_up_does_not()
    {
        await _fixer.ScanAsync(MetadataKind.Tv);

        _web.Tmdb["tv/500/season/1?language=en-US"] = TvTestData.TmdbSeason1.Replace("The Long Night", "The Other Night");

        string Title() =>
            _fixer.State(MetadataKind.Tv).Reviews.Single(review => review.Item.Level == MetadataLevel.Episode)
                .Changes.Single(change => change.Field == MetadataFields.Title).New.Single();

        await _fixer.RecheckAsync(MetadataKind.Tv, "s1", null);
        Assert.AreEqual("The Long Night", Title(), "What TMDB said minutes ago is used.");

        await _fixer.CheckAgainAsync(MetadataKind.Tv, "s1");
        Assert.AreEqual("The Other Night", Title());
    }

    [TestMethod]
    public void A_typed_id_or_page_address_says_which_site_it_is_from()
    {
        Assert.AreEqual("tvdb:81189", MetadataIds.Parse("81189", "tvdb"));
        Assert.AreEqual("tmdb:1396", MetadataIds.Parse(" 1396 ", "tmdb"));
        Assert.AreEqual("imdb:tt0417299", MetadataIds.Parse("https://www.imdb.com/title/tt0417299/?ref_=fn", "tvdb"));
        Assert.AreEqual("imdb:tt0417299", MetadataIds.Parse("TT0417299", "tvdb"));
        Assert.AreEqual("tmdb:1396", MetadataIds.Parse("https://www.themoviedb.org/tv/1396-breaking-bad", "tvdb"));
        Assert.AreEqual("tmdb:603", MetadataIds.Parse("https://www.themoviedb.org/movie/603-the-matrix", "tmdb"));
        Assert.AreEqual("tvdbslug:harbour-lights-2024", MetadataIds.Parse("https://thetvdb.com/series/Harbour-Lights-2024#seasons", "tvdb"));
        Assert.AreEqual("tvdb:81189", MetadataIds.Parse("https://thetvdb.com/dereferrer/series/81189", "tmdb"));
        Assert.AreEqual("tmdb:1396", MetadataIds.Parse("tmdb 1396", "tvdb"));
        Assert.IsNull(MetadataIds.Parse("Harbour Lights", "tvdb"));
        Assert.IsNull(MetadataIds.Parse("", "tvdb"));
    }

    [TestMethod]
    public void A_show_picked_by_hand_replaces_its_ids_and_offers_every_field()
    {
        var show = new MetadataItem
        {
            Id = "1", Kind = MetadataKind.Tv, Name = "Harbour Lights", Path = @"X:\TV\Harbour Lights", Level = MetadataLevel.Series,
            Current = new()
            {
                [MetadataFields.Year] = ["2005"],
                [MetadataFields.Studios] = ["Old Network"],
                [MetadataFields.Ids] = ["tvdb:100", "tmdb:200", "imdb:tt0000100", "sonarr:7"]
            }
        };

        var review =
            MetadataPlanner.Plan(
                show,
                new MetadataKindRules(),
                MetadataFields.Series,
                ["TVDB", "TMDB"],
                [
                    new MetadataFound { Source = "TVDB", Chosen = true, Values = new() { [MetadataFields.Year] = ["2024"], [MetadataFields.Studios] = ["New Network"], [MetadataFields.Ids] = ["tvdb:900", "imdb:tt0000900"] } },
                    new MetadataFound { Source = "TMDB", Chosen = true, Values = new() { [MetadataFields.Ids] = ["tmdb:800", "tvdb:900"] } }
                ]);

        // Not blank, but replaced all the same: it was another show's.
        Assert.AreEqual("2024", review.Changes.Single(change => change.Field == MetadataFields.Year).New.Single());
        CollectionAssert.AreEqual(new[] { "New Network" }, review.Changes.Single(change => change.Field == MetadataFields.Studios).New.ToArray());
        CollectionAssert.AreEquivalent(
            new[] { "tvdb:900", "imdb:tt0000900", "tmdb:800", "sonarr:7" },
            review.Changes.Single(change => change.Field == MetadataFields.Ids).New.ToArray());
    }
}

[TestClass]
public class MetadataEditTests
{
    private static MetadataItem Show() =>
        new()
        {
            Id = "1",
            Kind = MetadataKind.Tv,
            Name = "Harbour Lights",
            Path = "/shows/Harbour Lights",
            Level = MetadataLevel.Series,
            Current = new()
            {
                [MetadataFields.Title] = ["Harbour Lights"],
                [MetadataFields.Genres] = ["Drama", "Mystery"],
                [MetadataFields.Ids] = ["tvdb:111", "imdb:tt0000111"],
                [MetadataFields.Poster] = ["has"]
            }
        };

    private static Dictionary<string, string> Typed(MetadataItem item) =>
        MetadataFields.Series.ToDictionary(field => field.Key, field => MetadataEdit.Text(field, item.Get(field.Key)));

    [TestMethod]
    public void Untouched_boxes_change_nothing()
    {
        var item = Show();

        Assert.IsEmpty(MetadataEdit.Changes(item, MetadataFields.Series, Typed(item), "tvdb"));
    }

    [TestMethod]
    public void Typed_details_become_changes_and_ids_replace_only_their_own_site()
    {
        var item = Show();
        var typed = Typed(item);

        typed[MetadataFields.Year] = "2024";
        typed[MetadataFields.Genres] = "Drama\r\n\r\n Fantasy ";
        typed[MetadataFields.Ids] = "https://thetvdb.com/series/222\ntt0000111";
        typed[MetadataFields.Poster] = "https://example.org/poster.jpg";

        var changes = MetadataEdit.Changes(item, MetadataFields.Series, typed, "tvdb").ToDictionary(change => change.Field);

        CollectionAssert.AreEqual(new[] { "2024" }, changes[MetadataFields.Year].New.ToArray());
        CollectionAssert.AreEqual(new[] { "Drama", "Fantasy" }, changes[MetadataFields.Genres].New.ToArray());
        CollectionAssert.AreEqual(new[] { "imdb:tt0000111", "tvdb:222" }, changes[MetadataFields.Ids].New.ToArray());
        CollectionAssert.AreEqual(new[] { "https://example.org/poster.jpg" }, changes[MetadataFields.Poster].New.ToArray());
        Assert.IsTrue(changes.Values.All(change => change.Source == MetadataEdit.ByHand));
        Assert.IsFalse(changes.ContainsKey(MetadataFields.Title));
    }

    [TestMethod]
    public void Ids_it_cant_read_are_named_and_a_bare_number_is_the_tabs_site()
    {
        CollectionAssert.AreEqual(new[] { "the remake" }, MetadataEdit.UnreadIds("isbn:9780306406157\n81189\nthe remake", "tvdb"));
        CollectionAssert.AreEqual(
            new[] { "isbn:9780306406157", "tvdb:81189" },
            MetadataEdit.Values(MetadataFields.Series.First(field => field.Key == MetadataFields.Ids), "ISBN:9780306406157\n81189", "tvdb"));
    }
}

[TestClass]
public class OmdbTests
{
    [TestMethod]
    public void An_episodes_answer_becomes_its_details_without_the_shows_actors()
    {
        using var answer = JsonDocument.Parse("""
            {"Title":"Last Light: Part 2","Year":"2009","Rated":"TV-14","Released":"06 May 2009","Season":"8","Episode":"19","Genre":"Comedy, Drama",
             "Director":"Pat Harbour","Writer":"Low Tide (created by), Sam Pier","Actors":"Lead One, Lead Two","Plot":"The last day.",
             "Poster":"N/A","imdbRating":"9.4","imdbID":"tt0000123","seriesID":"tt0000100","Type":"episode","Response":"True"}
            """);

        var found = new OmdbSource(new HttpClient(), MetadataKind.Tv).Found(answer.RootElement, MetadataMatch.Exact);

        CollectionAssert.AreEqual(new[] { "Last Light: Part 2" }, found.Values[MetadataFields.Title]);
        CollectionAssert.AreEqual(new[] { "2009-05-06" }, found.Values[MetadataFields.Aired]);
        CollectionAssert.AreEqual(new[] { "Low Tide", "Sam Pier" }, found.Values[MetadataFields.Writers]);
        CollectionAssert.AreEqual(new[] { "imdb:tt0000123" }, found.Values[MetadataFields.Ids]);
        Assert.IsFalse(found.Values.ContainsKey(MetadataFields.Cast), "An episode's actors are the show's, not its guests.");
        Assert.IsFalse(found.Values.ContainsKey(MetadataFields.Poster), "N/A is nothing.");
        Assert.AreEqual("https://www.imdb.com/title/tt0000123/", found.Link);
    }

    [TestMethod]
    public void A_films_poster_is_the_full_size_one()
    {
        Assert.AreEqual("https://m.media-amazon.com/images/M/MV5Babc._V1_.jpg", OmdbSource.FullSize("https://m.media-amazon.com/images/M/MV5Babc._V1_SX300.jpg"));
        Assert.IsNull(OmdbSource.FullSize("N/A"));
        Assert.AreEqual("tt0903747", OmdbSource.Imdb("https://www.imdb.com/title/tt0903747/?ref_=nv"));
    }

    [TestMethod]
    public void The_poster_apis_picture_is_the_fallback_and_its_key_is_added_only_to_fetch()
    {
        using var answer = JsonDocument.Parse("""
            {"Title":"Harbour Lights","Year":"2019","Poster":"https://m.media-amazon.com/images/M/MV5Babc._V1_SX300.jpg","imdbID":"tt0000456","Type":"movie","Response":"True"}
            """);

        var source = new OmdbSource(new HttpClient(), MetadataKind.Movies);

        CollectionAssert.AreEqual(new[] { "https://m.media-amazon.com/images/M/MV5Babc._V1_.jpg" }, source.Found(answer.RootElement, MetadataMatch.Exact).Values[MetadataFields.Poster]);

        var posters = source.Found(answer.RootElement, MetadataMatch.Exact, posterApi: true).Values[MetadataFields.Poster];
        var saved = posters[1];

        Assert.AreEqual("https://m.media-amazon.com/images/M/MV5Babc._V1_.jpg", posters[0], "IMDb's own full-size copy first.");
        Assert.AreEqual("https://img.omdbapi.com/?i=tt0000456&h=2000", saved);
        Assert.DoesNotContain("apikey", saved, "It's saved and shown without the key.");
        Assert.AreEqual("omdb-poster/tt0000456?h=600", OmdbSource.ForBrowser(saved));
        Assert.AreEqual($"{saved}&apikey=abc", OmdbSource.WithKey(saved, " abc "));
        Assert.AreEqual("https://example.com/a.jpg", OmdbSource.WithKey("https://example.com/a.jpg", "abc"), "Only OMDb gets the key.");
        Assert.AreEqual("https://example.com/a.jpg", OmdbSource.ForBrowser("https://example.com/a.jpg"));
    }
}

[TestClass]
public class MetadataCastTests
{
    private static readonly MetadataField Cast = new(MetadataFields.Cast, "Cast", IsList: true);

    [TestMethod]
    public void Cast_already_saved_isnt_offered_again()
    {
        Assert.IsTrue(MetadataPlanner.Same(Cast, ["Peggy Blow|Nanny", "Lead One|Lead"], ["Lead One|Lead", "Peggy Blow |Nanny"]), "Spaces around the | don't count.");
        Assert.IsTrue(MetadataPlanner.Same(Cast, ["Low Tide|Low", "Sam Pier|Sam / Others (voice)"], ["Low Tide", "Sam Pier"]), "Found without parts, Jellyfin keeps the ones it has.");
        Assert.IsFalse(MetadataPlanner.Same(Cast, ["Low Tide|Low"], ["Low Tide|High"]));
        Assert.IsFalse(MetadataPlanner.Same(Cast, ["Low Tide"], ["Low Tide|High"]), "A part it didn't have is new.");
        Assert.IsFalse(MetadataPlanner.Same(Cast, ["Low Tide|Low"], ["Low Tide", "Sam Pier"]));
    }
}

[TestClass]
public class TmdbYearSeasonTests : TempFolderTest
{
    [TestMethod]
    public async Task A_season_named_by_its_year_is_found_by_the_day_it_aired()
    {
        var web = new FakeMetadataWeb();
        web.Tmdb["tv/77?language=en-US"] = """{"seasons":[{"season_number":1,"air_date":"1979-09-10"},{"season_number":2,"air_date":"1980-09-08"}]}""";
        web.Tmdb["tv/77/season/1?language=en-US"] = """{"episodes":[{"episode_number":21,"air_date":"1980-03-04","name":"Harbour Lights"}]}""";

        var item = new MetadataItem
        {
            Id = "e",
            Kind = MetadataKind.Tv,
            Name = "Harbour Lights",
            Path = Path.Combine(Folder, "Season 1980", "Gulls - 1980-03-04.mkv"),
            Level = MetadataLevel.Episode,
            Season = 1980,
            Episode = 5,
            SeriesIds = ["tmdb:77"],
            Current = new() { [MetadataFields.Aired] = ["1980-03-04"] }
        };

        var settings = new SimplifiarrSettings { TmdbApiKey = "0123456789abcdef0123456789abcdef" };
        var found = await new TmdbTvSource(new TmdbClient(new HttpClient(web))).LookupAsync(item, [], settings, null, CancellationToken.None);

        Assert.IsNotNull(found, string.Join(" | ", web.Requests));
        Assert.AreEqual(MetadataMatch.Exact, found.Match);
        StringAssert.EndsWith(found.Link, "/season/1/episode/21");
        Assert.IsFalse(web.Requests.Any(request => request.Contains("/season/1980")), "TMDB is never asked for a season it can't have.");
    }
}
