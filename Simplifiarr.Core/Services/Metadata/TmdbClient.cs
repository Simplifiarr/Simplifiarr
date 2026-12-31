using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// TMDB's web API, shared by the movie and TV sources: a v3 key or a v4
/// read access token, and each answer kept for half an hour. "TMDB
/// doesn't have that" is kept for a week, on disk, so the nightly check
/// doesn't ask about the same missing season every night.
/// </summary>
public sealed class TmdbClient
{
    public const string Api = "https://api.themoviedb.org/3";
    public const string Images = "https://image.tmdb.org/t/p/original";

    private static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan NotFoundKeptFor = TimeSpan.FromDays(7);
    private const string NotFoundFileName = "tmdb-not-found.json";

    private readonly object _notFoundSync = new();
    private Dictionary<string, DateTime>? _notFound;

    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, (DateTime Fetched, string Json)> _cache = new();

    public TmdbClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    /// <summary>The answer's JSON, or null when TMDB doesn't have it.</summary>
    public async Task<string?> GetAsync(string pathAndQuery, string key, CancellationToken cancellationToken)
    {
        // A v4 read access token is long and dotted; a v3 key is 32 letters.
        var bearer = key.Length > 40 && key.Contains('.');

        var url =
            Api + pathAndQuery +
            (bearer ? string.Empty : $"{(pathAndQuery.Contains('?') ? '&' : '?')}api_key={Uri.EscapeDataString(key)}");

        if (_cache.TryGetValue(pathAndQuery, out var kept) && DateTime.UtcNow - kept.Fetched < KeptFor && FreshLookups.Allows(kept.Fetched))
        {
            return kept.Json.Length == 0 ? null : kept.Json;
        }

        if (KnownMissing(pathAndQuery))
        {
            return null;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        if (bearer)
        {
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key}");
        }

        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        HttpResponseMessage response;

        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("Couldn't reach TMDB. Is the internet up?", exception);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                _cache[pathAndQuery] = (DateTime.UtcNow, string.Empty);
                RememberMissing(pathAndQuery);

                return null;
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new InvalidOperationException("TMDB didn't accept the API key in Settings.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"TMDB answered with an error ({(int)response.StatusCode} {response.ReasonPhrase}).");
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);

            _cache[pathAndQuery] = (DateTime.UtcNow, json);

            return json;
        }
    }

    private bool KnownMissing(string pathAndQuery)
    {
        lock (_notFoundSync)
        {
            _notFound ??= JsonFileStore.Load<Dictionary<string, DateTime>>(AppPaths.DataFile(NotFoundFileName)) ?? [];

            return _notFound.TryGetValue(pathAndQuery, out var at) && DateTime.UtcNow - at < NotFoundKeptFor && FreshLookups.Allows(at);
        }
    }

    private void RememberMissing(string pathAndQuery)
    {
        lock (_notFoundSync)
        {
            _notFound ??= JsonFileStore.Load<Dictionary<string, DateTime>>(AppPaths.DataFile(NotFoundFileName)) ?? [];
            _notFound[pathAndQuery] = DateTime.UtcNow;

            // Old answers go, so the file stays small.
            foreach (var stale in _notFound.Where(entry => DateTime.UtcNow - entry.Value >= NotFoundKeptFor).Select(entry => entry.Key).ToList())
            {
                _notFound.Remove(stale);
            }

            JsonFileStore.Save(AppPaths.DataFile(NotFoundFileName), _notFound);
        }
    }

    public static IEnumerable<string> Names(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Select(entry => Text(entry, "name")).ToList()
            : [];

    public static string Id(JsonElement element, string property = "id") =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var id) && id.ValueKind == JsonValueKind.Number
            ? id.GetInt64().ToString(CultureInfo.InvariantCulture)
            : string.Empty;

    public static int? YearOf(string date) =>
        date.Length >= 4 && int.TryParse(date[..4], NumberStyles.None, CultureInfo.InvariantCulture, out var year) ? year : null;

    public static string Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>The average vote, when anyone has voted.</summary>
    public static string Rating(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty("vote_count", out var votes) &&
        votes.ValueKind == JsonValueKind.Number &&
        votes.GetInt32() > 0 &&
        element.TryGetProperty("vote_average", out var average) &&
        average.ValueKind == JsonValueKind.Number &&
        average.GetDouble() > 0
            ? average.GetDouble().ToString("0.0", CultureInfo.InvariantCulture)
            : string.Empty;

    public static IEnumerable<JsonElement> Array(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().ToList()
            : [];
}
