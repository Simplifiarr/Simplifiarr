using System.Text.Json;
using System.Text.RegularExpressions;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>
/// One iTunes request at a time across the whole app (covers and the Music
/// tab both ask it), since it allows only about 20 a minute.
/// </summary>
public static class ITunesPace
{
    public static readonly SemaphoreSlim Gate = new(1, 1);

    public static DateTime LastUtc { get; set; } = DateTime.MinValue;
}

/// <summary>
/// Albums as Apple's iTunes store lists them (free, no account): the Music
/// tab's second source, for when MusicBrainz is down or hasn't got an album.
/// It has track lists, years and a genre, but none of MusicBrainz's ids.
/// </summary>
public sealed partial class AppleMusicClient : IMusicAlbumSource
{
    private const string Search = "https://itunes.apple.com/search";
    private const string Lookup = "https://itunes.apple.com/lookup";

    /// <summary>The most albums whose track lists are fetched for one search.</summary>
    private const int MostCandidates = 3;

    /// <summary>Track lists change rarely, so they're kept this long; searches are always asked again.</summary>
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);

    private readonly HttpClient _http;
    private readonly string? _cacheFolder;

    public AppleMusicClient(HttpClient http, IUpdateService updates, string? cacheFolder = null)
    {
        _http = http;
        _cacheFolder = cacheFolder ?? Path.Combine(AppPaths.DataDirectory, "itunes");
        _http.Timeout = TimeSpan.FromSeconds(20);

        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _http.DefaultRequestHeaders.UserAgent.ParseAdd($"Simplifiarr/{updates.CurrentVersion} ( https://github.com/{UpdateService.Repository} )");
        }
    }

    public string Name => MusicAlbumSources.Apple;

    /// <summary>The least time between two requests (it allows about 20 a minute).</summary>
    public TimeSpan Gap { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>How long to wait when it says it's had too many requests.</summary>
    public TimeSpan BusyWait { get; set; } = TimeSpan.FromSeconds(30);

    public async IAsyncEnumerable<MbRelease> FindReleasesAsync(
        string artist,
        string album,
        int trackCount,
        string? year,
        MusicLookupAnswer? answer = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var term = $"{artist} {album}".Trim();

        if (term.Length == 0)
        {
            yield break;
        }

        List<long> ids;

        using (var search = await GetAsync($"{Search}?term={Uri.EscapeDataString(term)}&media=music&entity=album&limit=15", null, answer, cancellationToken))
        {
            ids = search is null ? [] : Candidates(search.RootElement, trackCount, year);
        }

        foreach (var id in ids)
        {
            using var tracks = await GetAsync($"{Lookup}?id={id}&entity=song&limit=200", $"album-{id}.json", answer, cancellationToken);

            if (tracks is not null && Parse(tracks.RootElement) is { } release)
            {
                yield return release;
            }
        }
    }

    /// <summary>
    /// The albums in a search answer worth a track list, likeliest first:
    /// about as many tracks (not fewer), then the same year. A "clean"
    /// edition only when there's no other: its titles are censored.
    /// </summary>
    public static List<long> Candidates(JsonElement root, int trackCount, string? year) =>
        Results(root)
            .Where(album => Text(album, "wrapperType") == "collection" && Number(album, "collectionId") is not null)
            .Select(album => (
                Id: Number(album, "collectionId")!.Value,
                Tracks: Number(album, "trackCount") is { } count ? (int)count : 0,
                Year: Text(album, "releaseDate") is { Length: >= 4 } date ? date[..4] : null,
                Clean: Text(album, "collectionExplicitness") == "cleaned"))
            .OrderBy(album => album.Clean)
            .ThenBy(album => album.Tracks >= trackCount ? album.Tracks - trackCount : (trackCount - album.Tracks) * 3)
            .ThenByDescending(album => year is not null && album.Year == year)
            .Take(MostCandidates)
            .Select(album => album.Id)
            .ToList();

    /// <summary>An album lookup with its songs, as a release; null when it has no songs.</summary>
    public static MbRelease? Parse(JsonElement root)
    {
        var results = Results(root).ToList();
        var album = results.FirstOrDefault(result => Text(result, "wrapperType") == "collection");

        var songs =
            results
                .Where(result => Text(result, "wrapperType") == "track" && Text(result, "kind") == "song")
                .Select(song => (
                    Disc: Number(song, "discNumber") is { } disc ? (int)disc : 1,
                    Track: new MbTrack(Number(song, "trackNumber") is { } number ? (int)number : 0, Text(song, "trackName"), Text(song, "artistName"))))
                .Where(song => song.Track.Position > 0 && song.Track.Title.Length > 0)
                .ToList();

        if (album.ValueKind != JsonValueKind.Object || songs.Count == 0)
        {
            return null;
        }

        var media =
            songs.GroupBy(song => song.Disc)
                .OrderBy(disc => disc.Key)
                .Select(disc => new MbMedium(disc.Key, null, disc.Select(song => song.Track).OrderBy(track => track.Position).ToList()))
                .ToList();

        var genre = Text(album, "primaryGenreName");

        return new MbRelease(
            $"apple:{Number(album, "collectionId")}",
            AlbumName(Text(album, "collectionName")),
            Text(album, "artistName"),
            Text(album, "releaseDate") is { Length: >= 4 } date ? date[..4] : null,
            null,
            null,
            media)
        {
            Source = MusicAlbumSources.Apple,
            Link = Text(album, "collectionViewUrl") is { Length: > 0 } link ? WithoutQuery(link) : null,
            // "Music" is the store's shelf, not a genre.
            Genres = genre.Length > 0 && genre != "Music" ? [genre] : []
        };
    }

    /// <summary>The album as it's named on the record: the store adds " - EP" and " - Single".</summary>
    public static string AlbumName(string name) =>
        StoreTag().Replace(name.Trim(), string.Empty);

    // The store's links carry a tracking "?uo=4"; the page is the same without it.
    private static string WithoutQuery(string link) =>
        link.Split('?')[0];

    private async Task<JsonDocument?> GetAsync(string url, string? cacheName, MusicLookupAnswer? answer, CancellationToken cancellationToken)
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
                // Asked of iTunes again below.
            }
        }

        await ITunesPace.Gate.WaitAsync(cancellationToken);

        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var wait = ITunesPace.LastUtc + Gap - DateTime.UtcNow;

                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, cancellationToken);
                }

                ITunesPace.LastUtc = DateTime.UtcNow;

                using var response = await _http.GetAsync(url, cancellationToken);

                // Too many requests: it says so with 403 or 429; waiting and asking again works.
                if (response.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests && attempt == 1)
                {
                    await Task.Delay(BusyWait, cancellationToken);

                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    AppLog.Warn($"iTunes answered {(int)response.StatusCode} for an album {(cacheName is null ? "search" : "lookup")}.");

                    if (answer is not null && (int)response.StatusCode is >= 500 or 403 or 429)
                    {
                        answer.Unanswered = true;
                    }

                    return null;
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
                        AppLog.Warn($"Couldn't keep iTunes's answer: {exception.Message}");
                    }
                }

                return document;
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException ||
                                          exception is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            AppLog.Warn($"Couldn't reach iTunes: {exception.Message}");

            if (exception is not JsonException && answer is not null)
            {
                answer.Unanswered = true;
            }

            return null;
        }
        finally
        {
            ITunesPace.Gate.Release();
        }
    }

    private static IEnumerable<JsonElement> Results(JsonElement root) =>
        root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array
            ? results.EnumerateArray()
            : [];

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() ?? string.Empty : string.Empty;

    private static long? Number(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    [GeneratedRegex(@"\s+-\s+(single|ep)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex StoreTag();
}
