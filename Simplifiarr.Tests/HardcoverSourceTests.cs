using System.Net;
using System.Text;
using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services.Metadata;

namespace Simplifiarr.Tests;

[TestClass]
public class HardcoverSourceTests : TempFolderTest
{
    /// <summary>Hardcover's API: answers by what the query asks for.</summary>
    private sealed class FakeHardcover : HttpMessageHandler
    {
        public List<(string Query, JsonElement Variables, string? Authorization)> Asked { get; } = [];

        public string Editions { get; set; } = """{"data":{"editions":[]}}""";

        public string Search { get; set; } = """{"data":{"search":{"results":{"hits":[]}}}}""";

        public string Books { get; set; } = """{"data":{"books":[]}}""";

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var query = body.RootElement.GetProperty("query").GetString()!;

            Asked.Add((query, body.RootElement.GetProperty("variables").Clone(), request.Headers.TryGetValues("authorization", out var values) ? values.First() : null));

            if (Status != HttpStatusCode.OK)
            {
                return new HttpResponseMessage(Status) { Content = new StringContent("""{"error":"insufficient_scope"}""") };
            }

            var json = query.Contains("editions(") ? Editions : query.Contains("search(") ? Search : Books;

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private const string Book =
        """
        {
          "id": 4242, "slug": "the-quiet-pier", "title": "The Quiet Pier", "description": "A town by the sea.",
          "release_year": 2019, "cached_tags": {"Genre": [{"tag": "Fantasy"}, {"tag": "Fiction"}]},
          "image": {"url": "https://assets.hardcover.app/pier.jpg"},
          "contributions": [{"contribution": null, "author": {"name": "Ada Moss"}}, {"contribution": "Narrator", "author": {"name": "Low Tide"}}],
          "book_series": [
            {"position": 9, "featured": false, "series": {"name": "Sea Stories", "books_count": 40, "primary_books_count": 30}},
            {"position": 2, "featured": true, "series": {"name": "Pier Tales", "books_count": 9, "primary_books_count": 6}}
          ],
          "default_physical_edition": {"isbn_13": "9780000000002", "isbn_10": null, "publisher": {"name": "Harbour Press"}}
        }
        """;

    private static SimplifiarrSettings Settings(string token = "Bearer abc123") => new() { HardcoverApiToken = token };

    private static MetadataItem Item(string title, params string[] authors) =>
        new BookRecord { Path = "x", Title = title, Authors = [.. authors] }.ToItem();

    private (HardcoverSource Source, FakeHardcover Web) Make()
    {
        var web = new FakeHardcover();

        return (new HardcoverSource(new HttpClient(web), Path.Combine(Folder, "hardcover")) { Gap = TimeSpan.Zero }, web);
    }

    [TestMethod]
    public void NeedsAToken()
    {
        var (source, _) = Make();

        Assert.IsNotNull(source.NotReady(Settings(string.Empty)));
        Assert.IsNull(source.NotReady(Settings()));
        Assert.AreEqual("abc123", HardcoverSource.Token(Settings()), "Hardcover's page shows the token with \"Bearer \" in front.");
    }

    [TestMethod]
    public async Task SearchesThenFillsTheSeriesAndItsNumber()
    {
        var (source, web) = Make();
        web.Search = """{"data":{"search":{"results":{"hits":[{"document":{"id":"4242","title":"The Quiet Pier","author_names":["Ada Moss"]}}]}}}}""";
        web.Books = $$$"""{"data":{"books":[{{{Book}}}]}}""";

        var found = await source.LookupAsync(Item("The Quiet Pier", "Ada Moss"), [], Settings(), null, CancellationToken.None);

        Assert.IsNotNull(found);
        Assert.AreEqual(MetadataMatch.Exact, found.Match);
        Assert.AreEqual("Pier Tales #2", found.Values[MetadataFields.BookSeries].Single(), "The featured series wins.");
        CollectionAssert.AreEqual(new[] { "Ada Moss" }, found.Values[MetadataFields.Authors], "A narrator isn't an author.");
        Assert.AreEqual("Harbour Press", found.Values[MetadataFields.Publisher].Single());
        Assert.AreEqual("2019", found.Values[MetadataFields.Year].Single());
        CollectionAssert.Contains(found.Values[MetadataFields.Genres], "Fantasy");
        CollectionAssert.Contains(found.Values[MetadataFields.Ids], MetadataIds.Make("hardcover", "the-quiet-pier"));
        CollectionAssert.Contains(found.Values[MetadataFields.Ids], MetadataIds.Make("isbn", "9780000000002"));
        Assert.AreEqual("https://assets.hardcover.app/pier.jpg", found.Values[MetadataFields.Poster].Single());
        Assert.AreEqual("https://hardcover.app/books/the-quiet-pier", found.Link);
        StringAssert.Contains(found.FoundAs, "Pier Tales, 2 of 6");

        Assert.AreEqual("Bearer abc123", web.Asked[0].Authorization, "\"Bearer \" is sent once.");
        Assert.AreEqual(4242, web.Asked[1].Variables.GetProperty("id").GetInt32());
    }

    [TestMethod]
    public async Task SkipsAHitThatIsAnotherBook()
    {
        var (source, web) = Make();
        web.Search = """{"data":{"search":{"results":"{\"hits\":[{\"document\":{\"id\":7,\"title\":\"Lantern House\",\"author_names\":[\"Grey Moss\"]}}]}"}}}""";

        var found = await source.LookupAsync(Item("The Quiet Pier", "Ada Moss"), [], Settings(), null, CancellationToken.None);

        Assert.IsNull(found);
        Assert.IsFalse(web.Asked.Any(asked => asked.Query.Contains("books(")), "A book that doesn't fit isn't fetched.");
    }

    [TestMethod]
    public async Task LooksUpByIsbnFirst()
    {
        var (source, web) = Make();
        web.Editions = $$$"""{"data":{"editions":[{"isbn_13":"9780000000019","isbn_10":null,"publisher":{"name":"Tide Books"},"book":{{{Book}}}}]}}""";

        var found = await source.LookupAsync(Item("The Quiet Pier", "Ada Moss"), [MetadataIds.Make("isbn", "9780000000019")], Settings(), null, CancellationToken.None);

        Assert.IsNotNull(found);
        Assert.HasCount(1, web.Asked);
        Assert.AreEqual("9780000000019", web.Asked[0].Variables.GetProperty("isbn").GetString());
        Assert.AreEqual("Tide Books", found.Values[MetadataFields.Publisher].Single(), "That edition's publisher.");
        CollectionAssert.Contains(found.Values[MetadataFields.Ids], MetadataIds.Make("isbn", "9780000000019"));
    }

    [TestMethod]
    public async Task TakesABookPickedByItsPage()
    {
        var (source, web) = Make();
        web.Books = $$$"""{"data":{"books":[{{{Book}}}]}}""";

        Assert.AreEqual("the-quiet-pier", HardcoverSource.Slug("https://hardcover.app/books/the-quiet-pier/editions"));

        var found = await source.LookupAsync(Item("pier", "Unknown"), [], Settings(), "https://hardcover.app/books/the-quiet-pier", CancellationToken.None);

        Assert.IsNotNull(found);
        Assert.AreEqual("the-quiet-pier", web.Asked.Single().Variables.GetProperty("slug").GetString());

        // Another site's page isn't Hardcover's to look up.
        Assert.IsNull(await source.LookupAsync(Item("pier"), [], Settings(), "https://openlibrary.org/works/OL1W", CancellationToken.None));
    }

    [TestMethod]
    public async Task SaysWhenTheTokenLacksThePermission()
    {
        var (source, web) = Make();
        web.Status = HttpStatusCode.Forbidden;

        var problem = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            source.LookupAsync(Item("The Quiet Pier", "Ada Moss"), [], Settings(), null, CancellationToken.None));

        StringAssert.Contains(problem.Message, "read:catalog");
        Assert.DoesNotContain("abc123", problem.Message, "The token is never said.");
    }

    [TestMethod]
    public async Task SaysAGraphQlError()
    {
        var (source, web) = Make();
        web.Search = """{"errors":[{"message":"field 'search' not found"}]}""";

        var problem = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            source.LookupAsync(Item("The Quiet Pier", "Ada Moss"), [], Settings(), null, CancellationToken.None));

        StringAssert.Contains(problem.Message, "search");
    }
}
