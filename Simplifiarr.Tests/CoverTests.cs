using System.Net;
using System.Text;
using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;

namespace Simplifiarr.Tests;

/// <summary>
/// Stands in for Jellyfin and the cover sites. Jellyfin "picks up" a cover
/// saved in a title's folder when asked to refresh it, if told it can.
/// </summary>
internal sealed class FakeCoverWeb : HttpMessageHandler
{
    /// <summary>Web address -> (body, content type), for the cover sites.</summary>
    public Dictionary<string, (byte[] Body, string Type)> Pages { get; } = new(StringComparer.Ordinal);

    /// <summary>What GetCoverItemsAsync lists, as Jellyfin would send it.</summary>
    public List<object> Items { get; } = [];

    public List<string> LibraryFolders { get; } = [];

    /// <summary>Items Jellyfin shows a cover for.</summary>
    public HashSet<string> Shown { get; } = [];

    /// <summary>Item id -> its folder, for the items Jellyfin reads a saved cover from.</summary>
    public Dictionary<string, string> ReadsFolder { get; } = [];

    public List<string> Uploads { get; } = [];

    public List<string> Refreshed { get; } = [];

    public List<string> Requests { get; } = [];

    /// <summary>What /Artists/AlbumArtists lists.</summary>
    public List<object> Artists { get; } = [];

    /// <summary>Item id -> the cover tag Jellyfin keeps showing, whatever is saved or refreshed.</summary>
    public Dictionary<string, string> Tags { get; } = [];

    /// <summary>Item id -> what Jellyfin answers when asked for its cover (an empty picture: "not found").</summary>
    public Dictionary<string, (HttpStatusCode Status, byte[] Body)> Pictures { get; } = [];

    /// <summary>Sites that answer "busy" to everything.</summary>
    public HashSet<string> Down { get; } = [];

    public void Json(string url, string json) =>
        Pages[url] = (Encoding.UTF8.GetBytes(json), "application/json");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;

        Requests.Add($"{request.Method} {uri.AbsoluteUri}");

        if (Down.Contains(uri.Host))
        {
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }

        if (uri.Host != "jellyfin.test")
        {
            return Pages.TryGetValue(uri.AbsoluteUri, out var page)
                ? Body(page.Body, page.Type)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        var parts = uri.AbsolutePath.Trim('/').Split('/');
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);

        if (parts is ["Library", "VirtualFolders"])
        {
            return Send(new[] { new { CollectionType = "music", Locations = LibraryFolders } });
        }

        if (parts is ["Items"] && query["Ids"] is { } ids)
        {
            return Send(new
            {
                Items = ids.Split(',').Select(id => new
                {
                    Id = id,
                    Name = "Title",
                    Type = "MusicAlbum",
                    ImageTags =
                        Tags.TryGetValue(id, out var tag) ? new Dictionary<string, string> { ["Primary"] = tag }
                        : Shown.Contains(id) ? new Dictionary<string, string> { ["Primary"] = "tag" }
                        : []
                })
            });
        }

        if (parts is ["Artists", "AlbumArtists"])
        {
            return Send(new { Items = Artists });
        }

        if (parts is ["Items"])
        {
            return Send(new { Items });
        }

        if (parts is ["Items", var refreshed, "Refresh"])
        {
            Refreshed.Add(refreshed);

            if (ReadsFolder.TryGetValue(refreshed, out var folder) &&
                Directory.EnumerateFiles(folder).Any(file => Path.GetFileNameWithoutExtension(file) is "folder" or "cover"))
            {
                Shown.Add(refreshed);
            }

            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        if (parts is ["Items", _, "RemoteImages"])
        {
            return Send(new { Images = Array.Empty<object>() });
        }

        if (parts is ["Items", var asked, "Images", "Primary"] && request.Method == HttpMethod.Get && Pictures.TryGetValue(asked, out var picture))
        {
            return new HttpResponseMessage(picture.Status) { Content = new ByteArrayContent(picture.Body) };
        }

        if (parts is ["Items", var uploaded, "Images", "Primary"] && request.Method == HttpMethod.Post)
        {
            Convert.FromBase64String(await request.Content!.ReadAsStringAsync(cancellationToken));

            Uploads.Add(uploaded);
            Shown.Add(uploaded);

            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Body(byte[] body, string type)
    {
        var content = new ByteArrayContent(body);

        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage Send(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };
}

[TestClass]
public class CoverNameTests
{
    [TestMethod]
    [DataRow("Summer Lights (Single)", "Summer Lights")]
    [DataRow("Night Drive (Single CD)", "Night Drive")]
    [DataRow("Greatest Hits [Disc 1]", "Greatest Hits")]
    [DataRow("Greatest Hits (CD 2)", "Greatest Hits")]
    [DataRow("Who Knows?", "Who Knows?")]
    public void Album_names_lose_what_only_describes_this_copy(string name, string expected) =>
        Assert.AreEqual(expected, CoverNames.AlbumForSearch(name));

    [TestMethod]
    public void Book_names_lose_series_prefixes_ids_and_numbers_and_give_up_a_written_author()
    {
        Assert.AreEqual(("The First Flight", "Jane Writer"), CoverNames.BookForSearch("[Star Cadets] - 01 - The First Flight (Jane Writer)"));
        Assert.AreEqual(("Field Notes", ""), CoverNames.BookForSearch("Field Notes [B01ABCDEFG]"));
        Assert.AreEqual(("Garden Book", ""), CoverNames.BookForSearch("Garden Book (114)"));
        Assert.AreEqual(("Space Opera (Revised Edition)", ""), CoverNames.BookForSearch("Space Opera (Revised Edition)"));
    }

    [TestMethod]
    public void Audiobook_titles_lose_unabridged_and_audible_original()
    {
        Assert.AreEqual("Night Train: A Story", CoverNames.AudiobookForSearch("Night Train: A Story (Unabridged)"));
        Assert.AreEqual("Rocks for Grown-Ups", CoverNames.AudiobookForSearch("Rocks for Grown-Ups: An Audible Original"));
    }

    [TestMethod]
    public void Email_addresses_and_placeholders_are_never_used_as_an_author()
    {
        Assert.AreEqual(string.Empty, CoverNames.UsableCreator("someone@example.com"));
        Assert.AreEqual(string.Empty, CoverNames.UsableCreator("Various Artists"));
        Assert.AreEqual(string.Empty, CoverNames.UsableCreator("Unknown"));
        Assert.AreEqual("Jane Writer", CoverNames.UsableCreator(" Jane Writer "));
        Assert.AreEqual("Field Notes", CoverNames.Safe("Field Notes someone@example.com"));
    }

    [TestMethod]
    public void Audible_ids_and_isbns_are_read_from_brackets()
    {
        Assert.AreEqual("B00TEST001", CoverNames.AsinIn(@"X:\Books\Night Train [B00TEST001]\Night Train [B00TEST001].m4b"));
        Assert.AreEqual("0306406152", CoverNames.AsinIn(@"X:\Books\Rocks [0306406152]\Rocks.m4b"));
        Assert.AreEqual(string.Empty, CoverNames.AsinIn(@"X:\Books\Rocks\Rocks.m4b"));

        Assert.IsTrue(CoverNames.IsIsbn("9780306406157"));
        Assert.IsTrue(CoverNames.IsIsbn("0306406152"));
        Assert.IsFalse(CoverNames.IsIsbn("0306406153"));
        Assert.AreEqual("0306406152", CoverNames.IsbnIn("Rocks [0306406152]"));
        Assert.AreEqual(string.Empty, CoverNames.IsbnIn("Rocks [0306406153]"));
    }

    [TestMethod]
    public void A_subtitle_costs_a_little_and_a_different_author_makes_it_unsure()
    {
        var score = CoverNames.TitleScore("A Long Road", "A Long Road: Book 2 of the Trail");

        Assert.IsGreaterThanOrEqualTo(0.8, score);
        Assert.AreEqual(CoverMatch.Close, CoverNames.Judge(score, CoverNames.SameCreator("Jane Writer", ["Jane Writer", "Sam Reader"])));
        Assert.AreEqual(CoverMatch.Unsure, CoverNames.Judge(score, CoverNames.SameCreator("Jane Writer", ["Someone Else"])));
        Assert.AreEqual(CoverMatch.Unsure, CoverNames.Judge(score, CoverNames.SameCreator("", ["Someone Else"])), "No author known: never sure from a name alone.");
        Assert.IsNull(CoverNames.Judge(CoverNames.TitleScore("A Long Road", "Cooking at Home"), true));
        Assert.AreEqual(CoverMatch.Close, CoverNames.Judge(CoverNames.TitleScore("Rock & Roll Nights 1", "Rock and Roll Nights"), true));
    }
}

[TestClass]
public class CoverServiceTests : TempFolderTest
{
    private const string AudibleFields = "response_groups=media,product_attrs,contributors&image_sizes=500,2400";

    private FakeCoverWeb _web = default!;
    private HistoryService _history = default!;
    private CoverService _covers = default!;

    [TestInitialize]
    public void Build()
    {
        _web = new FakeCoverWeb();

        var settings = new JellyfinSettings();
        var http = new HttpClient(_web);

        _history = new HistoryService(settings);
        _covers =
            new CoverService(http, new JellyfinClient(http, settings), _history, "Simplifiarr/test")
            {
                PickUpWait = TimeSpan.FromMilliseconds(300),
                PickUpCheckEvery = TimeSpan.FromMilliseconds(50),
                ITunesGap = TimeSpan.Zero,
                ITunesBusyWait = TimeSpan.Zero
            };

        _web.LibraryFolders.Add(Path.Combine(Folder, "Library"));
    }

    private static byte[] Jpeg(int width, int height)
    {
        var bytes = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };

        bytes.AddRange(new byte[14]);
        bytes.AddRange([0xFF, 0xC0, 0x00, 0x11, 0x08, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 0x03]);
        bytes.AddRange(new byte[9]);
        bytes.AddRange([0xFF, 0xD9]);

        return [.. bytes];
    }

    private CoverItem Album(string id, string folder) =>
        new(id, CoverKind.Album, "Summer Lights", "The Band", "", 2001, folder, false);

    private CoverOption Cover(string url, int size = 1500)
    {
        _web.Pages[url] = (Jpeg(size, size), "image/jpeg");

        return new CoverOption("Test", url, url, size, size, "Summer Lights · The Band", CoverMatch.Exact);
    }

    [TestMethod]
    public void Picture_sizes_are_read_from_the_first_bytes()
    {
        Assert.AreEqual((2400, 1800), CoverService.ImageSize(Jpeg(2400, 1800)));

        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0x05, 0xDC, 0, 0, 0x03, 0xE8];

        Assert.AreEqual((1500, 1000), CoverService.ImageSize(png));
        Assert.IsNull(CoverService.ImageSize("<html>"u8));
    }

    [TestMethod]
    public void Amazon_pictures_are_fetched_at_the_size_they_were_made()
    {
        Assert.AreEqual("https://m.media-amazon.com/images/I/91abc+x.jpg", CoverService.AmazonOriginal("https://m.media-amazon.com/images/I/91abc+x._SL2400_.jpg"));
        Assert.AreEqual("https://example.test/a._SL2400_.jpg", CoverService.AmazonOriginal("https://example.test/a._SL2400_.jpg"));
    }

    [TestMethod]
    public void The_cover_art_archive_answer_gives_the_front_cover_at_full_size()
    {
        using var document = JsonDocument.Parse("""
            {"images":[
              {"front":false,"image":"http://coverartarchive.org/release/r1/1.jpg","thumbnails":{}},
              {"front":true,"image":"http://coverartarchive.org/release/r1/2.jpg","thumbnails":{"500":"http://coverartarchive.org/release/r1/2-500.jpg","1200":"http://coverartarchive.org/release/r1/2-1200.jpg"}}
            ]}
            """);

        var option = CoverService.ParseCoverArt(document.RootElement)!;

        Assert.AreEqual("https://coverartarchive.org/release/r1/2.jpg", option.Url);
        Assert.AreEqual("https://coverartarchive.org/release/r1/2-500.jpg", option.ThumbnailUrl);
        Assert.AreEqual("https://coverartarchive.org/release/r1/2-1200.jpg", option.FallbackUrl);
    }

    [TestMethod]
    public void Surest_covers_come_first_and_then_the_biggest()
    {
        var ranked =
            CoverService.Rank(
            [
                new CoverOption("A", "a", "a", 500, 500, "", CoverMatch.Close),
                new CoverOption("B", "b", "b", 3000, 3000, "", CoverMatch.Unsure),
                new CoverOption("C", "c", "c", 2400, 2400, "", CoverMatch.Close),
                new CoverOption("D", "d", "d", 1000, 1000, "", CoverMatch.Exact)
            ]);

        CollectionAssert.AreEqual(new[] { "D", "C", "A", "B" }, ranked.Select(option => option.Source).ToArray());
    }

    [TestMethod]
    public async Task An_audiobook_with_an_audible_id_in_its_folder_gets_that_books_cover_at_full_size()
    {
        _web.Json($"https://api.audible.com/1.0/catalog/products/B00TEST001?{AudibleFields}", """
            {"product":{"asin":"B00TEST001","title":"Night Train","authors":[{"name":"Jane Writer"}],
              "product_images":{"500":"https://m.media-amazon.com/images/I/abc._SL500_.jpg","2400":"https://m.media-amazon.com/images/I/abc._SL2400_.jpg"}}}
            """);
        _web.Pages["https://m.media-amazon.com/images/I/abc.jpg"] = (Jpeg(2400, 2400), "image/jpeg");

        var item = new CoverItem("a1", CoverKind.Audiobook, "Night Train", "Jane Writer", "Night Train (Unabridged)", 2020, @"X:\Night Train [B00TEST001]\Night Train.m4b", false) { Asin = "B00TEST001" };

        var found = await _covers.FindAsync(item);
        var best = found.Best!;

        Assert.AreEqual(CoverMatch.Exact, best.Match);
        Assert.AreEqual("Audible", best.Source);
        Assert.AreEqual("https://m.media-amazon.com/images/I/abc.jpg", best.Url);
        Assert.AreEqual("https://m.media-amazon.com/images/I/abc._SL500_.jpg", best.ThumbnailUrl);
        Assert.AreEqual(2400, best.Width);
        Assert.IsFalse(_web.Requests.Any(request => request.Contains("jellyfin.test")), "Jellyfin has nothing to add for audiobooks.");
        Assert.AreSame(found, _covers.Found("a1"));
    }

    [TestMethod]
    public async Task An_audiobook_without_an_id_is_searched_by_title_and_author_and_judged()
    {
        _web.Json($"https://api.audible.com/1.0/catalog/products?title=Night%20Train&author=Jane%20Writer&num_results=10&products_sort_by=Relevance&{AudibleFields}", """
            {"products":[
              {"asin":"B1","title":"Night Train","subtitle":"A Story","authors":[{"name":"Jane Writer"}],"product_images":{"500":"https://m.media-amazon.com/images/I/one._SL500_.jpg"}},
              {"asin":"B2","title":"Night Train","authors":[{"name":"Someone Else"}],"product_images":{"500":"https://m.media-amazon.com/images/I/two._SL500_.jpg"}},
              {"asin":"B3","title":"Cooking at Home","authors":[{"name":"Jane Writer"}],"product_images":{"500":"https://m.media-amazon.com/images/I/three._SL500_.jpg"}}
            ]}
            """);

        var item = new CoverItem("a2", CoverKind.Audiobook, "Night Train", "Jane Writer", "", null, @"X:\Night Train\Night Train.m4b", false);

        var found = await _covers.FindAsync(item);

        Assert.HasCount(2, found.Options, "A different book by the same author isn't offered.");
        Assert.AreEqual(CoverMatch.Close, found.Options[0].Match);
        Assert.AreEqual("https://m.media-amazon.com/images/I/one.jpg", found.Best!.Url);
        Assert.AreEqual(CoverMatch.Unsure, found.Options[1].Match, "Another author: shown, but only as one to check.");
    }

    [TestMethod]
    public async Task An_album_with_a_musicbrainz_id_gets_its_cover_without_a_search()
    {
        _web.Json("https://coverartarchive.org/release-group/rg1", """{"images":[{"front":true,"image":"https://coverartarchive.org/release/r1/9.jpg","thumbnails":{"500":"https://coverartarchive.org/release/r1/9-500.jpg"}}]}""");
        _web.Pages["https://coverartarchive.org/release/r1/9.jpg"] = (Jpeg(3000, 3000), "image/jpeg");

        var found = await _covers.FindAsync(Album("m1", @"X:\Music\The Band\Summer Lights") with { MusicBrainzReleaseGroup = "rg1" });

        Assert.AreEqual(CoverMatch.Exact, found.Best!.Match);
        Assert.AreEqual(3000, found.Best.Width);
        Assert.IsFalse(_web.Requests.Any(request => request.Contains("musicbrainz.org")), "MusicBrainz itself is never searched.");
    }

    /// <summary>iTunes knows the artist (twice over, plus one with a longer name), with these albums.</summary>
    private void ITunesHas(string artist, string albums)
    {
        _web.Json(new Uri(CoverService.ITunesArtistUrl(artist)).AbsoluteUri, $$"""
            {"results":[
              {"wrapperType":"artist","artistName":"{{artist}}","artistId":7},
              {"wrapperType":"artist","artistName":"{{artist}} Tribute Players","artistId":8},
              {"wrapperType":"artist","artistName":"{{artist.ToUpperInvariant()}}","artistId":9}
            ]}
            """);
        _web.Json(new Uri(CoverService.ITunesAlbumsUrl([7, 9])).AbsoluteUri, albums);
    }

    private const string BandOnITunes = """
        {"resultCount":3,"results":[
          {"wrapperType":"collection","collectionName":"Summer Lights - Single","artistName":"The Band","releaseDate":"2001-05-01T07:00:00Z","artworkUrl100":"https://is1.mzstatic.test/image/thumb/a/x.jpg/100x100bb.jpg"},
          {"wrapperType":"collection","collectionName":"Night Drive","artistName":"The Band","releaseDate":"2003-01-01T07:00:00Z","artworkUrl100":"https://is1.mzstatic.test/image/thumb/b/y.jpg/100x100bb.jpg"},
          {"wrapperType":"artist","artistName":"The Band"}
        ]}
        """;

    [TestMethod]
    public async Task An_album_is_found_on_itunes_and_deezer_and_the_biggest_sure_one_is_suggested()
    {
        ITunesHas("The Band", BandOnITunes);
        _web.Pages["https://is1.mzstatic.test/image/thumb/a/x.jpg/3000x3000bb.jpg"] = (Jpeg(3000, 3000), "image/jpeg");

        _web.Json(new Uri(CoverService.DeezerSearchUrl("The Band", "Summer Lights")).AbsoluteUri, """
            {"data":[
              {"title":"Summer Lights","md5_image":"abc","cover_xl":"https://cdn.deezer.test/abc/1000x1000.jpg","cover_big":"https://cdn.deezer.test/abc/500x500.jpg","artist":{"name":"The Band"}},
              {"title":"Summer Lights","md5_image":"def","cover_xl":"https://cdn.deezer.test/def/1000x1000.jpg","artist":{"name":"Other People"}},
              {"title":"Summer Lights","md5_image":"","cover_xl":"https://cdn.deezer.test//1000x1000.jpg","artist":{"name":"The Band"}}
            ]}
            """);

        var found = await _covers.FindAsync(Album("m2", @"X:\Music\The Band\Summer Lights (Single)") with { Name = "Summer Lights (Single)" });

        Assert.AreEqual("iTunes", found.Best!.Source, "\" - Single\" on the store's name doesn't count against it.");
        Assert.AreEqual(CoverMatch.Close, found.Best.Match);
        Assert.AreEqual(3000, found.Best.Width);
        Assert.AreEqual("https://is1.mzstatic.test/image/thumb/a/x.jpg/600x600bb.jpg", found.Best.ThumbnailUrl);
        Assert.AreEqual("https://is1.mzstatic.test/image/thumb/a/x.jpg/1200x1200bb.jpg", found.Best.FallbackUrl);
        Assert.IsTrue(found.Options.Any(option => option is { Source: "Deezer", Match: CoverMatch.Close, Width: 1000 }));
        Assert.AreEqual(CoverMatch.Unsure, found.Options.Single(option => option.Url.Contains("/def/")).Match, "Another artist: only one to check.");
        Assert.IsFalse(found.Options.Any(option => option.Url.Contains("//1000")), "Deezer albums without a cover aren't offered.");
        Assert.IsFalse(found.Options.Any(option => option.FoundAs.StartsWith("Night Drive", StringComparison.Ordinal)), "Another album by the band isn't offered.");
    }

    [TestMethod]
    public async Task Itunes_is_asked_once_for_every_album_by_the_same_artist()
    {
        ITunesHas("The Band", BandOnITunes);

        var told = new List<CoverSuggestion>();

        await _covers.FindManyAsync(
            [
                Album("m4", @"X:\Music\The Band\Summer Lights"),
                Album("m5", @"X:\Music\The Band\Night Drive") with { Name = "Night Drive" }
            ],
            suggestion =>
            {
                lock (told)
                {
                    told.Add(suggestion);
                }
            });

        Assert.AreEqual(2, _web.Requests.Count(request => request.Contains("itunes.apple.com")), "Who the artist is, then all their albums.");
        Assert.AreEqual("iTunes", _covers.Found("m5")!.Best!.Source);
        Assert.IsFalse(_covers.Found("m5")!.StillLooking);

        // Told first what the quick sites found, then again with iTunes.
        CollectionAssert.AreEqual(new[] { true, true, false, false }, told.Select(suggestion => suggestion.StillLooking).ToArray());
        Assert.IsFalse(told.Take(2).Any(suggestion => suggestion.Options.Any(option => option.Source == "iTunes")));
    }

    [TestMethod]
    public async Task An_artist_with_one_album_to_find_costs_one_itunes_search()
    {
        _web.Json(new Uri(CoverService.ITunesSearchUrl("The Band", "Summer Lights")).AbsoluteUri, BandOnITunes);

        await _covers.FindManyAsync([Album("m9", @"X:\Music\The Band\Summer Lights")], _ => { });

        Assert.AreEqual(1, _web.Requests.Count(request => request.Contains("itunes.apple.com")));
        Assert.AreEqual("iTunes", _covers.Found("m9")!.Best!.Source);
    }

    [TestMethod]
    public async Task An_album_whose_artist_itunes_doesnt_know_is_searched_by_name()
    {
        _web.Json(new Uri(CoverService.ITunesArtistUrl("The Band")).AbsoluteUri, """{"results":[{"wrapperType":"artist","artistName":"The Bandits","artistId":3}]}""");
        _web.Json(new Uri(CoverService.ITunesSearchUrl("The Band", "Summer Lights")).AbsoluteUri, BandOnITunes);

        var found = await _covers.FindAsync(Album("m6", @"X:\Music\The Band\Summer Lights"));

        Assert.AreEqual("iTunes", found.Best!.Source);
        Assert.AreEqual(2, _web.Requests.Count(request => request.Contains("itunes.apple.com")));
        Assert.IsFalse(_web.Requests.Any(request => request.Contains("/lookup")), "A different artist's albums aren't fetched.");
    }

    [TestMethod]
    public async Task A_site_that_doesnt_answer_is_said_so_and_asked_again_next_time()
    {
        _web.Down.Add("api.deezer.com");
        _web.Down.Add("itunes.apple.com");

        var item = Album("m3", @"X:\Music\The Band\Summer Lights");
        var found = await _covers.FindAsync(item);

        Assert.IsEmpty(found.Options);
        Assert.HasCount(2, found.Notes);
        Assert.IsTrue(found.Notes.Any(note => note.StartsWith("Deezer", StringComparison.Ordinal)));
        Assert.IsNull(_covers.Found("m3"), "Not kept, so it's asked again.");
    }

    [TestMethod]
    public async Task One_site_not_answering_still_leaves_the_others_covers()
    {
        _web.Down.Add("api.deezer.com");
        ITunesHas("The Band", BandOnITunes);

        var found = await _covers.FindAsync(Album("m7", @"X:\Music\The Band\Summer Lights"));

        Assert.AreEqual("iTunes", found.Best!.Source);
        Assert.HasCount(1, found.Notes);
    }

    [TestMethod]
    public void Itunes_pictures_are_asked_for_at_the_size_wanted()
    {
        Assert.AreEqual("https://a.test/x.png/3000x3000bb.jpg", CoverService.ITunesArtwork("https://a.test/x.png/100x100bb.jpg", 3000));
        Assert.AreEqual("https://a.test/x.jpg/600x600bb.jpg", CoverService.ITunesArtwork("https://a.test/x.jpg/60x60bb-85.jpg", 600));
        Assert.AreEqual("https://a.test/plain.jpg", CoverService.ITunesArtwork("https://a.test/plain.jpg", 3000));
        Assert.AreEqual("Summer Lights", CoverNames.StoreTitle("Summer Lights - Single"));
        Assert.AreEqual("Night Drive", CoverNames.StoreTitle("Night Drive - EP"));
        Assert.AreEqual("Rock - Roll", CoverNames.StoreTitle("Rock - Roll"));
    }

    [TestMethod]
    public void A_big_sure_cover_is_suggested_over_a_small_exact_one()
    {
        var item = Album("m8", @"X:\Music\The Band\Summer Lights");

        var suggestion =
            new CoverSuggestion(item,
            [
                new CoverOption("A", "a", "a", 900, 800, "", CoverMatch.Exact),
                new CoverOption("B", "b", "b", 3000, 3000, "", CoverMatch.Close),
                new CoverOption("C", "c", "c", 3000, 3000, "", CoverMatch.Unsure)
            ], []);

        Assert.AreEqual("B", suggestion.Best!.Source);
        Assert.AreEqual("A", (suggestion with { Options = [suggestion.Options[0], suggestion.Options[2]] }).Best!.Source, "With nothing bigger and sure, the small exact one.");
    }

    [TestMethod]
    public async Task A_book_author_that_is_an_email_address_is_never_sent_to_a_cover_site()
    {
        _web.Json("https://openlibrary.org/search.json?title=Field%20Notes&fields=key,title,author_name,cover_i,first_publish_year&limit=5", """
            {"docs":[{"title":"Field Notes","author_name":["Jane Writer"],"cover_i":42,"first_publish_year":2012}]}
            """);

        var item = new CoverItem("b1", CoverKind.Book, "Field Notes (someone@example.com)", "", "", null, @"X:\Books\Field Notes\Field Notes.epub", false);

        var found = await _covers.FindAsync(item);

        Assert.AreEqual("https://covers.openlibrary.org/b/id/42.jpg", found.Options.Single().Url, "The picture as uploaded, not the 500-pixel one.");
        Assert.AreEqual("https://covers.openlibrary.org/b/id/42-L.jpg", found.Options[0].FallbackUrl);
        Assert.AreEqual(CoverMatch.Unsure, found.Options[0].Match, "No usable author: shown, but only as one to check.");
        Assert.IsNull(found.Best);
        Assert.IsFalse(_web.Requests.Any(request => request.Contains("example.com") || request.Contains("%40") || request.Contains('@')), string.Join("\n", _web.Requests));
    }

    [TestMethod]
    public async Task A_book_with_an_isbn_is_looked_up_by_it()
    {
        _web.Json("https://openlibrary.org/search.json?isbn=9780306406157&fields=key,title,author_name,cover_i,first_publish_year&limit=1", """
            {"docs":[{"title":"Field Notes","author_name":["Jane Writer"],"cover_i":7}]}
            """);

        var found = await _covers.FindAsync(new CoverItem("b2", CoverKind.Book, "Field Notes", "Jane Writer", "", null, @"X:\Books\Field Notes\Field Notes.epub", false) { Isbn = "9780306406157" });

        Assert.AreEqual(CoverMatch.Exact, found.Best!.Match);
        Assert.AreEqual("https://covers.openlibrary.org/b/id/7.jpg", found.Best.Url);
    }

    [TestMethod]
    public void Covers_go_in_the_titles_own_folder_under_the_name_jellyfin_reads()
    {
        var album = Path.Combine(Folder, "Library", "The Band", "Summer Lights");
        Directory.CreateDirectory(album);

        var book = WriteFile(@"Library\Field Notes\Field Notes.epub");
        WriteFile(@"Library\Field Notes\Field Notes.pdf");

        var audiobook = WriteFile(@"Library\Night Train\Night Train.m4b");

        var folders = _web.LibraryFolders;

        Assert.AreEqual(Path.Combine(album, "folder.jpg"), CoverService.TargetFor(Album("m", album), "image/jpeg", folders).File);
        Assert.AreEqual(Path.Combine(album, "folder.png"), CoverService.TargetFor(Album("m", album), "image/png", folders).File);
        Assert.AreEqual(Path.Combine(Path.GetDirectoryName(book)!, "cover.jpg"), CoverService.TargetFor(new CoverItem("b", CoverKind.Book, "Field Notes", "", "", null, book, false), "image/jpeg", folders).File, "The same book in two formats shares one cover.");
        Assert.AreEqual(Path.Combine(Path.GetDirectoryName(audiobook)!, "folder.jpg"), CoverService.TargetFor(new CoverItem("a", CoverKind.Audiobook, "Night Train", "", "", null, audiobook, false), "image/jpeg", folders).File);
    }

    [TestMethod]
    public void A_shared_folder_a_library_folder_or_an_existing_cover_means_nothing_is_saved()
    {
        var shared = WriteFile(@"Library\Mixed\One.epub");
        WriteFile(@"Library\Mixed\Two.epub");

        var loose = WriteFile(@"Library\Loose.epub");

        var album = Path.Combine(Folder, "Library", "The Band", "Summer Lights");
        WriteFile(@"Library\The Band\Summer Lights\Cover.JPG");

        var folders = _web.LibraryFolders;

        Assert.Contains("other titles", CoverService.TargetFor(new CoverItem("b", CoverKind.Book, "One", "", "", null, shared, false), "image/jpeg", folders).WhyNot!);
        Assert.Contains("library folder", CoverService.TargetFor(new CoverItem("b", CoverKind.Book, "Loose", "", "", null, loose, false), "image/jpeg", folders).WhyNot!);
        Assert.Contains("already has Cover.JPG", CoverService.TargetFor(Album("m", album), "image/jpeg", folders).WhyNot!);
        Assert.Contains("can't be reached", CoverService.TargetFor(Album("m", Path.Combine(Folder, "Gone")), "image/jpeg", folders).WhyNot!);
    }

    [TestMethod]
    public async Task Your_own_picture_or_link_is_saved_in_the_titles_folder_like_a_found_cover()
    {
        var album = Path.Combine(Folder, "Library", "The Band", "Summer Lights");
        Directory.CreateDirectory(album);
        _web.ReadsFolder["m1"] = album;

        var own = Jpeg(2000, 2000);
        var result = await _covers.AddOwnAsync(Album("m1", album), own);

        Assert.IsTrue(result.Done, result.Message);
        Assert.AreEqual(Path.Combine(album, "folder.jpg"), result.SavedTo);
        CollectionAssert.AreEqual(own, File.ReadAllBytes(result.SavedTo!));

        var book = WriteFile(@"Library\Field Notes\Field Notes.epub");
        _web.ReadsFolder["b1"] = Path.GetDirectoryName(book)!;
        _web.Pages["https://pictures.test/mine.png"] = (Jpeg(1600, 2400), "image/jpeg");

        var linked = await _covers.AddFromLinkAsync(new CoverItem("b1", CoverKind.Book, "Field Notes", "", "", null, book, false), " https://pictures.test/mine.png ");

        Assert.IsTrue(linked.Done, linked.Message);
        Assert.AreEqual(Path.Combine(Path.GetDirectoryName(book)!, "cover.jpg"), linked.SavedTo, "Named for what the picture is, not the link.");

        var notALink = await _covers.AddFromLinkAsync(Album("m2", album), "file:///C:/secret.jpg");

        Assert.IsFalse(notALink.Done);
        Assert.IsFalse(_web.Requests.Any(request => request.Contains("secret")));

        var notAPicture = await _covers.AddOwnAsync(Album("m3", album), "<html>"u8.ToArray());

        Assert.IsFalse(notAPicture.Done);
    }

    [TestMethod]
    public async Task A_title_with_a_cover_gets_it_replaced_in_its_folder()
    {
        var album = Path.Combine(Folder, "Library", "The Band", "Summer Lights");
        Directory.CreateDirectory(album);
        File.WriteAllBytes(Path.Combine(album, "folder.jpg"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(album, "cover.png"), [4, 5, 6]);
        File.WriteAllBytes(Path.Combine(album, "back.jpg"), [7, 8, 9]);
        _web.ReadsFolder["m1"] = album;

        var option = Cover("https://covers.test/new.jpg");
        var item = Album("m1", album) with { HasCover = true, CoverTag = "old" };

        var result = (await _covers.AddAsync([(item, option)])).Single();

        Assert.IsTrue(result.Done, result.Message);
        CollectionAssert.AreEqual(_web.Pages[option.Url].Body, File.ReadAllBytes(Path.Combine(album, "folder.jpg")));
        Assert.IsFalse(File.Exists(Path.Combine(album, "cover.png")), "The old cover picture goes, so Jellyfin can't keep showing it.");
        Assert.IsTrue(File.Exists(Path.Combine(album, "back.jpg")), "Other pictures stay.");
        Assert.IsEmpty(_web.Uploads);
    }

    [TestMethod]
    public async Task A_replaced_cover_jellyfin_keeps_showing_the_old_one_for_is_given_to_it()
    {
        var album = Path.Combine(Folder, "Library", "The Band", "Summer Lights");
        Directory.CreateDirectory(album);
        File.WriteAllBytes(Path.Combine(album, "folder.jpg"), [1, 2, 3]);
        _web.Tags["m1"] = "old";

        var result = (await _covers.AddAsync([(Album("m1", album) with { HasCover = true, CoverTag = "old" }, Cover("https://covers.test/new.jpg"))])).Single();

        Assert.IsTrue(result.Done, result.Message);
        CollectionAssert.AreEqual(new[] { "m1" }, _web.Uploads, "Still the old one after the wait: given to Jellyfin directly.");
        Assert.Contains("given to Jellyfin too", result.Message);
    }

    [TestMethod]
    public async Task An_artist_picture_is_found_on_deezer_and_given_to_jellyfin()
    {
        _web.Artists.Add(new { Id = "a1", Name = "The Band", Type = "MusicArtist", Path = @"X:\Jellyfin\metadata\artists\The Band", ImageTags = new Dictionary<string, string>() });

        var artist = (await _covers.AllAsync(CoverKind.Artist)).Single();

        Assert.AreEqual(CoverKind.Artist, artist.Kind);
        Assert.AreEqual("The Band", artist.Creator, "An artist sits with their own albums.");
        Assert.IsFalse(artist.HasCover);

        _web.Json(new Uri(CoverService.DeezerArtistUrl("The Band")).AbsoluteUri, """
            {"data":[
              {"name":"The Band","picture_xl":"https://cdn.deezer.test/images/artist/abc/1000x1000.jpg","picture_big":"https://cdn.deezer.test/images/artist/abc/500x500.jpg"},
              {"name":"The Band","picture_xl":"https://cdn.deezer.test/images/artist//1000x1000.jpg"},
              {"name":"The Band Official","picture_xl":"https://cdn.deezer.test/images/artist/def/1000x1000.jpg"},
              {"name":"The Bandits","picture_xl":"https://cdn.deezer.test/images/artist/jkl/1000x1000.jpg"},
              {"name":"Cooking Show","picture_xl":"https://cdn.deezer.test/images/artist/ghi/1000x1000.jpg"}
            ]}
            """);

        var found = await _covers.FindAsync(artist);

        Assert.AreEqual("https://cdn.deezer.test/images/artist/abc/1000x1000.jpg", found.Best!.Url);
        Assert.AreEqual(CoverMatch.Close, found.Best.Match);
        Assert.HasCount(2, found.Options, "Not the one without a picture, nor other names altogether.");
        Assert.AreEqual(CoverMatch.Unsure, found.Options[1].Match);

        var result = await _covers.AddOwnAsync(artist, Jpeg(1200, 1200));

        Assert.IsTrue(result.Done, result.Message);
        Assert.IsNull(result.SavedTo, "Nothing is written in Jellyfin's own folders.");
        CollectionAssert.AreEqual(new[] { "a1" }, _web.Uploads);
    }

    [TestMethod]
    public async Task A_saved_cover_jellyfin_picks_up_is_not_given_to_it_again()
    {
        var album = Path.Combine(Folder, "Library", "The Band", "Summer Lights");
        Directory.CreateDirectory(album);
        _web.ReadsFolder["m1"] = album;

        var option = Cover("https://covers.test/one.jpg");

        var result = (await _covers.AddAsync([(Album("m1", album), option)])).Single();

        Assert.IsTrue(result.Done, result.Message);
        Assert.AreEqual(Path.Combine(album, "folder.jpg"), result.SavedTo);
        CollectionAssert.AreEqual(_web.Pages[option.Url].Body, File.ReadAllBytes(result.SavedTo!));
        CollectionAssert.AreEqual(new[] { "m1" }, _web.Refreshed);
        Assert.IsEmpty(_web.Uploads);
        Assert.Contains("Jellyfin shows it now", result.Message);

        var record = (await _history.GetHistoryAsync()).Single();

        Assert.AreEqual(HistoryActionType.CoverAdded, record.ActionType);
        Assert.AreEqual(result.SavedTo, record.LibraryPath);
    }

    [TestMethod]
    public async Task A_saved_cover_jellyfin_doesnt_pick_up_is_given_to_it_directly()
    {
        var audiobook = WriteFile(@"Library\Night Train\Night Train.m4b");

        var result =
            (await _covers.AddAsync([(new CoverItem("a1", CoverKind.Audiobook, "Night Train", "", "", null, audiobook, false), Cover("https://covers.test/two.jpg"))])).Single();

        Assert.IsTrue(result.Done, result.Message);
        Assert.IsTrue(File.Exists(Path.Combine(Path.GetDirectoryName(audiobook)!, "folder.jpg")));
        CollectionAssert.AreEqual(new[] { "a1" }, _web.Uploads);
        Assert.Contains("given to Jellyfin too", result.Message);
    }

    [TestMethod]
    public async Task A_title_sharing_its_folder_gets_its_cover_from_jellyfin_only_and_nothing_is_replaced()
    {
        var shared = WriteFile(@"Library\Mixed\One.epub");
        WriteFile(@"Library\Mixed\Two.epub");

        var album = Path.Combine(Folder, "Library", "The Band", "Summer Lights");
        var existing = WriteFile(@"Library\The Band\Summer Lights\folder.jpg", "mine");

        var results =
            await _covers.AddAsync(
            [
                (new CoverItem("b1", CoverKind.Book, "One", "", "", null, shared, false), Cover("https://covers.test/three.jpg")),
                (Album("m1", album), Cover("https://covers.test/four.jpg"))
            ]);

        Assert.IsTrue(results.All(result => result.Done && result.SavedTo is null));
        CollectionAssert.AreEquivalent(new[] { "b1", "m1" }, _web.Uploads);
        Assert.IsFalse(Directory.EnumerateFiles(Path.GetDirectoryName(shared)!).Any(file => file.EndsWith(".jpg")));
        Assert.AreEqual("mine", File.ReadAllText(existing));
        Assert.IsEmpty(_web.Refreshed);
    }

    [TestMethod]
    public async Task Something_that_isnt_a_picture_is_never_saved_or_sent()
    {
        var album = Path.Combine(Folder, "Library", "The Band", "Summer Lights");
        Directory.CreateDirectory(album);
        _web.Pages["https://covers.test/page"] = (Encoding.UTF8.GetBytes("<html></html>"), "text/html");

        var result =
            (await _covers.AddAsync([(Album("m1", album), new CoverOption("Test", "https://covers.test/page", "", null, null, "", CoverMatch.Exact))])).Single();

        Assert.IsFalse(result.Done);
        Assert.IsEmpty(Directory.EnumerateFiles(album));
        Assert.IsEmpty(_web.Uploads);
    }

    private void ListedWithCover(string id) =>
        _web.Items.Add(new { Id = id, Name = id, Type = "MusicAlbum", AlbumArtist = "The Band", Path = $@"X:\Music\{id}", ImageTags = new Dictionary<string, string> { ["Primary"] = "tag" } });

    [TestMethod]
    public async Task A_cover_jellyfin_lists_but_cant_show_counts_as_missing()
    {
        foreach (var id in new[] { "fine", "gone", "empty", "page", "error", "busy", "gif" })
        {
            ListedWithCover(id);
        }

        _web.Pictures["fine"] = (HttpStatusCode.OK, Jpeg(400, 400));
        _web.Pictures["gif"] = (HttpStatusCode.OK, "GIF89a..."u8.ToArray());
        _web.Pictures["empty"] = (HttpStatusCode.OK, []);
        _web.Pictures["page"] = (HttpStatusCode.OK, "<html></html>"u8.ToArray());
        _web.Pictures["error"] = (HttpStatusCode.InternalServerError, []);
        _web.Pictures["busy"] = (HttpStatusCode.ServiceUnavailable, []);

        var missing = await _covers.MissingAsync(CoverKind.Album);

        CollectionAssert.AreEquivalent(new[] { "gone", "empty", "page", "error" }, missing.Select(item => item.Id).ToArray(), "A busy Jellyfin says nothing about the cover.");
        Assert.IsTrue(missing.All(item => item.IsBroken && !item.HasCover));
        CollectionAssert.AreEquivalent(new[] { "fine", "busy", "gif" }, (await _covers.AllAsync(CoverKind.Album)).Where(item => item.HasCover).Select(item => item.Id).ToArray());
    }

    [TestMethod]
    public async Task A_broken_cover_put_right_stops_counting_and_good_ones_arent_asked_for_again()
    {
        ListedWithCover("m1");
        ListedWithCover("m2");
        _web.Pictures["m2"] = (HttpStatusCode.OK, Jpeg(400, 400));

        Assert.AreEqual("m1", (await _covers.MissingAsync(CoverKind.Album)).Single().Id);

        _web.Pictures["m1"] = (HttpStatusCode.OK, Jpeg(400, 400));

        Assert.IsEmpty(await _covers.MissingAsync(CoverKind.Album));
        Assert.HasCount(1, _web.Requests.Where(request => request.Contains("/Items/m2/Images/")));
    }

    [TestMethod]
    public void A_broken_cover_is_replaced_in_its_folder_but_a_good_picture_there_is_left()
    {
        var album = Path.Combine(Folder, "Library", "The Band", "Summer Lights");
        Directory.CreateDirectory(album);
        File.WriteAllBytes(Path.Combine(album, "folder.jpg"), []);

        var item = Album("m1", album) with { IsBroken = true, CoverTag = "old" };

        Assert.AreEqual(Path.Combine(album, "folder.jpg"), CoverService.TargetFor(item, "image/jpeg", []).File);
        Assert.IsNull(CoverService.TargetFor(item with { IsBroken = false }, "image/jpeg", []).File);

        File.WriteAllBytes(Path.Combine(album, "cover.jpg"), Jpeg(400, 400));

        var target = CoverService.TargetFor(item, "image/jpeg", []);

        Assert.IsNull(target.File);
        Assert.Contains("cover.jpg", target.WhyNot!);
    }

    [TestMethod]
    public async Task Only_titles_without_a_cover_are_listed_and_skipped_ones_stay_out()
    {
        _web.Items.Add(new { Id = "m1", Name = "Summer Lights", Type = "MusicAlbum", AlbumArtist = "The Band", Path = @"X:\Music\Summer Lights", ImageTags = new Dictionary<string, string>() });
        _web.Items.Add(new { Id = "m2", Name = "Night Drive", Type = "MusicAlbum", AlbumArtist = "The Band", Path = @"X:\Music\Night Drive", ImageTags = new Dictionary<string, string> { ["Primary"] = "tag" } });
        _web.Items.Add(new { Id = "m3", Name = "Greatest Hits", Type = "MusicAlbum", AlbumArtist = "someone@example.com", Path = @"X:\Music\Greatest Hits", ImageTags = new Dictionary<string, string>(), ProviderIds = new { MusicBrainzReleaseGroup = "rg9" } });

        _web.Pictures["m2"] = (HttpStatusCode.OK, Jpeg(400, 400));

        var missing = await _covers.MissingAsync(CoverKind.Album);

        CollectionAssert.AreEqual(new[] { "m1", "m3" }, missing.Select(item => item.Id).ToArray());
        Assert.AreEqual("The Band", missing[0].Creator);
        Assert.AreEqual(string.Empty, missing[1].Creator, "An email address is never kept as the artist.");
        Assert.AreEqual("rg9", missing[1].MusicBrainzReleaseGroup);

        _covers.Skip("m1");

        CollectionAssert.AreEqual(new[] { "m3" }, (await _covers.MissingAsync(CoverKind.Album)).Select(item => item.Id).ToArray());
        Assert.AreEqual(1, _covers.SkippedCount);

        _covers.ShowSkipped();

        Assert.HasCount(2, await _covers.MissingAsync(CoverKind.Album));
    }
}
