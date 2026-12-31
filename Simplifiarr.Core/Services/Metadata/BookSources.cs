using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>What a book source works with: asking politely, keeping answers, judging a match.</summary>
public abstract partial class BookSource : IMetadataSource
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);

    private readonly HttpClient _http;
    private readonly string? _cacheFolder;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime _lastUtc = DateTime.MinValue;

    // After it says "too many requests", it's left alone for a while.
    private DateTime _restUntilUtc = DateTime.MinValue;

    /// <summary>How long it's left alone after saying "too many requests".</summary>
    public TimeSpan Rest { get; set; } = TimeSpan.FromMinutes(15);

    protected BookSource(HttpClient http, string? cacheFolder)
    {
        _http = http;
        _cacheFolder = cacheFolder;
    }

    public abstract string Name { get; }

    public MetadataKind Kind => MetadataKind.Books;

    public bool IsMatcher => true;

    public IReadOnlyCollection<string> Provides { get; } = MetadataFields.Book.Select(field => field.Key).ToList();

    public virtual string? NotReady(SimplifiarrSettings settings) => null;

    /// <summary>The least time between two requests to it.</summary>
    public TimeSpan Gap { get; set; } = TimeSpan.FromMilliseconds(500);

    public abstract Task<MetadataFound?> LookupAsync(MetadataItem item, IReadOnlyList<string> ids, SimplifiarrSettings settings, string? chosenId, CancellationToken cancellationToken);

    /// <summary>A JSON answer, kept for a month when <paramref name="cacheName"/> is given; null when there is none.</summary>
    protected Task<JsonDocument?> GetAsync(string url, string? cacheName, CancellationToken cancellationToken) =>
        SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), cacheName, cancellationToken);

    /// <summary>
    /// What it refused a request for, as a message to show (a key it won't
    /// take); null to say only that it answered with an error.
    /// </summary>
    protected virtual string? Refused(HttpStatusCode status, string body) => null;

    /// <summary>The JSON answer to a request, kept for a month when <paramref name="cacheName"/> is given; null when there is none.</summary>
    protected async Task<JsonDocument?> SendAsync(Func<HttpRequestMessage> makeRequest, string? cacheName, CancellationToken cancellationToken)
    {
        var cached = cacheName is not null && _cacheFolder is not null ? Path.Combine(_cacheFolder, cacheName) : null;

        if (cached is not null && File.Exists(cached) && DateTime.UtcNow - File.GetLastWriteTimeUtc(cached) < KeepFor && FreshLookups.Allows(File.GetLastWriteTimeUtc(cached)))
        {
            try
            {
                return JsonDocument.Parse(await File.ReadAllTextAsync(cached, cancellationToken));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                // Asked again below.
            }
        }

        // Resting: it's as if it hasn't got the book, and the other source is used.
        if (_restUntilUtc > DateTime.UtcNow)
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken);

        try
        {
            var wait = _lastUtc + Gap - DateTime.UtcNow;

            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, cancellationToken);
            }

            _lastUtc = DateTime.UtcNow;

            using var request = makeRequest();
            request.Headers.UserAgent.ParseAdd($"Simplifiarr ( https://github.com/{UpdateService.Repository} )");

            using var response = await _http.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                _restUntilUtc = DateTime.UtcNow + Rest;
                AppLog.Warn($"{Name} said there were too many requests; it's left out for {Rest.TotalMinutes:0} minutes.");

                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);

                throw new InvalidOperationException(Refused(response.StatusCode, body) ?? $"{Name} answered with an error ({(int)response.StatusCode}). Check again later.");
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            var document = JsonDocument.Parse(text);

            if (cached is not null)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
                    await File.WriteAllTextAsync(cached, text, cancellationToken);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    AppLog.Warn($"Couldn't keep {Name}'s answer: {exception.Message}");
                }
            }

            return document;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException ||
                                          exception is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Couldn't reach {Name}: {exception.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// How well a found book fits: the same title and an author in common
    /// is sure; the same title alone isn't; anything else isn't it.
    /// </summary>
    public static MetadataMatch Fit(MetadataItem item, string title, IReadOnlyList<string> authors)
    {
        var ours = item.Get(MetadataFields.Title).FirstOrDefault() ?? string.Empty;
        var sameAuthor = SameAuthor(item, authors);

        if (SameTitle(ours, title))
        {
            return sameAuthor ? MetadataMatch.Exact : MetadataMatch.Unsure;
        }

        // By the same author, a title that's ours with more after it (a
        // subtitle without its colon, or the end cut off the way a file
        // name cuts it: "The Way of the Ap") is likely it, but worth a look.
        return sameAuthor && TitleForms(ours).Any(form => TitleForms(title).Any(theirs => StartsTheOther(form, theirs)))
            ? MetadataMatch.Unsure
            : MetadataMatch.None;
    }

    /// <summary>
    /// How well a book found by its ISBN fits: its ISBN says which book it
    /// is, so its author agreeing (or its title, even cut short or spelled
    /// differently) is enough; a different author and title isn't it.
    /// </summary>
    public static MetadataMatch IsbnFit(MetadataItem item, string title, IReadOnlyList<string> authors)
    {
        var ours = item.Get(MetadataFields.Title).FirstOrDefault() ?? string.Empty;

        if (ours.Length == 0 || SameAuthor(item, authors) || SameTitle(ours, title) ||
            TitleForms(ours).Any(form => TitleForms(title).Any(theirs => StartsTheOther(form, theirs))))
        {
            return MetadataMatch.Exact;
        }

        return MetadataMatch.None;
    }

    /// <summary>An author in common. A site's "A Name,B Name" is two people.</summary>
    public static bool SameAuthor(MetadataItem item, IReadOnlyList<string> authors)
    {
        var ourAuthors = item.Get(MetadataFields.Authors);
        var theirAuthors =
            authors.SelectMany(author =>
                    author.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) is { Length: > 1 } parts && parts.All(part => part.Contains(' '))
                        ? parts
                        : [author])
                .ToList();

        return ourAuthors.Count > 0 && ourAuthors.Any(author => theirAuthors.Any(their => SamePerson(author, their)));
    }

    /// <summary>
    /// One title's words are the first words of the other's, two words or
    /// more: "Fitness for Geeks" and "Fitness For Geeks Real Science...".
    /// </summary>
    public static bool StartsTheOther(string one, string other)
    {
        var a = Words(one);
        var b = Words(other);
        var (shorter, longer) = a.Count <= b.Count ? (a, b) : (b, a);

        if (shorter.Count < 2 || shorter.Count > longer.Count)
        {
            return false;
        }

        // The same words, the last maybe cut short ("Showdo" of "Showdown").
        var last = shorter.Count - 1;

        return shorter.Take(last).SequenceEqual(longer.Take(last)) &&
               (shorter[last] == longer[last] ? shorter.Count < longer.Count : shorter[last].Length >= 2 && longer[last].StartsWith(shorter[last], StringComparison.Ordinal));

        static List<string> Words(string title) =>
            Regex.Split(Brackets().Replace(title, string.Empty), @"[\s\-:;,./]+")
                .Select(MusicAnalyzer.Key)
                .Where(word => word.Length > 0)
                .SkipWhile(word => word is "the" or "a" or "an")
                .ToList();
    }

    /// <summary>
    /// One book's whole title is the other's, or one of the shorter ways
    /// the other is written: "Pier: A Novel" is "Pier", "Harbour: Pier" is
    /// "Pier", "Harbour - 03 - Pier" is "Pier". Two books that only share
    /// a series ("Harbour: Pier", "Harbour: Gulls") aren't one.
    /// </summary>
    public static bool SameTitle(string one, string other)
    {
        var a = MusicAnalyzer.Key(Brackets().Replace(one, string.Empty));
        var b = MusicAnalyzer.Key(Brackets().Replace(other, string.Empty));

        return a.Length > 0 && b.Length > 0 &&
               (a == b ||
                TitleForms(one).Any(form => MusicAnalyzer.Key(form) == b) ||
                TitleForms(other).Any(form => MusicAnalyzer.Key(form) == a) ||
                Tails(one).Intersect(Tails(other)).Any());
    }

    /// <summary>
    /// A title without a series in front, each way it can be written:
    /// "Series - 031 - Title" and "Series Name - Title" share "Title".
    /// What's before a colon isn't one: that's a series both may share.
    /// </summary>
    private static IEnumerable<string> Tails(string title)
    {
        var whole = Brackets().Replace(title, string.Empty).Trim();
        var tails = new List<string>();

        if (whole.Contains(" - ", StringComparison.Ordinal))
        {
            tails.Add(whole[(whole.LastIndexOf(" - ", StringComparison.Ordinal) + 3)..]);
        }

        if (whole.Contains(':'))
        {
            tails.Add(whole[(whole.LastIndexOf(':') + 1)..]);
        }

        return tails.Select(MusicAnalyzer.Key).Where(key => key.Length > 2);
    }

    /// <summary>
    /// The ways a title may be listed, most whole first: without brackets,
    /// without its subtitle, without a series in front ("Series: Title",
    /// "Series - 03 - Title").
    /// </summary>
    public static List<string> TitleForms(string title)
    {
        var whole = Brackets().Replace(title, string.Empty).Trim();
        var forms = new List<string> { whole };

        // A series in front first ("Series: Title" is listed as "Title"), then without a subtitle.
        if (whole.Contains(':'))
        {
            forms.Add(whole[(whole.IndexOf(':') + 1)..]);
            forms.Add(whole[(whole.LastIndexOf(':') + 1)..]);
        }

        if (whole.Contains(" - ", StringComparison.Ordinal))
        {
            forms.Add(whole[(whole.LastIndexOf(" - ", StringComparison.Ordinal) + 3)..]);
        }

        if (whole.Contains(':'))
        {
            forms.Add(whole[..whole.IndexOf(':')]);
        }

        // Without its edition: "Sewing Basics, 3rd Edition" is listed as "Sewing Basics".
        forms.AddRange(forms.Select(form => Edition().Replace(form, string.Empty)).ToList());


        var distinct = forms
            .Select(form => form.Trim())
            .Where(form => MusicAnalyzer.Key(form).Length > 2)
            .DistinctBy(MusicAnalyzer.Key)
            .ToList();

        // Without "The" in front, as a search of its own: "The Guide to Piers"
        // is often listed as "Guide to Piers", which a site's title search
        // doesn't find by the first.
        var bare = distinct.Select(form => Article().Replace(form, string.Empty)).Where(form => !distinct.Contains(form) && MusicAnalyzer.Key(form).Length > 2).ToList();

        return [.. distinct.Take(1), .. bare.Take(1), .. distinct.Skip(1), .. bare.Skip(1)];
    }

    /// <summary>"J. R. Tide", "J.R. Tide" and "Tide, J. R." are one person.</summary>
    public static bool SamePerson(string one, string other)
    {
        static string Plain(string name)
        {
            var parts = name.Split(',', 2, StringSplitOptions.TrimEntries);
            var ordered = parts.Length == 2 ? $"{parts[1]} {parts[0]}" : name;

            return MusicAnalyzer.Key(ordered);
        }

        var a = Plain(one);
        var b = Plain(other);

        return a.Length > 0 && (a == b || a.EndsWith(b, StringComparison.Ordinal) || b.EndsWith(a, StringComparison.Ordinal)) && Surname(one) == Surname(other);

        static string Surname(string name) =>
            MusicAnalyzer.Key(name.Contains(',') ? name.Split(',')[0] : name.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? name);
    }

    /// <summary>An ISBN's digits (and an X), when it is one: ten or thirteen of them.</summary>
    public static string? Isbn(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var digits = new string(text.Where(character => char.IsAsciiDigit(character) || character is 'X' or 'x').ToArray()).ToUpperInvariant();

        return digits.Length is 10 or 13 && !text.Contains("OL", StringComparison.Ordinal) ? digits : null;
    }

    protected static string FoundAs(string title, IReadOnlyList<string> authors, string? year) =>
        $"{title}{(authors.Count > 0 ? $" by {string.Join(", ", authors)}" : null)}{(year is null ? null : $" ({year})")}";

    protected static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() ?? string.Empty : string.Empty;

    protected static List<string> Texts(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(entry => entry.ValueKind == JsonValueKind.String).Select(entry => entry.GetString()!.Trim()).Where(text => text.Length > 0).ToList()
            : [];

    protected static void Put(Dictionary<string, List<string>> values, string field, IEnumerable<string?> found)
    {
        var list = found.OfType<string>().Select(value => value.Trim()).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (list.Count > 0)
        {
            values[field] = list;
        }
    }

    [GeneratedRegex(@"[\s,:\-]*\b(?:\d+(?:st|nd|rd|th)|first|second|third|fourth|fifth|sixth|revised|updated|new|expanded)\s+edition\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex Edition();

    [GeneratedRegex(@"^(?:the|a|an)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex Article();

    [GeneratedRegex(@"\s*[\(\[][^\)\]]*[\)\]]")]
    private static partial Regex Brackets();
}

/// <summary>
/// Google Books (free, no key): publishers' descriptions, an edition's
/// ISBN and publisher, and broad categories.
/// </summary>
public sealed class GoogleBooksSource(HttpClient http, string? cacheFolder = null) : BookSource(http, cacheFolder ?? Path.Combine(AppPaths.DataDirectory, "googlebooks"))
{
    public const string SourceName = "Google Books";

    private const string Api = "https://www.googleapis.com/books/v1/volumes";

    public override string Name => SourceName;

    public override async Task<MetadataFound?> LookupAsync(MetadataItem item, IReadOnlyList<string> ids, SimplifiarrSettings settings, string? chosenId, CancellationToken cancellationToken)
    {
        // A volume picked by hand: its id, or its page's address.
        if (chosenId is not null && Isbn(chosenId) is null && VolumeId(chosenId) is { } chosen)
        {
            using var volume = await GetAsync($"{Api}/{Uri.EscapeDataString(chosen)}?x=1{Key(settings)}", $"volume-{chosen}.json", cancellationToken);

            return volume is null ? null : Found(volume.RootElement, MetadataMatch.Exact);
        }

        // Picked by hand, but another site's (an Open Library link): not this one's to look up.
        if (chosenId is not null && Isbn(chosenId) is null)
        {
            return null;
        }

        var isbn = Isbn(chosenId) ?? Isbn(MetadataIds.Get(ids, "isbn"));
        var title = item.Get(MetadataFields.Title).FirstOrDefault() ?? string.Empty;
        var author = item.Get(MetadataFields.Authors).FirstOrDefault();

        // By ISBN first; then by name, each way the title may be listed.
        var queries = new List<(string Query, bool ById)>();

        if (isbn is not null)
        {
            queries.Add(($"isbn:{isbn}", true));
        }

        if (chosenId is null)
        {
            queries.AddRange(
                TitleForms(title).Take(4).Select(form =>
                    ($"intitle:\"{form.Replace("\"", string.Empty)}\"" + (author is null ? string.Empty : $"+inauthor:\"{author.Replace("\"", string.Empty)}\""), false)));
        }

        foreach (var (query, byId) in queries)
        {
            using var search = await GetAsync($"{Api}?q={Uri.EscapeDataString(query).Replace("%2B", "+")}&maxResults=10&printType=books{Key(settings)}", null, cancellationToken);

            if (search is null || !search.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            // By ISBN it's that book (if the title agrees); by name, the best fit.
            var best =
                items.EnumerateArray()
                    .Select(volume => (
                        Volume: volume,
                        Fit: chosenId is not null
                            ? MetadataMatch.Exact
                            : byId && title.Length == 0
                                ? MetadataMatch.Unsure
                                : byId
                                    ? IsbnFit(item, Text(Info(volume), "title"), Texts(Info(volume), "authors"))
                                    : Fit(item, Text(Info(volume), "title"), Texts(Info(volume), "authors"))))
                    .Where(entry => entry.Fit != MetadataMatch.None)
                    .OrderBy(entry => entry.Fit)
                    .ThenByDescending(entry => Text(Info(entry.Volume), "description").Length)
                    .FirstOrDefault();

            if (best.Volume.ValueKind != JsonValueKind.Undefined)
            {
                return Found(best.Volume, byId ? MetadataMatch.Exact : best.Fit);
            }
        }

        return null;
    }

    private static string Key(SimplifiarrSettings settings) =>
        string.IsNullOrWhiteSpace(settings.GoogleBooksApiKey) ? string.Empty : $"&key={Uri.EscapeDataString(settings.GoogleBooksApiKey.Trim())}";

    private MetadataFound Found(JsonElement volume, MetadataMatch match)
    {
        var info = Info(volume);
        var id = Text(volume, "id");
        var authors = Texts(info, "authors");
        var year = Text(info, "publishedDate") is { Length: >= 4 } date && int.TryParse(date[..4], out _) ? date[..4] : null;
        var values = new Dictionary<string, List<string>>();

        var isbns =
            info.TryGetProperty("industryIdentifiers", out var identifiers) && identifiers.ValueKind == JsonValueKind.Array
                ? identifiers.EnumerateArray().ToDictionary(entry => Text(entry, "type"), entry => Text(entry, "identifier"))
                : [];

        Put(values, MetadataFields.Title, [Text(info, "title")]);
        Put(values, MetadataFields.Authors, authors);
        Put(values, MetadataFields.Plot, [Text(info, "description")]);
        Put(values, MetadataFields.Genres, BookGenres.From(Texts(info, "categories"), keepOthers: true));
        Put(values, MetadataFields.Year, [year]);
        Put(values, MetadataFields.Publisher, [Text(info, "publisher")]);
        Put(values, MetadataFields.BookSeries, [BookSeriesText.FromTitle(Text(info, "title")) is { } series ? BookSeriesText.Field(series.Name, series.Index) : null]);
        Put(
            values,
            MetadataFields.Ids,
            [
                isbns.GetValueOrDefault("ISBN_13") is { Length: 13 } isbn13 ? MetadataIds.Make("isbn", isbn13) : isbns.GetValueOrDefault("ISBN_10") is { Length: 10 } isbn10 ? MetadataIds.Make("isbn", isbn10) : null,
                id.Length > 0 ? MetadataIds.Make("google", id) : null
            ]);
        Put(values, MetadataFields.Poster, [Cover(info)]);

        return new MetadataFound
        {
            Source = Name,
            Match = match,
            FoundAs = FoundAs(Text(info, "title"), authors, year),
            Link = Text(info, "infoLink") is { Length: > 0 } link ? link : $"https://books.google.com/books?id={id}",
            Values = values
        };
    }

    private static JsonElement Info(JsonElement volume) =>
        volume.TryGetProperty("volumeInfo", out var info) ? info : default;

    // Its covers are small by default; the largest size it has is asked for.
    private static string? Cover(JsonElement info) =>
        info.TryGetProperty("imageLinks", out var links) && (Text(links, "extraLarge") is { Length: > 0 } large ? large : Text(links, "thumbnail")) is { Length: > 0 } url
            ? url.Replace("http://", "https://").Replace("&edge=curl", string.Empty) + "&fife=w1200"
            : null;

    /// <summary>A volume's id, bare or from its page's address (books.google.com/books?id=...).</summary>
    public static string? VolumeId(string text)
    {
        var match = Regex.Match(text, @"[?&]id=([\w-]{8,})");

        return match.Success
            ? match.Groups[1].Value
            : Regex.IsMatch(text.Trim(), @"^[\w-]{12}$") && OpenLibrarySource.WorkId(text) is null ? text.Trim() : null;
    }
}

/// <summary>
/// Open Library (free, no key): works and their descriptions and
/// subjects, editions by ISBN, and large covers.
/// </summary>
public sealed class OpenLibrarySource(HttpClient http, string? cacheFolder = null) : BookSource(http, cacheFolder ?? Path.Combine(AppPaths.DataDirectory, "openlibrary"))
{
    public const string SourceName = "Open Library";

    private const string Site = "https://openlibrary.org";

    private const string Fields = "key,title,author_name,first_publish_year,publisher,subject,cover_i";

    public override string Name => SourceName;

    public override async Task<MetadataFound?> LookupAsync(MetadataItem item, IReadOnlyList<string> ids, SimplifiarrSettings settings, string? chosenId, CancellationToken cancellationToken)
    {
        // Picked by hand, but another site's (a Google Books link): not this one's to look up.
        if (chosenId is not null && Isbn(chosenId) is null && WorkId(chosenId) is null)
        {
            return null;
        }

        var isbn = Isbn(chosenId) ?? Isbn(MetadataIds.Get(ids, "isbn"));
        var work = WorkId(chosenId) ?? WorkId(MetadataIds.Get(ids, "openlibrary"));
        var title = item.Get(MetadataFields.Title).FirstOrDefault() ?? string.Empty;
        var author = item.Get(MetadataFields.Authors).FirstOrDefault();

        // A work picked by hand (or already known) is searched by its id; then by ISBN; then by name, each way the title may be listed.
        var queries = new List<(string Query, bool ById)>();

        if (work is not null && (chosenId is not null || isbn is null))
        {
            queries.Add(($"q=key:%2Fworks%2F{work}", true));
        }

        if (isbn is not null)
        {
            queries.Add(($"isbn={isbn}", true));
        }

        if (chosenId is null)
        {
            var forms = TitleForms(title).Take(4).ToList();

            queries.AddRange(
                forms.Select(form =>
                    ($"title={Uri.EscapeDataString(form)}" + (author is null ? string.Empty : $"&author={Uri.EscapeDataString(author)}"), false)));

            // Not found that way: any of its words, and the author's surname,
            // which finds titles listed a little differently ("The Guide" as
            // "Guide") and authors written another way; then the title alone.
            if (author is not null)
            {
                var surname = author.Contains(',') ? author.Split(',')[0] : author.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? author;

                queries.AddRange(forms.Take(2).Select(form => ($"q={Uri.EscapeDataString($"{form} {surname}")}", false)));
                queries.Add(($"title={Uri.EscapeDataString(forms.FirstOrDefault() ?? title)}", false));
            }
        }

        JsonDocument? search = null;
        (JsonElement Doc, MetadataMatch Fit) best = default;
        var byId = false;

        try
        {
            foreach (var (query, isId) in queries)
            {
                search?.Dispose();
                search = await GetAsync($"{Site}/search.json?{query}&fields={Fields}&limit=10", null, cancellationToken);

                if (search is null || !search.RootElement.TryGetProperty("docs", out var docs) || docs.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                best =
                    docs.EnumerateArray()
                        .Select(doc => (Doc: doc, Fit: chosenId is not null || isId && title.Length == 0
                            ? MetadataMatch.Unsure
                            : isId
                                ? IsbnFit(item, Text(doc, "title"), Texts(doc, "author_name"))
                                : Fit(item, Text(doc, "title"), Texts(doc, "author_name"))))
                        .Where(entry => entry.Fit != MetadataMatch.None)
                        .OrderBy(entry => entry.Fit)
                        .FirstOrDefault();

                if (best.Doc.ValueKind != JsonValueKind.Undefined)
                {
                    byId = isId;
                    break;
                }
            }

            if (best.Doc.ValueKind == JsonValueKind.Undefined)
            {
                return null;
            }

            return await FoundAsync(best.Doc, byId ? MetadataMatch.Exact : best.Fit, isbn, cancellationToken);
        }
        finally
        {
            search?.Dispose();
        }
    }

    private async Task<MetadataFound> FoundAsync(JsonElement doc, MetadataMatch match, string? isbn, CancellationToken cancellationToken)
    {
        var key = Text(doc, "key");
        var workId = WorkId(key);
        var authors = Texts(doc, "author_name").Take(3).ToList();
        var year = doc.TryGetProperty("first_publish_year", out var first) && first.ValueKind == JsonValueKind.Number ? first.GetInt32().ToString() : null;

        // The work: its description, and its subjects when the search had none.
        using var workJson = workId is null ? null : await GetAsync($"{Site}/works/{workId}.json", $"work-{workId}.json", cancellationToken);

        // An edition by its ISBN has the publisher of that edition (the search lists every edition's).
        using var edition = isbn is null ? null : await GetAsync($"{Site}/isbn/{isbn}.json", $"isbn-{isbn}.json", cancellationToken);

        var values = new Dictionary<string, List<string>>();
        var subjects = Texts(doc, "subject");

        if (subjects.Count == 0 && workJson is not null)
        {
            subjects = Texts(workJson.RootElement, "subjects");
        }

        Put(values, MetadataFields.Title, [Text(doc, "title")]);
        Put(values, MetadataFields.Authors, authors);
        Put(values, MetadataFields.Plot, [workJson is null ? null : Description(workJson.RootElement)]);
        Put(values, MetadataFields.Genres, BookGenres.From(subjects, keepOthers: false));
        Put(values, MetadataFields.Year, [year]);
        Put(values, MetadataFields.Publisher, [edition is null ? null : Texts(edition.RootElement, "publishers").FirstOrDefault()]);

        // The series the edition lists ("Pier Tales, Book 2"), else the one its title names.
        var listed = edition is null ? null : Texts(edition.RootElement, "series").Select(BookSeriesText.FromListing).FirstOrDefault(series => series is not null);
        var titled = BookSeriesText.FromTitle(Text(doc, "title"));
        var series = listed is { Index: not null } || titled is null ? listed : (titled.Value.Name, titled.Value.Index);
        Put(values, MetadataFields.BookSeries, [series is { } named ? BookSeriesText.Field(named.Name, named.Index) : null]);
        Put(values, MetadataFields.Ids, [workId is null ? null : MetadataIds.Make("openlibrary", workId), isbn is null ? null : MetadataIds.Make("isbn", isbn)]);
        Put(values, MetadataFields.Poster, [doc.TryGetProperty("cover_i", out var cover) && cover.ValueKind == JsonValueKind.Number && cover.GetInt64() > 0 ? $"https://covers.openlibrary.org/b/id/{cover.GetInt64()}-L.jpg" : null]);

        return new MetadataFound
        {
            Source = Name,
            Match = match,
            FoundAs = FoundAs(Text(doc, "title"), authors, year),
            Link = $"{Site}{key}",
            Values = values
        };
    }

    /// <summary>A work's description: plain text or { "value": ... }, without the "Also contained in" lists editors add.</summary>
    public static string? Description(JsonElement work)
    {
        if (!work.TryGetProperty("description", out var description))
        {
            return null;
        }

        var text = description.ValueKind == JsonValueKind.String ? description.GetString() : Text(description, "value");

        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        foreach (var cut in new[] { "\n----------", "\r\n----------", "([source]", "(source:" })
        {
            var at = text.IndexOf(cut, StringComparison.OrdinalIgnoreCase);

            if (at > 0)
            {
                text = text[..at];
            }
        }

        return text.Trim();
    }

    /// <summary>"OL123W" from its id, its key ("/works/OL123W") or its page's address.</summary>
    public static string? WorkId(string? text) =>
        text is null ? null : Regex.Match(text, @"OL\d+W") is { Success: true } match ? match.Value : null;
}

/// <summary>
/// Genres from what the sites say about a book: Open Library's subjects
/// mix genres with what happens in it ("Dragons", "Thrushes"), and Google
/// Books' categories are paths ("Fiction / Fantasy / Epic"). Only real
/// genres are kept, named one way.
/// </summary>
public static class BookGenres
{
    // The genre, the words that say it, and words that mean it's another one.
    private static readonly (string Genre, string[] Words, string[] Not)[] Known =
    [
        ("Science fiction", ["science fiction", "sci-fi", "space opera"], []),
        ("Fantasy", ["fantasy"], []),
        ("Dystopian", ["dystopia"], []),
        ("Mystery", ["mystery", "mysteries", "detective"], []),
        ("Thriller", ["thriller", "suspense"], []),
        ("Crime", ["crime"], ["true crime"]),
        ("True crime", ["true crime"], []),
        ("Horror", ["horror"], []),
        ("Paranormal", ["paranormal", "supernatural", "vampires", "ghost stories"], []),
        ("Romance", ["romance", "love stories"], []),
        ("Historical fiction", ["historical fiction"], []),
        ("Literary fiction", ["literary fiction", "literary"], []),
        ("Young adult", ["young adult"], []),
        ("Children's", ["juvenile", "children's", "childrens"], []),
        ("Adventure", ["adventure"], []),
        ("Humor", ["humor", "humour", "humorous"], []),
        ("War", ["war stories", "military fiction"], []),
        ("Western", ["western stories", "westerns"], []),
        ("Short stories", ["short stories"], []),
        ("Poetry", ["poetry"], []),
        ("Drama", ["drama", "plays"], []),
        ("Classics", ["classics", "classic literature"], []),
        ("Mythology", ["mythology", "myths"], []),
        ("Graphic novels", ["graphic novels", "comics"], []),
        ("Biography", ["biography", "autobiography"], []),
        ("Memoir", ["memoir"], []),
        ("History", ["history"], ["fiction"]),
        ("Philosophy", ["philosophy"], []),
        ("Psychology", ["psychology"], []),
        ("Religion", ["religion", "christian", "spirituality", "theology"], []),
        ("Science", ["science"], ["fiction"]),
        ("Self-help", ["self-help", "self help", "personal development"], []),
        ("Business", ["business", "economics", "finance"], []),
        ("Politics", ["politics", "political science"], []),
        ("Health", ["health", "fitness"], []),
        ("Cooking", ["cooking", "cookery"], []),
        ("Travel", ["travel"], []),
        ("Art", ["art"], ["martial art", "state of the art"]),
        ("Music", ["music"], []),
        ("Sports", ["sports"], []),
        ("Fiction", ["fiction"], [])
    ];

    /// <summary>
    /// The genres these name, in the order they first come, at most four;
    /// "Fiction" only when nothing more exact was found.
    /// <paramref name="keepOthers"/>: keep a short category that names
    /// none (a store's categories are genres even when not on the list).
    /// </summary>
    public static List<string> From(IEnumerable<string> said, bool keepOthers)
    {
        var genres = new List<string>();

        foreach (var text in said.SelectMany(entry => keepOthers ? entry.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : [entry]))
        {
            var lower = text.ToLowerInvariant();

            if (lower.Contains(':') || lower.Contains('='))
            {
                continue;
            }

            var named =
                Known.Where(known => known.Words.Any(word => Regex.IsMatch(lower, $@"\b{Regex.Escape(word)}\b")) && !known.Not.Any(lower.Contains))
                    .Select(known => known.Genre)
                    .ToList();

            if (named.Count == 0 && keepOthers && text.Length <= 30 && !text.Equals("General", StringComparison.OrdinalIgnoreCase))
            {
                named.Add(text);
            }

            genres.AddRange(named.Where(genre => !genres.Contains(genre, StringComparer.OrdinalIgnoreCase)));
        }

        if (genres.Count > 1)
        {
            genres.Remove("Fiction");
        }

        return genres.Take(4).ToList();
    }
}
