using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// OMDb (omdbapi.com): IMDb's details for a film, show or episode, by its
/// IMDb id. A backup, asked only when TMDB and TVDB found nothing, since a
/// free key has a thousand lookups a day; answers are kept for a month.
/// </summary>
public sealed partial class OmdbSource : IMetadataSource
{
    public const string SourceName = "OMDb";

    /// <summary>OMDb's Poster API, for keys that have it (its Patreon tiers).</summary>
    public const string PosterHost = "img.omdbapi.com";

    /// <summary>How tall a picture is asked for from the Poster API.</summary>
    public const int PosterHeight = 2000;

    private const string Api = "https://www.omdbapi.com/";
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);

    // Shared by the TV and Movies sources: it's one key's allowance.
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static DateTime _restUntilUtc = DateTime.MinValue;

    // The key OMDb turned down; a new key in Settings is tried straight away.
    private static string? _rejectedKey;

    /// <summary>True when OMDb turned this key down while the app has been running.</summary>
    public static bool IsRejected(string? key) =>
        !string.IsNullOrWhiteSpace(key) && _rejectedKey == key;

    private readonly HttpClient _http;
    private readonly string _cacheFolder;

    public OmdbSource(HttpClient http, MetadataKind kind, string? cacheFolder = null)
    {
        _http = http;
        Kind = kind;
        _cacheFolder = cacheFolder ?? Path.Combine(AppPaths.DataDirectory, "omdb");
        Provides =
            kind == MetadataKind.Tv
                ? [MetadataFields.Title, MetadataFields.Year, MetadataFields.Plot, MetadataFields.Aired, MetadataFields.Genres, MetadataFields.ContentRating, MetadataFields.Rating, MetadataFields.Directors, MetadataFields.Writers, MetadataFields.Cast, MetadataFields.Ids, MetadataFields.Poster]
                : [MetadataFields.Title, MetadataFields.Year, MetadataFields.Plot, MetadataFields.Genres, MetadataFields.ContentRating, MetadataFields.Rating, MetadataFields.Directors, MetadataFields.Writers, MetadataFields.Cast, MetadataFields.Ids, MetadataFields.Poster];
    }

    public string Name => SourceName;

    public MetadataKind Kind { get; }

    public bool IsMatcher => true;

    public bool IsBackup => true;

    public IReadOnlyCollection<string> Provides { get; }

    public string? NotReady(SimplifiarrSettings settings) =>
        string.IsNullOrWhiteSpace(settings.OmdbApiKey)
            ? "Add an OMDb key in Settings to use IMDb's details when TMDB and TVDB don't have a title."
            : null;

    public async Task<MetadataFound?> LookupAsync(MetadataItem item, IReadOnlyList<string> ids, SimplifiarrSettings settings, string? chosenId, CancellationToken cancellationToken)
    {
        var key = settings.OmdbApiKey.Trim();
        var own = Imdb(chosenId) ?? Imdb(MetadataIds.Get(ids, "imdb")) ?? (item.Known?.Replace == true ? null : Imdb(item.IdFrom("imdb")));

        JsonElement? answer = null;
        using var holder = new Holder();

        if (item.Level == MetadataLevel.Episode)
        {
            // The episode's own IMDb id; else its show's, with its season and number.
            if (own is not null)
            {
                answer = holder.Keep(await GetAsync($"i={own}", key, cancellationToken));
            }

            if (Type(answer) != "episode" &&
                Imdb(MetadataIds.Get(item.SeriesIds, "imdb")) is { } show &&
                item.Season is { } season &&
                item.Episode is { } episode)
            {
                answer = holder.Keep(await GetAsync($"i={show}&Season={season}&Episode={episode}", key, cancellationToken));
            }

            return Type(answer) == "episode" ? Found(answer!.Value, MetadataMatch.Exact, settings.OmdbPosterApi) : null;
        }

        var wanted = Kind == MetadataKind.Tv ? "series" : "movie";

        if (own is not null)
        {
            answer = holder.Keep(await GetAsync($"i={own}", key, cancellationToken));

            if (Type(answer) == wanted)
            {
                return Found(answer!.Value, MetadataMatch.Exact, settings.OmdbPosterApi);
            }
        }

        // No IMDb id: by name (and year), which needs a look before it's used.
        if (chosenId is not null || string.IsNullOrWhiteSpace(item.Name))
        {
            return null;
        }

        var query = $"t={Uri.EscapeDataString(item.Name)}&type={wanted}" + (item.Year is { } year ? $"&y={year}" : string.Empty);
        answer = holder.Keep(await GetAsync(query, key, cancellationToken));

        return Type(answer) == wanted &&
               MusicAnalyzer.Key(Text(answer!.Value, "Title")) == MusicAnalyzer.Key(item.Name) &&
               (item.Year is null || FirstYear(Text(answer.Value, "Year")) == item.Year.Value.ToString(CultureInfo.InvariantCulture))
            ? Found(answer.Value, MetadataMatch.Unsure, settings.OmdbPosterApi)
            : null;
    }

    /// <summary>
    /// What OMDb's answer gives, as the fixer's fields; "N/A" is nothing.
    /// With the Poster API, its picture is the one to fall back on when
    /// IMDb's own full-size copy can't be fetched.
    /// </summary>
    public MetadataFound Found(JsonElement answer, MetadataMatch match, bool posterApi = false)
    {
        var values = new Dictionary<string, List<string>>();
        var type = Type(answer);

        void Put(string field, IEnumerable<string?> found)
        {
            if (!Provides.Contains(field))
            {
                return;
            }

            var list = found.OfType<string>().Select(value => value.Trim()).Where(value => value.Length > 0 && value != "N/A").Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            if (list.Count > 0)
            {
                values[field] = list;
            }
        }

        var imdb = Text(answer, "imdbID");

        Put(MetadataFields.Title, [Text(answer, "Title")]);
        Put(MetadataFields.Plot, [Text(answer, "Plot")]);
        Put(MetadataFields.Rating, [Text(answer, "imdbRating")]);
        Put(MetadataFields.Directors, People(Text(answer, "Director")));
        Put(MetadataFields.Writers, People(Text(answer, "Writer")));
        // An episode's actors are the show's: not its guest stars.
        if (type != "episode")
        {
            Put(MetadataFields.Cast, People(Text(answer, "Actors")));
        }
        Put(MetadataFields.Ids, [Imdb(imdb) is { } id ? MetadataIds.Make("imdb", id) : null]);

        if (type == "episode")
        {
            Put(MetadataFields.Aired, [Date(Text(answer, "Released"))]);
        }
        else
        {
            Put(MetadataFields.Year, [FirstYear(Text(answer, "Year"))]);
            Put(MetadataFields.Genres, Text(answer, "Genre").Split(',', StringSplitOptions.TrimEntries));
            Put(MetadataFields.ContentRating, [Text(answer, "Rated") is "Not Rated" or "Unrated" ? null : Text(answer, "Rated")]);
            Put(MetadataFields.Poster, [FullSize(Text(answer, "Poster")), posterApi && Imdb(imdb) is { } poster ? PosterApi(poster) : null]);
        }

        var title = Text(answer, "Title");

        return new MetadataFound
        {
            Source = Name,
            Match = match,
            FoundAs = type == "episode" ? $"{title} (S{Text(answer, "Season")}E{Text(answer, "Episode")})" : $"{title} ({FirstYear(Text(answer, "Year"))})",
            Link = imdb.Length > 0 ? $"https://www.imdb.com/title/{imdb}/" : string.Empty,
            Values = values
        };
    }

    /// <summary>"tt0903747" from an id or a page's address; null when there's none.</summary>
    public static string? Imdb(string? text) =>
        text is not null && ImdbId().Match(text) is { Success: true } found ? found.Value.ToLowerInvariant() : null;

    /// <summary>
    /// OMDb's posters are IMDb's, made small ("..._V1_SX300.jpg"); without
    /// the size it's the full picture.
    /// </summary>
    public static string? FullSize(string? poster) =>
        string.IsNullOrWhiteSpace(poster) || !poster.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? null
            : SmallPoster().Replace(poster, "._V1_.jpg");

    /// <summary>
    /// The Poster API's address for a title, without the key: it's added
    /// only when the picture is fetched, so it's never saved or shown.
    /// </summary>
    public static string PosterApi(string imdb, int height = PosterHeight) =>
        $"https://{PosterHost}/?i={imdb}&h={height}";

    public static bool IsPosterApi(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Equals(PosterHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>A Poster API address with the key on it, to fetch; any other address as it is.</summary>
    public static string WithKey(string url, string? key) =>
        IsPosterApi(url) && !string.IsNullOrWhiteSpace(key) && !url.Contains("apikey=", StringComparison.OrdinalIgnoreCase)
            ? $"{url}&apikey={Uri.EscapeDataString(key.Trim())}"
            : url;

    /// <summary>
    /// Where the browser gets a Poster API picture: from Simplifiarr, which
    /// adds the key. Other addresses are left as they are.
    /// </summary>
    public static string ForBrowser(string url, int height = 600) =>
        IsPosterApi(url) && Imdb(url) is { } imdb ? $"omdb-poster/{imdb}?h={height}" : url;

    /// <summary>"Bill Lawrence, Neil Goldman (created by)" as names.</summary>
    public static IEnumerable<string> People(string text) =>
        text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(name => Brackets().Replace(name, string.Empty).Trim())
            .Where(name => name.Length > 0 && name != "N/A");

    private static string? FirstYear(string text) =>
        Regex.Match(text, @"\d{4}") is { Success: true } year ? year.Value : null;

    private static string? Date(string text) =>
        DateTime.TryParseExact(text, "dd MMM yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;

    private static string? Type(JsonElement? answer) =>
        answer is { } found && Text(found, "Response") == "True" ? Text(found, "Type") : null;

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    /// <summary>OMDb's answer, kept for a month; null while resting after the day's allowance ran out.</summary>
    private async Task<JsonDocument?> GetAsync(string query, string key, CancellationToken cancellationToken)
    {
        var cached = Path.Combine(_cacheFolder, $"{Regex.Replace(query.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-')}.json");

        if (cached.Length < 240 && File.Exists(cached) && DateTime.UtcNow - File.GetLastWriteTimeUtc(cached) < KeepFor)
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

        // Said without asking OMDb again.
        if (_rejectedKey is not null && _rejectedKey == key)
        {
            throw new InvalidOperationException("OMDb didn't accept the API key in Settings.");
        }

        if (_restUntilUtc > DateTime.UtcNow)
        {
            return null;
        }

        await Gate.WaitAsync(cancellationToken);

        try
        {
            using var response = await _http.GetAsync($"{Api}?apikey={Uri.EscapeDataString(key)}&plot=full&{query}", cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            var document = JsonDocument.Parse(text);
            var error = Text(document.RootElement, "Error");

            if (error.Contains("limit", StringComparison.OrdinalIgnoreCase))
            {
                // The day's allowance is gone: left alone until tomorrow (UTC), when it's given back.
                _restUntilUtc = DateTime.UtcNow.Date.AddDays(1);
                AppLog.Warn("OMDb's daily allowance ran out; it's left out until tomorrow.");
                document.Dispose();

                return null;
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized || error.Contains("API key", StringComparison.OrdinalIgnoreCase))
            {
                document.Dispose();

                // Asking again with the same key only gets the same answer;
                // it's left out until the key in Settings changes.
                _rejectedKey = key;
                AppLog.Warn("OMDb didn't accept the API key in Settings; it's left out until the key is changed.");

                throw new InvalidOperationException("OMDb didn't accept the API key in Settings.");
            }

            if (!response.IsSuccessStatusCode)
            {
                document.Dispose();

                throw new InvalidOperationException($"OMDb answered with an error ({(int)response.StatusCode}). Check again later.");
            }

            // "Not found" is kept too: it isn't asked again for a month.
            if (cached.Length < 240)
            {
                try
                {
                    Directory.CreateDirectory(_cacheFolder);
                    await File.WriteAllTextAsync(cached, text, cancellationToken);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    AppLog.Warn($"Couldn't keep OMDb's answer: {exception.Message}");
                }
            }

            return document;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException ||
                                          exception is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Couldn't reach OMDb: {exception.Message}");
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Keeps the answers read, to let them go together.</summary>
    private sealed class Holder : IDisposable
    {
        private readonly List<JsonDocument> _documents = [];

        public JsonElement? Keep(JsonDocument? document)
        {
            if (document is null)
            {
                return null;
            }

            _documents.Add(document);

            return document.RootElement;
        }

        public void Dispose() => _documents.ForEach(document => document.Dispose());
    }

    [GeneratedRegex(@"\btt\d{5,}\b", RegexOptions.IgnoreCase)]
    private static partial Regex ImdbId();

    [GeneratedRegex(@"\._V1_[^/]*\.jpg$", RegexOptions.IgnoreCase)]
    private static partial Regex SmallPoster();

    [GeneratedRegex(@"\s*\([^)]*\)")]
    private static partial Regex Brackets();
}
