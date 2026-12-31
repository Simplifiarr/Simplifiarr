using System.Text.Json;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Albums as Deezer lists them (free, no account): one of the Music tab's
/// other sources, for when MusicBrainz is down or hasn't got an album. It
/// has track lists with discs, years and genres, but none of MusicBrainz's ids.
/// </summary>
public sealed class DeezerMusicClient : IMusicAlbumSource
{
    private const string Api = "https://api.deezer.com";

    /// <summary>The most albums whose track lists are fetched for one search.</summary>
    private const int MostCandidates = 3;

    /// <summary>Deezer's "too many requests" error, sent with a 200.</summary>
    private const int QuotaError = 4;

    /// <summary>Album details change rarely, so they're kept this long; searches are always asked again.</summary>
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);

    // One request at a time across the app: it allows 50 every 5 seconds.
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static DateTime _lastUtc = DateTime.MinValue;

    private readonly HttpClient _http;
    private readonly string? _cacheFolder;

    public DeezerMusicClient(HttpClient http, IUpdateService updates, string? cacheFolder = null)
    {
        _http = http;
        _cacheFolder = cacheFolder ?? Path.Combine(AppPaths.DataDirectory, "deezer");
        _http.Timeout = TimeSpan.FromSeconds(20);

        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _http.DefaultRequestHeaders.UserAgent.ParseAdd($"Simplifiarr/{updates.CurrentVersion} ( https://github.com/{UpdateService.Repository} )");
        }
    }

    public string Name => MusicAlbumSources.Deezer;

    /// <summary>The least time between two requests.</summary>
    public TimeSpan Gap { get; set; } = TimeSpan.FromMilliseconds(150);

    /// <summary>How long to wait when it says it's had too many requests.</summary>
    public TimeSpan BusyWait { get; set; } = TimeSpan.FromSeconds(6);

    public async IAsyncEnumerable<MbRelease> FindReleasesAsync(
        string artist,
        string album,
        int trackCount,
        string? year,
        MusicLookupAnswer? answer = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (album.Trim().Length == 0)
        {
            yield break;
        }

        // Plain words: its artist:"" album:"" syntax misses many smaller
        // artists the plain search finds. Another artist's album with the
        // same name is turned away by the lookup's artist check.
        using var search = await GetAsync($"{Api}/search/album?q={Uri.EscapeDataString($"{artist} {album}".Trim())}&limit=15", null, answer, cancellationToken);

        var ids = search is null ? [] : Candidates(search.RootElement, trackCount, artist);

        foreach (var id in ids)
        {
            using var details = await GetAsync($"{Api}/album/{id}", $"album-{id}.json", answer, cancellationToken);

            if (details is null)
            {
                continue;
            }

            using var tracks = await GetAsync($"{Api}/album/{id}/tracks?limit=500", $"tracks-{id}.json", answer, cancellationToken);

            if (tracks is not null && Parse(details.RootElement, tracks.RootElement) is { } release)
            {
                yield return release;
            }
        }
    }

    /// <summary>
    /// The albums in a search answer worth a track list, likeliest first:
    /// by the folder's artist (a plain search also finds others' albums of
    /// that name), then about as many tracks (not fewer).
    /// </summary>
    public static List<long> Candidates(JsonElement root, int trackCount, string? artist = null) =>
        Data(root)
            .Where(album => Number(album, "id") is not null)
            .Select(album => (
                Id: Number(album, "id")!.Value,
                Tracks: Number(album, "nb_tracks") is { } count ? (int)count : 0,
                Artist: album.TryGetProperty("artist", out var by) && by.ValueKind == JsonValueKind.Object ? Text(by, "name") : string.Empty))
            .OrderByDescending(album => string.IsNullOrWhiteSpace(artist) || MusicAnalyzer.NameMatches(album.Artist, artist) || MusicAnalyzer.NameMatches(artist, album.Artist))
            .ThenBy(album => album.Tracks >= trackCount ? album.Tracks - trackCount : (trackCount - album.Tracks) * 3)
            .Take(MostCandidates)
            .Select(album => album.Id)
            .ToList();

    /// <summary>An album and its track list, as a release; null when it has no tracks.</summary>
    public static MbRelease? Parse(JsonElement album, JsonElement tracks)
    {
        if (album.ValueKind != JsonValueKind.Object || Number(album, "id") is not { } id)
        {
            return null;
        }

        var songs =
            Data(tracks)
                .Select(song => (
                    Disc: Number(song, "disk_number") is { } disc and > 0 ? (int)disc : 1,
                    Track: new MbTrack(
                        Number(song, "track_position") is { } number ? (int)number : 0,
                        Text(song, "title"),
                        song.TryGetProperty("artist", out var by) && by.ValueKind == JsonValueKind.Object ? Text(by, "name") : string.Empty)))
                .Where(song => song.Track.Position > 0 && song.Track.Title.Length > 0)
                .ToList();

        if (songs.Count == 0)
        {
            return null;
        }

        var media =
            songs.GroupBy(song => song.Disc)
                .OrderBy(disc => disc.Key)
                .Select(disc => new MbMedium(disc.Key, null, disc.Select(song => song.Track).OrderBy(track => track.Position).ToList()))
                .ToList();

        var genres =
            album.TryGetProperty("genres", out var listed) && Data(listed).ToList() is { Count: > 0 } named
                ? named.Select(genre => Text(genre, "name")).Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : [];

        return new MbRelease(
            $"deezer:{id}",
            Text(album, "title"),
            album.TryGetProperty("artist", out var artist) && artist.ValueKind == JsonValueKind.Object ? Text(artist, "name") : string.Empty,
            Text(album, "release_date") is { Length: >= 4 } date && date[..4] != "0000" ? date[..4] : null,
            null,
            null,
            media)
        {
            Source = MusicAlbumSources.Deezer,
            Link = Text(album, "link") is { Length: > 0 } link ? link : $"https://www.deezer.com/album/{id}",
            Genres = genres,
            Barcode = Text(album, "upc") is { Length: > 0 } upc ? upc : null
        };
    }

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
                // Asked of Deezer again below.
            }
        }

        await Gate.WaitAsync(cancellationToken);

        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var wait = _lastUtc + Gap - DateTime.UtcNow;

                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, cancellationToken);
                }

                _lastUtc = DateTime.UtcNow;

                using var response = await _http.GetAsync(url, cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests && attempt == 1)
                    {
                        await Task.Delay(BusyWait, cancellationToken);

                        continue;
                    }

                    AppLog.Warn($"Deezer answered {(int)response.StatusCode} for an album {(cacheName is null ? "search" : "lookup")}.");

                    if (answer is not null && (int)response.StatusCode is >= 500 or 429)
                    {
                        answer.Unanswered = true;
                    }

                    return null;
                }

                var text = await response.Content.ReadAsStringAsync(cancellationToken);
                var document = JsonDocument.Parse(text);

                // Its errors come with a 200: too many requests is worth one
                // more try; "no data" is an answer (it hasn't got it).
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("error", out var error))
                {
                    var code = Number(error, "code");
                    document.Dispose();

                    if (code == QuotaError && attempt == 1)
                    {
                        await Task.Delay(BusyWait, cancellationToken);

                        continue;
                    }

                    if (code == QuotaError && answer is not null)
                    {
                        answer.Unanswered = true;
                    }

                    if (code != 800)
                    {
                        AppLog.Warn($"Deezer answered \"{Text(error, "message")}\" for an album {(cacheName is null ? "search" : "lookup")}.");
                    }

                    return null;
                }

                if (cached is not null)
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
                        await File.WriteAllTextAsync(cached, text, cancellationToken);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        AppLog.Warn($"Couldn't keep Deezer's answer: {exception.Message}");
                    }
                }

                return document;
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException ||
                                          exception is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            AppLog.Warn($"Couldn't reach Deezer: {exception.Message}");

            if (exception is not JsonException && answer is not null)
            {
                answer.Unanswered = true;
            }

            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static IEnumerable<JsonElement> Data(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? data.EnumerateArray()
            : [];

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() ?? string.Empty : string.Empty;

    private static long? Number(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}
