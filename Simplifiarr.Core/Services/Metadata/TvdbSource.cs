using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// TheTVDB (API v4), the TV source Sonarr and Jellyfin number episodes by:
/// finds the show, fills its fields, and its episodes' from one list.
/// Needs an API key from Settings (with a subscriber PIN for a personal key).
/// </summary>
public class TvdbSource : IMetadataSource
{
    public const string SourceName = "TVDB";

    private const string Api = "https://api4.thetvdb.com/v4";
    private const int CastKept = 15;

    private static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(30);

    // Two-letter language -> TVDB's three letters.
    private static readonly Dictionary<string, string> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = "eng", ["de"] = "deu", ["fr"] = "fra", ["es"] = "spa", ["it"] = "ita", ["nl"] = "nld",
        ["pt"] = "por", ["sv"] = "swe", ["da"] = "dan", ["no"] = "nor", ["nb"] = "nor", ["fi"] = "fin",
        ["pl"] = "pol", ["ru"] = "rus", ["ja"] = "jpn", ["ko"] = "kor", ["zh"] = "zho", ["tr"] = "tur",
        ["cs"] = "ces", ["hu"] = "hun", ["el"] = "ell", ["he"] = "heb", ["ar"] = "ara", ["hi"] = "hin"
    };

    // Two-letter country -> TVDB's three letters, for age ratings.
    private static readonly Dictionary<string, string> Countries = new(StringComparer.OrdinalIgnoreCase)
    {
        ["US"] = "usa", ["GB"] = "gbr", ["DE"] = "deu", ["FR"] = "fra", ["ES"] = "esp", ["IT"] = "ita",
        ["NL"] = "nld", ["CA"] = "can", ["AU"] = "aus", ["NZ"] = "nzl", ["IE"] = "irl", ["SE"] = "swe",
        ["DK"] = "dnk", ["NO"] = "nor", ["FI"] = "fin", ["BR"] = "bra", ["PT"] = "prt", ["JP"] = "jpn",
        ["KR"] = "kor", ["MX"] = "mex"
    };

    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, (DateTime Fetched, string Json)> _cache = new();
    private readonly SemaphoreSlim _login = new(1, 1);
    private (string Key, string Token, DateTime Expires)? _token;

    public TvdbSource(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public string Name => SourceName;

    public MetadataKind Kind => MetadataKind.Tv;

    public bool IsMatcher => true;

    public IReadOnlyCollection<string> Provides { get; } =
    [
        MetadataFields.Title,
        MetadataFields.OriginalTitle,
        MetadataFields.Year,
        MetadataFields.Plot,
        MetadataFields.Genres,
        MetadataFields.Studios,
        MetadataFields.ContentRating,
        MetadataFields.Cast,
        MetadataFields.Ids,
        MetadataFields.Poster,
        MetadataFields.Backdrop,
        MetadataFields.Aired,
        MetadataFields.Thumb
    ];

    public string? NotReady(SimplifiarrSettings settings) =>
        string.IsNullOrWhiteSpace(settings.TvdbApiKey)
            ? "Add a TVDB API key in Settings, under Connections, to use TVDB."
            : null;

    public Task<MetadataFound?> LookupAsync(
        MetadataItem item,
        IReadOnlyList<string> ids,
        SimplifiarrSettings settings,
        string? chosenId,
        CancellationToken cancellationToken) =>
        item.Level == MetadataLevel.Episode
            ? EpisodeAsync(item, settings, cancellationToken)
            : SeriesAsync(item, ids, settings, chosenId, cancellationToken);

    private async Task<MetadataFound?> SeriesAsync(
        MetadataItem item,
        IReadOnlyList<string> ids,
        SimplifiarrSettings settings,
        string? chosenId,
        CancellationToken cancellationToken)
    {
        var (id, match) =
            !string.IsNullOrWhiteSpace(chosenId)
                ? (chosenId.Trim(), MetadataMatch.Exact)
                : await FindAsync(item, ids, settings, cancellationToken);

        if (id.Length == 0)
        {
            return new MetadataFound { Source = Name, Match = MetadataMatch.None };
        }

        var json = await GetAsync($"/series/{Uri.EscapeDataString(id)}/extended?meta=translations", settings, cancellationToken);

        if (json is null)
        {
            return new MetadataFound { Source = Name, Match = MetadataMatch.None };
        }

        using var document = JsonDocument.Parse(json);

        var show = Data(document.RootElement);
        var values = SeriesValues(show, Language(settings), Country(settings));
        var title = values.GetValueOrDefault(MetadataFields.Title)?.FirstOrDefault() ?? Text(show, "name");
        var year = values.GetValueOrDefault(MetadataFields.Year)?.FirstOrDefault();

        return new MetadataFound
        {
            Source = Name,
            Match = match,
            FoundAs = year is null ? title : $"{title} ({year})",
            Link = $"https://thetvdb.com/dereferrer/series/{Uri.EscapeDataString(id)}",
            Values = values
        };
    }

    private async Task<(string Id, MetadataMatch Match)> FindAsync(
        MetadataItem item,
        IReadOnlyList<string> ids,
        SimplifiarrSettings settings,
        CancellationToken cancellationToken)
    {
        if (MetadataIds.Get(ids, "tvdb") is { Length: > 0 } tvdb)
        {
            return (tvdb, MetadataMatch.Exact);
        }

        // A show's page address names it ("thetvdb.com/series/the-show-2024").
        if (MetadataIds.Get(ids, "tvdbslug") is { Length: > 0 } slug)
        {
            if (await GetAsync($"/series/slug/{Uri.EscapeDataString(slug)}", settings, cancellationToken) is { } bySlug)
            {
                using var document = JsonDocument.Parse(bySlug);

                if (Number(Data(document.RootElement), "id") is { Length: > 0 } found)
                {
                    return (found, MetadataMatch.Exact);
                }
            }

            return (string.Empty, MetadataMatch.None);
        }

        if (MetadataIds.Get(ids, "imdb") is { Length: > 0 } imdb &&
            await GetAsync($"/search/remoteid/{Uri.EscapeDataString(imdb)}", settings, cancellationToken) is { } remote)
        {
            using var document = JsonDocument.Parse(remote);

            foreach (var entry in Array(document.RootElement, "data"))
            {
                if (entry.TryGetProperty("series", out var series) && Number(series, "id") is { Length: > 0 } found)
                {
                    return (found, MetadataMatch.Exact);
                }
            }
        }

        var guesses = new List<(string Title, int? Year)> { (item.Name, item.Year) };

        if (TmdbMovieSource.FromName(Path.GetFileName(item.Path.TrimEnd('\\', '/'))) is { } folder &&
            !string.Equals(TmdbMovieSource.Normal(folder.Title), TmdbMovieSource.Normal(item.Name), StringComparison.Ordinal))
        {
            guesses.Add(folder);
        }

        foreach (var (title, year) in guesses)
        {
            if (TmdbMovieSource.Normal(title).Length == 0)
            {
                continue;
            }

            var results = await SearchAsync(title, year, settings, cancellationToken);

            if (results.Count == 0 && year is not null)
            {
                results = await SearchAsync(title, null, settings, cancellationToken);
            }

            if (TmdbMovieSource.Pick(results, title, year) is { } picked)
            {
                return picked;
            }
        }

        return (string.Empty, MetadataMatch.None);
    }

    private async Task<List<(string Id, string Title, string OriginalTitle, int? Year)>> SearchAsync(
        string title,
        int? year,
        SimplifiarrSettings settings,
        CancellationToken cancellationToken)
    {
        var json =
            await GetAsync(
                $"/search?query={Uri.EscapeDataString(title)}&type=series&limit=20" + (year is null ? string.Empty : $"&year={year}"),
                settings,
                cancellationToken);

        if (json is null)
        {
            return [];
        }

        using var document = JsonDocument.Parse(json);

        var language = Language(settings);

        return Array(document.RootElement, "data")
            .Select(show =>
            {
                // Its name in the chosen language when there is one, and any alias as the other name.
                var translated =
                    show.TryGetProperty("translations", out var translations) && translations.ValueKind == JsonValueKind.Object
                        ? Text(translations, language)
                        : string.Empty;

                var name = Text(show, "name");

                return (
                    Id: Text(show, "tvdb_id") is { Length: > 0 } id ? id : Number(show, "tvdb_id"),
                    Title: translated.Length > 0 ? translated : name,
                    OriginalTitle: name,
                    Year: int.TryParse(Text(show, "year"), NumberStyles.None, CultureInfo.InvariantCulture, out var found) ? (int?)found : null);
            })
            .Where(show => show.Id.Length > 0)
            .ToList();
    }

    /// <summary>Every field from a show's extended record.</summary>
    public static Dictionary<string, List<string>> SeriesValues(JsonElement show, string language, string country)
    {
        var values = new Dictionary<string, List<string>>();

        void Set(string field, IEnumerable<string> list) => TmdbTvSource.Put(values, field, list);

        var translations = show.TryGetProperty("translations", out var found) ? found : default;
        var name = Translated(translations, "nameTranslations", "name", language);
        var original = Text(show, "name");

        Set(MetadataFields.Title, [name.Length > 0 ? name : original]);
        Set(MetadataFields.OriginalTitle, [original]);
        Set(MetadataFields.Plot, [Translated(translations, "overviewTranslations", "overview", language) is { Length: > 0 } plot ? plot : Text(show, "overview")]);

        var year = Text(show, "year");

        if (year.Length == 0 && Text(show, "firstAired") is { Length: >= 4 } aired)
        {
            year = aired[..4];
        }

        Set(MetadataFields.Year, [year]);
        Set(MetadataFields.Genres, Array(show, "genres").Select(genre => Text(genre, "name")));

        if (show.TryGetProperty("originalNetwork", out var network))
        {
            Set(MetadataFields.Studios, [Text(network, "name")]);
        }

        if (Countries.TryGetValue(country, out var tvdbCountry))
        {
            Set(
                MetadataFields.ContentRating,
                Array(show, "contentRatings")
                    .Where(rating => string.Equals(Text(rating, "country"), tvdbCountry, StringComparison.OrdinalIgnoreCase))
                    .Select(rating => Text(rating, "name"))
                    .Take(1));
        }

        Set(
            MetadataFields.Cast,
            Array(show, "characters")
                .Where(person => Text(person, "peopleType") == "Actor")
                .OrderBy(person => person.TryGetProperty("sort", out var sort) && sort.ValueKind == JsonValueKind.Number ? sort.GetInt32() : int.MaxValue)
                .Take(CastKept)
                .Select(person => Text(person, "name") is { Length: > 0 } role
                    ? $"{Text(person, "personName")}{MetadataFields.CastSeparator}{role}"
                    : Text(person, "personName"))
                .Where(entry => !entry.StartsWith(MetadataFields.CastSeparator)));

        var ids = new List<string>();

        if (Number(show, "id") is { Length: > 0 } tvdb)
        {
            ids.Add(MetadataIds.Make("tvdb", tvdb));
        }

        foreach (var remote in Array(show, "remoteIds"))
        {
            var source = Text(remote, "sourceName");
            var value = Text(remote, "id");

            if (value.Length == 0)
            {
                continue;
            }

            if (source.Equals("IMDB", StringComparison.OrdinalIgnoreCase))
            {
                ids.Add(MetadataIds.Make("imdb", value));
            }
            else if (source.StartsWith("TheMovieDB", StringComparison.OrdinalIgnoreCase))
            {
                ids.Add(MetadataIds.Make("tmdb", value));
            }
        }

        Set(MetadataFields.Ids, ids.DistinctBy(id => id.Split(MetadataFields.IdSeparator)[0]));

        Set(MetadataFields.Poster, [Artwork(show, 2, language) ?? Picture(Text(show, "image"))]);
        Set(MetadataFields.Backdrop, [Artwork(show, 3, language) ?? string.Empty]);

        return values;
    }

    /// <summary>The best-scored picture of one type (2 poster, 3 backdrop), in the language first.</summary>
    private static string? Artwork(JsonElement show, int type, string language) =>
        Array(show, "artworks")
            .Where(art => art.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.Number && kind.GetInt32() == type)
            .OrderBy(art => Text(art, "language") == language ? 0 : Text(art, "language").Length == 0 ? 1 : 2)
            .ThenByDescending(art => art.TryGetProperty("score", out var score) && score.ValueKind == JsonValueKind.Number ? score.GetDouble() : 0)
            .Select(art => Picture(Text(art, "image")))
            .FirstOrDefault(url => url.Length > 0);

    private async Task<MetadataFound?> EpisodeAsync(MetadataItem item, SimplifiarrSettings settings, CancellationToken cancellationToken)
    {
        if (item.Season is not { } season ||
            item.Episode is not { } number ||
            MetadataIds.Get(item.SeriesIds, "tvdb") is not { Length: > 0 } show)
        {
            return null;
        }

        var episodes = await EpisodesAsync(show, settings, cancellationToken);

        var episode =
            episodes.FirstOrDefault(entry =>
                entry.TryGetProperty("seasonNumber", out var s) && s.ValueKind == JsonValueKind.Number && s.GetInt32() == season &&
                entry.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.Number && n.GetInt32() == number);

        if (episode.ValueKind != JsonValueKind.Object)
        {
            return new MetadataFound { Source = Name, Match = MetadataMatch.None };
        }

        return new MetadataFound
        {
            Source = Name,
            Match = MetadataMatch.Exact,
            FoundAs = $"{item.EpisodeCode} {Text(episode, "name")}".Trim(),
            Link = $"https://thetvdb.com/dereferrer/episode/{Number(episode, "id")}",
            Values = EpisodeValues(episode)
        };
    }

    public static Dictionary<string, List<string>> EpisodeValues(JsonElement episode)
    {
        var values = new Dictionary<string, List<string>>();

        void Set(string field, IEnumerable<string> list) => TmdbTvSource.Put(values, field, list);

        Set(MetadataFields.Title, [Text(episode, "name")]);
        Set(MetadataFields.Plot, [Text(episode, "overview")]);
        Set(MetadataFields.Aired, [Text(episode, "aired")]);

        if (Number(episode, "id") is { Length: > 0 } id)
        {
            Set(MetadataFields.Ids, [MetadataIds.Make("tvdb", id)]);
        }

        Set(MetadataFields.Thumb, [Picture(Text(episode, "image"))]);

        return values;
    }

    /// <summary>A show's episodes with their numbers; null when TVDB isn't set up, or has none.</summary>
    public async Task<EpisodeList?> EpisodeListAsync(string show, SimplifiarrSettings settings, CancellationToken cancellationToken)
    {
        if (NotReady(settings) is not null || show.Length == 0)
        {
            return null;
        }

        static int? Whole(JsonElement entry, string property) =>
            entry.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;

        var episodes =
            (await EpisodesAsync(show, settings, cancellationToken))
                .Where(entry => Whole(entry, "seasonNumber") is not null && Whole(entry, "number") is not null)
                .Select(entry => new ListedEpisode(
                    Whole(entry, "seasonNumber")!.Value,
                    Whole(entry, "number")!.Value,
                    Whole(entry, "absoluteNumber") is > 0 and var running ? running : null,
                    Text(entry, "aired"),
                    Number(entry, "id"),
                    Text(entry, "name")))
                .ToList();

        return episodes.Count == 0 ? null : new EpisodeList(Name, false, episodes);
    }

    /// <summary>Every episode of a show (its usual order), in the chosen language when TVDB has it.</summary>
    private async Task<List<JsonElement>> EpisodesAsync(string show, SimplifiarrSettings settings, CancellationToken cancellationToken)
    {
        var language = Language(settings);
        var all = new List<JsonElement>();

        for (var page = 0; page < 50; page++)
        {
            var json =
                await GetAsync($"/series/{Uri.EscapeDataString(show)}/episodes/default/{language}?page={page}", settings, cancellationToken)
                ?? await GetAsync($"/series/{Uri.EscapeDataString(show)}/episodes/default?page={page}", settings, cancellationToken);

            if (json is null)
            {
                break;
            }

            using var document = JsonDocument.Parse(json);

            var data = Data(document.RootElement);

            all.AddRange(Array(data, "episodes").Select(episode => episode.Clone()));

            if (!document.RootElement.TryGetProperty("links", out var links) ||
                !links.TryGetProperty("next", out var next) ||
                next.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(next.GetString()))
            {
                break;
            }
        }

        return all;
    }

    private async Task<string?> GetAsync(string pathAndQuery, SimplifiarrSettings settings, CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(pathAndQuery, out var kept) && DateTime.UtcNow - kept.Fetched < KeptFor && FreshLookups.Allows(kept.Fetched))
        {
            return kept.Json.Length == 0 ? null : kept.Json;
        }

        for (var attempt = 0; ; attempt++)
        {
            var token = await TokenAsync(settings, renew: attempt > 0, cancellationToken);

            using var request = new HttpRequestMessage(HttpMethod.Get, Api + pathAndQuery);

            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");

            using var response = await SendAsync(request, cancellationToken);

            // A token runs out after a month: log in again once.
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                continue;
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                _cache[pathAndQuery] = (DateTime.UtcNow, string.Empty);

                return null;
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new InvalidOperationException("TVDB didn't accept the API key (or PIN) in Settings.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"TVDB answered with an error ({(int)response.StatusCode} {response.ReasonPhrase}).");
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);

            _cache[pathAndQuery] = (DateTime.UtcNow, json);

            return json;
        }
    }

    private async Task<string> TokenAsync(SimplifiarrSettings settings, bool renew, CancellationToken cancellationToken)
    {
        var key = settings.TvdbApiKey.Trim();

        await _login.WaitAsync(cancellationToken);

        try
        {
            if (!renew && _token is { } known && known.Key == key && known.Expires > DateTime.UtcNow)
            {
                return known.Token;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, Api + "/login")
            {
                Content = JsonContent.Create(
                    string.IsNullOrWhiteSpace(settings.TvdbPin)
                        ? new Dictionary<string, string> { ["apikey"] = key }
                        : new Dictionary<string, string> { ["apikey"] = key, ["pin"] = settings.TvdbPin.Trim() })
            };

            using var response = await SendAsync(request, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest
                        ? "TVDB didn't accept the API key (or PIN) in Settings."
                        : $"TVDB's login answered with an error ({(int)response.StatusCode} {response.ReasonPhrase}).");
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));

            var token = Text(Data(document.RootElement), "token");

            if (token.Length == 0)
            {
                throw new InvalidOperationException("TVDB's login didn't send a token back.");
            }

            // Tokens last a month; log in again well before.
            _token = (key, token, DateTime.UtcNow.AddDays(20));

            return token;
        }
        finally
        {
            _login.Release();
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("Couldn't reach TVDB. Is the internet up?", exception);
        }
    }

    public static string Language(SimplifiarrSettings settings) =>
        Languages.GetValueOrDefault(TmdbMovieSource.Language(settings).Split('-')[0]) ?? "eng";

    private static string Country(SimplifiarrSettings settings) =>
        TmdbMovieSource.Country(TmdbMovieSource.Language(settings));

    /// <summary>A translation in this language from a list like nameTranslations.</summary>
    private static string Translated(JsonElement translations, string list, string field, string language) =>
        Array(translations, list)
            .Where(entry => Text(entry, "language") == language)
            .Select(entry => Text(entry, field))
            .FirstOrDefault(text => text.Length > 0)
        ?? string.Empty;

    /// <summary>TVDB gives some pictures as a path on its art site.</summary>
    private static string Picture(string image) =>
        image.Length == 0 ? string.Empty
        : image.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? image
        : "https://artworks.thetvdb.com" + (image.StartsWith('/') ? image : "/banners/" + image);

    private static JsonElement Data(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) ? data : default;

    private static IEnumerable<JsonElement> Array(JsonElement element, string property) => TmdbClient.Array(element, property);

    private static string Text(JsonElement element, string property) => TmdbClient.Text(element, property);

    private static string Number(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.Number => value.GetInt64().ToString(CultureInfo.InvariantCulture),
                JsonValueKind.String => value.GetString() ?? string.Empty,
                _ => string.Empty
            }
            : string.Empty;
}
