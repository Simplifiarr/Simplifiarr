using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// Hardcover (hardcover.app), a book site with good series details: each
/// book's place in its series and how many books the series has. Needs a
/// personal API token (free, 5,000 lookups a day), made with only the
/// "read:catalog" permission. Looks a book up by its ISBN, else searches.
/// </summary>
public sealed partial class HardcoverSource : BookSource
{
    public HardcoverSource(HttpClient http, string? cacheFolder = null)
        : base(http, cacheFolder ?? Path.Combine(AppPaths.DataDirectory, "hardcover"))
    {
        // Hardcover allows 60 a minute.
        Gap = TimeSpan.FromMilliseconds(1100);
    }

    public const string SourceName = "Hardcover";

    public const string Endpoint = "https://api.hardcover.app/v1/graphql";

    /// <summary>The page that makes a token with only the permission it needs.</summary>
    public const string NewTokenPage = "https://hardcover.app/account/api/keys/new?scope=read:catalog";

    public override string Name => SourceName;

    private const string BookFields =
        """
        id slug title subtitle description release_year cached_tags
        image { url }
        contributions { contribution author { name } }
        book_series { position featured series { name books_count primary_books_count } }
        default_physical_edition { isbn_13 isbn_10 publisher { name } }
        """;

    private string _token = string.Empty;

    public override string? NotReady(SimplifiarrSettings settings) =>
        Token(settings).Length == 0 ? "Add a Hardcover API token (Settings, Connections) to use it." : null;

    /// <summary>The token as Hardcover takes it: without "Bearer " in front, which its page shows with it.</summary>
    public static string Token(SimplifiarrSettings settings)
    {
        var token = settings.HardcoverApiToken?.Trim() ?? string.Empty;

        return token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? token[7..].Trim() : token;
    }

    /// <summary>A book's slug from its page's address (hardcover.app/books/the-slug).</summary>
    public static string? Slug(string? text) =>
        text is not null && SlugInLink().Match(text) is { Success: true } match ? match.Groups[1].Value.ToLowerInvariant() : null;

    [GeneratedRegex(@"hardcover\.app/books/([a-z0-9][a-z0-9-]*)", RegexOptions.IgnoreCase)]
    private static partial Regex SlugInLink();

    public override async Task<MetadataFound?> LookupAsync(MetadataItem item, IReadOnlyList<string> ids, SimplifiarrSettings settings, string? chosenId, CancellationToken cancellationToken)
    {
        _token = Token(settings);

        // A book picked by hand: its page on Hardcover, or an ISBN.
        if (chosenId is not null && Slug(chosenId) is { } slug)
        {
            return await BookAsync("books(where: {slug: {_eq: $slug}}, limit: 1)", "$slug: String!", new JsonObject { ["slug"] = slug }, $"slug-{slug}.json", MetadataMatch.Exact, item, null, cancellationToken);
        }

        if (chosenId is not null && Isbn(chosenId) is null)
        {
            // Another site's page: not this one's to look up.
            return null;
        }

        // Found here before: its slug is among its ids.
        if (chosenId is null && MetadataIds.Get(ids, "hardcover") is { Length: > 0 } known)
        {
            return await BookAsync("books(where: {slug: {_eq: $slug}}, limit: 1)", "$slug: String!", new JsonObject { ["slug"] = known }, $"slug-{known}.json", MetadataMatch.Exact, item, null, cancellationToken);
        }

        var isbn = Isbn(chosenId) ?? Isbn(MetadataIds.Get(ids, "isbn"));

        if (isbn is not null)
        {
            var byIsbn = await IsbnAsync(isbn, item, chosenId is not null, cancellationToken);

            if (byIsbn is not null || chosenId is not null)
            {
                return byIsbn;
            }
        }

        // By name: its title (each way it may be listed) and first author.
        var title = item.Get(MetadataFields.Title).FirstOrDefault() ?? string.Empty;
        var author = item.Get(MetadataFields.Authors).FirstOrDefault();

        foreach (var form in TitleForms(title).Take(3))
        {
            var query = author is null ? form : $"{form} {author}";
            using var search =
                await PostAsync(
                    "query Find($q: String!) { search(query: $q, query_type: \"Book\", per_page: 10, page: 1) { results } }",
                    new JsonObject { ["q"] = query },
                    null,
                    cancellationToken);

            var best =
                Hits(search)
                    .Select(hit => (Hit: hit, Fit: Fit(item, Text(hit, "title"), Texts(hit, "author_names"))))
                    .Where(entry => entry.Fit != MetadataMatch.None)
                    .OrderBy(entry => entry.Fit)
                    .FirstOrDefault();

            if (best.Hit.ValueKind == JsonValueKind.Object && Id(best.Hit) is { } id)
            {
                return await BookAsync("books(where: {id: {_eq: $id}}, limit: 1)", "$id: Int!", new JsonObject { ["id"] = id }, $"book-{id}.json", best.Fit, item, null, cancellationToken);
            }
        }

        return null;
    }

    private async Task<MetadataFound?> IsbnAsync(string isbn, MetadataItem item, bool chosen, CancellationToken cancellationToken)
    {
        using var answer =
            await PostAsync(
                $"query ByIsbn($isbn: String!) {{ editions(where: {{_or: [{{isbn_13: {{_eq: $isbn}}}}, {{isbn_10: {{_eq: $isbn}}}}]}}, limit: 1) {{ isbn_13 isbn_10 publisher {{ name }} book {{ {BookFields} }} }} }}",
                new JsonObject { ["isbn"] = isbn },
                $"isbn-{isbn}.json",
                cancellationToken);

        if (Data(answer, "editions") is not { } editions || editions.GetArrayLength() == 0 ||
            !editions[0].TryGetProperty("book", out var book) || book.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var edition = editions[0];
        var fit = chosen ? MetadataMatch.Exact : IsbnFit(item, Text(book, "title"), Authors(book));

        return fit == MetadataMatch.None ? null : Found(book, MetadataMatch.Exact, edition, isbn);
    }

    private async Task<MetadataFound?> BookAsync(string selection, string variableTypes, JsonObject variables, string cacheName, MetadataMatch match, MetadataItem item, string? isbn, CancellationToken cancellationToken)
    {
        using var answer = await PostAsync($"query Book({variableTypes}) {{ {selection} {{ {BookFields} }} }}", variables, cacheName, cancellationToken);

        return Data(answer, "books") is { } books && books.GetArrayLength() > 0 ? Found(books[0], match, null, isbn) : null;
    }

    /// <summary>A GraphQL request to Hardcover, with the token.</summary>
    private Task<JsonDocument?> PostAsync(string query, JsonObject variables, string? cacheName, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["query"] = query, ["variables"] = variables }.ToJsonString();

        return SendAsync(
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                request.Headers.TryAddWithoutValidation("authorization", $"Bearer {_token}");

                return request;
            },
            cacheName,
            cancellationToken);
    }

    protected override string? Refused(HttpStatusCode status, string body) =>
        status switch
        {
            HttpStatusCode.Unauthorized => "Hardcover didn't take the API token: it may have expired. Make a new one (Settings, Connections).",
            HttpStatusCode.Forbidden when body.Contains("insufficient_scope", StringComparison.Ordinal) =>
                "Hardcover's API token lacks the \"read:catalog\" permission. Make a new one with it (Settings, Connections).",
            _ => null
        };

    /// <summary>The answer's data for one query, or null; a GraphQL error is said as a problem.</summary>
    private JsonElement? Data(JsonDocument? answer, string field)
    {
        if (answer is null)
        {
            return null;
        }

        if (answer.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0 &&
            !(answer.RootElement.TryGetProperty("data", out var any) && any.ValueKind == JsonValueKind.Object))
        {
            var message = errors[0].ValueKind == JsonValueKind.Object ? Text(errors[0], "message") : errors[0].ToString();

            throw new InvalidOperationException($"Hardcover couldn't answer: {message}");
        }

        return answer.RootElement.TryGetProperty("data", out var data) &&
               data.ValueKind == JsonValueKind.Object &&
               data.TryGetProperty(field, out var value) &&
               value.ValueKind == JsonValueKind.Array
            ? value
            : null;
    }

    /// <summary>The books a search found (Typesense's hits' documents).</summary>
    private IEnumerable<JsonElement> Hits(JsonDocument? search)
    {
        if (search is null ||
            !search.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("search", out var found) || found.ValueKind != JsonValueKind.Object ||
            !found.TryGetProperty("results", out var results))
        {
            _ = Data(search, "search");

            return [];
        }

        // "results" is JSON; sometimes as a string of it.
        if (results.ValueKind == JsonValueKind.String)
        {
            try
            {
                results = JsonDocument.Parse(results.GetString()!).RootElement.Clone();
            }
            catch (JsonException)
            {
                return [];
            }
        }

        return results.ValueKind == JsonValueKind.Object && results.TryGetProperty("hits", out var hits) && hits.ValueKind == JsonValueKind.Array
            ? hits.EnumerateArray()
                .Select(hit => hit.TryGetProperty("document", out var document) ? document : default)
                .Where(document => document.ValueKind == JsonValueKind.Object)
                .ToList()
            : [];
    }

    private static int? Id(JsonElement element) =>
        element.TryGetProperty("id", out var id)
            ? id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var number) ? number
            : id.ValueKind == JsonValueKind.String && int.TryParse(id.GetString(), out var parsed) ? parsed
            : null
            : null;

    /// <summary>Its authors (a contribution with no role named is an author's).</summary>
    private static List<string> Authors(JsonElement book) =>
        book.TryGetProperty("contributions", out var contributions) && contributions.ValueKind == JsonValueKind.Array
            ? contributions.EnumerateArray()
                .Where(contribution => contribution.TryGetProperty("contribution", out var role) && (role.ValueKind == JsonValueKind.Null || role.GetString() is null or "" or "Author"))
                .Select(contribution => contribution.TryGetProperty("author", out var author) && author.ValueKind == JsonValueKind.Object ? Text(author, "name") : string.Empty)
                .Where(name => name.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
            : [];

    /// <summary>Its series (the featured one first), its place in it, and how many books it has.</summary>
    public static (string Name, double? Position, int? Count)? Series(JsonElement book)
    {
        if (!book.TryGetProperty("book_series", out var entries) || entries.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var entry =
            entries.EnumerateArray()
                .Where(candidate => candidate.TryGetProperty("series", out var series) && series.ValueKind == JsonValueKind.Object && Text(series, "name").Length > 0)
                .OrderByDescending(candidate => candidate.TryGetProperty("featured", out var featured) && featured.ValueKind == JsonValueKind.True)
                .FirstOrDefault();

        if (entry.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var named = entry.GetProperty("series");
        double? position = entry.TryGetProperty("position", out var place) && place.ValueKind == JsonValueKind.Number ? place.GetDouble() : null;
        int? count =
            named.TryGetProperty("primary_books_count", out var primary) && primary.ValueKind == JsonValueKind.Number && primary.GetInt32() > 0 ? primary.GetInt32()
            : named.TryGetProperty("books_count", out var all) && all.ValueKind == JsonValueKind.Number && all.GetInt32() > 0 ? all.GetInt32()
            : null;

        return (Text(named, "name"), position, count);
    }

    /// <summary>Its genres, from Hardcover's tags (its "Genre" ones).</summary>
    private static List<string> Genres(JsonElement book)
    {
        if (!book.TryGetProperty("cached_tags", out var tags) || tags.ValueKind != JsonValueKind.Object ||
            !tags.TryGetProperty("Genre", out var genres) || genres.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return genres.EnumerateArray()
            .Select(genre => genre.ValueKind == JsonValueKind.Object ? Text(genre, "tag") : genre.ValueKind == JsonValueKind.String ? genre.GetString() ?? string.Empty : string.Empty)
            .Where(genre => genre.Length > 0)
            .ToList();
    }

    private MetadataFound Found(JsonElement book, MetadataMatch match, JsonElement? edition, string? isbn)
    {
        var title = Text(book, "title");
        var authors = Authors(book);
        var year = book.TryGetProperty("release_year", out var released) && released.ValueKind == JsonValueKind.Number ? released.GetInt32().ToString(CultureInfo.InvariantCulture) : null;
        var slug = Text(book, "slug");
        var physical = book.TryGetProperty("default_physical_edition", out var defaultEdition) && defaultEdition.ValueKind == JsonValueKind.Object ? defaultEdition : (JsonElement?)null;
        var series = Series(book);
        var values = new Dictionary<string, List<string>>();

        string? PublisherOf(JsonElement? of) =>
            of is { } element && element.TryGetProperty("publisher", out var publisher) && publisher.ValueKind == JsonValueKind.Object ? Text(publisher, "name") : null;

        string? IsbnOf(JsonElement? of) =>
            of is { } element ? Text(element, "isbn_13") is { Length: 13 } thirteen ? thirteen : Text(element, "isbn_10") is { Length: 10 } ten ? ten : null : null;

        Put(values, MetadataFields.Title, [title]);
        Put(values, MetadataFields.Authors, authors);
        Put(values, MetadataFields.Plot, [Text(book, "description")]);
        Put(values, MetadataFields.Genres, BookGenres.From(Genres(book), keepOthers: true));
        Put(values, MetadataFields.Year, [year]);
        Put(values, MetadataFields.Publisher, [PublisherOf(edition) ?? PublisherOf(physical)]);
        Put(values, MetadataFields.BookSeries, [series is { } named ? BookSeriesText.Field(named.Name, named.Position) : null]);
        Put(values, MetadataFields.Ids, [slug.Length > 0 ? MetadataIds.Make("hardcover", slug) : null, (isbn ?? IsbnOf(edition) ?? IsbnOf(physical)) is { } known ? MetadataIds.Make("isbn", known) : null]);
        Put(values, MetadataFields.Poster, [book.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.Object ? Text(image, "url") : null]);

        // Its place in its series, as the card says it: "Pier Tales, 2 of 6".
        var place =
            series is { Position: { } position } inSeries
                ? $" · {inSeries.Name}, {position.ToString("0.##", CultureInfo.InvariantCulture)}{(inSeries.Count is { } count ? $" of {count}" : string.Empty)}"
                : string.Empty;

        return new MetadataFound
        {
            Source = Name,
            Match = match,
            FoundAs = FoundAs(title, authors, year) + place,
            Link = slug.Length > 0 ? $"https://hardcover.app/books/{slug}" : "https://hardcover.app",
            Values = values
        };
    }
}
