using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services;

/// <summary>
/// qBittorrent's Web API (v2). Works with or without a login: with
/// "Bypass authentication for clients on localhost" on, no username is
/// needed; otherwise Simplifiarr logs in and logs in again whenever the
/// session runs out.
/// </summary>
public class QbittorrentClient : ITorrentClient
{
    // One login per address and user, shared by every request.
    private static readonly ConcurrentDictionary<string, string> Sessions = new(StringComparer.OrdinalIgnoreCase);

    private readonly HttpClient _httpClient;
    private readonly ISettingsService _settingsService;

    public QbittorrentClient(
        HttpClient httpClient,
        ISettingsService settingsService)
    {
        _httpClient = httpClient;
        _settingsService = settingsService;
    }

    public string Name => "qBittorrent";

    // Tested on qBittorrent 5.3: pointing a torrent at a folder that
    // already holds its files keeps them, moves the rest, and needs a
    // recheck afterwards.
    public TorrentClientCapabilities Capabilities { get; } =
        new()
        {
            CanExportTorrentFiles = true,
            CanAddTorrents = true,
            CanRelocate = true,
            RelocateKeepsExistingFiles = true,
            HasCategories = true
        };

    // ------------------------------------------------------------ reading

    public async Task<List<TorrentRecord>> GetTorrentsAsync() =>
        await TryGetTorrentsAsync() ?? [];

    public async Task<TorrentClientLayout?> GetLayoutAsync()
    {
        try
        {
            var preferences = await GetStringAsync("/api/v2/app/preferences");
            var categories = await GetStringAsync("/api/v2/torrents/categories");

            if (preferences is null || categories is null)
            {
                return null;
            }

            using var prefs = JsonDocument.Parse(preferences);
            using var cats = JsonDocument.Parse(categories);

            var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var category in cats.RootElement.EnumerateObject())
            {
                folders[category.Name] =
                    category.Value.TryGetProperty("savePath", out var path) ? path.GetString() ?? string.Empty : string.Empty;
            }

            return new TorrentClientLayout(
                prefs.RootElement.TryGetProperty("save_path", out var save) ? save.GetString() ?? string.Empty : string.Empty,
                folders)
            {
                // Torrents Radarr and Sonarr add go by these defaults.
                IgnoresCategoryFolders = IsOff("auto_tmm_enabled") && IsOff("use_category_paths_in_manual_mode"),
                MovesWithCategory = IsOn("auto_tmm_enabled") && IsOn("torrent_changed_tmm_enabled")
            };

            bool IsOn(string setting) => prefs.RootElement.TryGetProperty(setting, out var value) && value.ValueKind == JsonValueKind.True;
            bool IsOff(string setting) => prefs.RootElement.TryGetProperty(setting, out var value) && value.ValueKind == JsonValueKind.False;
        }
        catch (Exception exception) when (IsConnectionProblem(exception) || exception is JsonException)
        {
            Utilities.AppLog.Warn("Couldn't read qBittorrent's folders and categories.", exception);

            return null;
        }
    }

    // Set to relocate torrents when its default folder changes, qBittorrent
    // would move every automatically managed one to the new drive. That's
    // turned off while the folder changes, then put back.
    public async Task<string?> SetDefaultSavePathAsync(string path)
    {
        bool relocates;

        try
        {
            if (await GetStringAsync("/api/v2/app/preferences") is not { } preferences)
            {
                return "Couldn't read qBittorrent's settings, so nothing was changed.";
            }

            using var prefs = JsonDocument.Parse(preferences);

            relocates = prefs.RootElement.TryGetProperty(RelocateSetting, out var value) && value.ValueKind == JsonValueKind.True;
        }
        catch (Exception exception) when (IsConnectionProblem(exception) || exception is JsonException)
        {
            return $"Couldn't read qBittorrent's settings, so nothing was changed: {exception.Message}";
        }

        if (!relocates)
        {
            return await SetPreferencesAsync(new() { ["save_path"] = path });
        }

        if (await SetPreferencesAsync(new() { [RelocateSetting] = false, ["save_path"] = path }) is { } problem)
        {
            return problem;
        }

        return await SetPreferencesAsync(new() { [RelocateSetting] = true }) is { } notRestored
            ? $"The folder was changed, but \"When Default Save Path changed\" in qBittorrent's options is now \"Switch affected torrents to Manual Mode\" and couldn't be put back to \"Relocate affected torrents\": {notRestored}"
            : null;
    }

    public Task<string?> CreateCategoryAsync(string name, string folder) =>
        PostFormAsync(["/api/v2/torrents/createCategory"], new() { ["category"] = name, ["savePath"] = folder });

    // Only new torrents follow this: the ones already there stay put.
    public Task<string?> UseCategoryFoldersAsync() =>
        SetPreferencesAsync(new() { ["use_category_paths_in_manual_mode"] = true });

    private const string RelocateSetting = "save_path_changed_tmm_enabled";

    private Task<string?> SetPreferencesAsync(Dictionary<string, object> preferences) =>
        PostFormAsync(
            ["/api/v2/app/setPreferences"],
            new() { ["json"] = JsonSerializer.Serialize(preferences) });

    public async Task<List<TorrentRecord>?> TryGetTorrentsAsync()
    {
        try
        {
            var json = await GetStringAsync("/api/v2/torrents/info");

            if (json is null)
            {
                return null;
            }

            using var document = JsonDocument.Parse(json);

            return document.RootElement
                .EnumerateArray()
                .Select(torrent =>
                {
                    var state = GetString(torrent, "state");

                    return new TorrentRecord
                    {
                        TorrentHash = GetString(torrent, "hash"),
                        Name = GetString(torrent, "name"),
                        Category = GetString(torrent, "category"),
                        SavePath = GetString(torrent, "save_path"),
                        ContentPath = GetString(torrent, "content_path"),
                        State = state,
                        Status = MapState(state),
                        SizeBytes = GetLong(torrent, "size"),
                        Progress = torrent.TryGetProperty("progress", out var progress) && progress.ValueKind == JsonValueKind.Number
                            ? progress.GetDouble()
                            : 0,
                        Tracker = GetString(torrent, "tracker"),
                        SeedsConnected = (int)GetLong(torrent, "num_seeds"),
                        SeedsInSwarm = (int)GetLong(torrent, "num_complete"),
                        LeechersConnected = (int)GetLong(torrent, "num_leechs"),
                        LeechersInSwarm = (int)GetLong(torrent, "num_incomplete"),
                        DownloadSpeed = GetLong(torrent, "dlspeed"),
                        Ratio = torrent.TryGetProperty("ratio", out var ratio) && ratio.ValueKind == JsonValueKind.Number ? ratio.GetDouble() : 0,
                        SeedingTime = TimeSpan.FromSeconds(GetLong(torrent, "seeding_time")),
                        // Its own limits or the global ones, whichever it uses; below 0 is none.
                        SeedRatioLimit = torrent.TryGetProperty("max_ratio", out var maxRatio) && maxRatio.ValueKind == JsonValueKind.Number && maxRatio.GetDouble() >= 0 ? maxRatio.GetDouble() : null,
                        SeedTimeLimit = GetLong(torrent, "max_seeding_time") is >= 0 and var minutes && torrent.TryGetProperty("max_seeding_time", out _) ? TimeSpan.FromMinutes(minutes) : null,
                        Tags = GetString(torrent, "tags"),
                        IsPrivate = torrent.TryGetProperty("private", out var isPrivate) && isPrivate.ValueKind is JsonValueKind.True or JsonValueKind.False ? isPrivate.GetBoolean() : null,
                        LimitsNeedBoth = GetString(torrent, "share_limits_mode") == "MatchAll",
                        // qBittorrent says 8640000 (100 days) when it can't tell.
                        TimeLeft = GetLong(torrent, "eta") is > 0 and < 8640000 and var eta ? TimeSpan.FromSeconds(eta) : null,
                        InfoHashV1 = GetString(torrent, "infohash_v1"),
                        InfoHashV2 = GetString(torrent, "infohash_v2")
                    };
                })
                .ToList();
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            return null;
        }
    }

    public async Task<byte[]?> GetTorrentExportBytesAsync(
        string torrentHash)
    {
        try
        {
            using var response =
                await SendAsync(HttpMethod.Get, $"/api/v2/torrents/export?hash={Uri.EscapeDataString(torrentHash)}");

            return response is { IsSuccessStatusCode: true }
                ? await response.Content.ReadAsByteArrayAsync()
                : null;
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            return null;
        }
    }

    public async Task<List<TorrentContentFile>?> GetTorrentFilesAsync(
        string torrentHash)
    {
        try
        {
            var json =
                await GetStringAsync($"/api/v2/torrents/files?hash={Uri.EscapeDataString(torrentHash)}");

            if (json is null)
            {
                return null;
            }

            using var document = JsonDocument.Parse(json);

            return document.RootElement
                .EnumerateArray()
                .Select(file =>
                    new TorrentContentFile(
                        // qBittorrent always uses "/" here.
                        GetString(file, "name").Replace('/', Path.DirectorySeparatorChar),
                        GetLong(file, "size"),
                        file.TryGetProperty("progress", out var progress) && progress.TryGetDouble(out var done) ? done : 1))
                .ToList();
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            return null;
        }
    }

    public async Task<List<TorrentTracker>?> GetTrackersAsync(
        string torrentHash)
    {
        try
        {
            var json =
                await GetStringAsync($"/api/v2/torrents/trackers?hash={Uri.EscapeDataString(torrentHash)}");

            if (json is null)
            {
                return null;
            }

            using var document = JsonDocument.Parse(json);

            return document.RootElement
                .EnumerateArray()
                // DHT, PeX and LSD are listed as "** [DHT] **" and so on.
                .Where(tracker => !GetString(tracker, "url").StartsWith("**", StringComparison.Ordinal))
                .Select(tracker =>
                    new TorrentTracker(
                        GetString(tracker, "url"),
                        // 0 disabled, 1 not contacted yet, 2 working, 3 updating, 4 not working.
                        GetLong(tracker, "status") != 4,
                        GetString(tracker, "msg")))
                .ToList();
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            return null;
        }
    }

    /// <summary>qBittorrent's states in Simplifiarr's words.</summary>
    public static TorrentStatus MapState(
        string state) =>
        state switch
        {
            "uploading" or "stalledUP" or "forcedUP" => TorrentStatus.Seeding,
            "downloading" or "stalledDL" or "forcedDL" => TorrentStatus.Downloading,
            // qBittorrent 5 says "stopped", 4 said "paused".
            "stoppedUP" or "stoppedDL" or "pausedUP" or "pausedDL" => TorrentStatus.Stopped,
            "queuedUP" or "queuedDL" => TorrentStatus.Queued,
            "metaDL" or "forcedMetaDL" or "allocating" => TorrentStatus.Preparing,
            "checkingUP" or "checkingDL" or "checkingResumeData" => TorrentStatus.Checking,
            "moving" => TorrentStatus.Moving,
            "error" or "missingFiles" => TorrentStatus.Error,
            _ => TorrentStatus.Unknown
        };

    // ------------------------------------------------------------ changing

    public async Task<TorrentAddResult> AddTorrentAsync(
        byte[] torrentBytes,
        string savePath)
    {
        try
        {
            using var response =
                await SendAsync(HttpMethod.Post, "/api/v2/torrents/add", () =>
                {
                    var content = new MultipartFormDataContent();

                    var file = new ByteArrayContent(torrentBytes);
                    file.Headers.ContentType = new MediaTypeHeaderValue("application/x-bittorrent");

                    content.Add(file, "torrents", "cross-seed.torrent");
                    content.Add(new StringContent(savePath), "savepath");

                    // qBittorrent renamed "paused" to "stopped" in v5 - send
                    // both so this works with either. An unknown field is
                    // simply ignored.
                    content.Add(new StringContent("true"), "paused");
                    content.Add(new StringContent("true"), "stopped");
                    content.Add(new StringContent("false"), "skip_checking");

                    return content;
                });

            if (response is null)
            {
                return new TorrentAddResult { Success = false, ErrorMessage = "qBittorrent's address isn't set (see Settings)." };
            }

            var body = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                return new TorrentAddResult
                {
                    Success = false,
                    ErrorMessage = $"qBittorrent returned HTTP {(int)response.StatusCode} {response.ReasonPhrase}: {body}".Trim()
                };
            }

            // qBittorrent answers 200 "Fails." when it refuses a torrent -
            // usually because the same torrent is already in it.
            return body.Trim().Equals("Fails.", StringComparison.OrdinalIgnoreCase)
                ? new TorrentAddResult { Success = false, ErrorMessage = "qBittorrent refused the torrent (usually because it's already in the client)." }
                : new TorrentAddResult { Success = true };
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            return new TorrentAddResult { Success = false, ErrorMessage = exception.Message };
        }
    }

    public Task<TorrentAddResult> DownloadTorrentAsync(
        byte[] torrentBytes,
        string savePath,
        string tag) =>
        StartDownloadAsync(torrentBytes, null, savePath, tag);

    public Task<TorrentAddResult> DownloadMagnetAsync(
        string magnet,
        string savePath,
        string tag) =>
        StartDownloadAsync(null, magnet, savePath, tag);

    private async Task<TorrentAddResult> StartDownloadAsync(
        byte[]? torrentBytes,
        string? magnet,
        string savePath,
        string tag)
    {
        try
        {
            using var response =
                await SendAsync(HttpMethod.Post, "/api/v2/torrents/add", () =>
                {
                    var content = new MultipartFormDataContent();

                    if (torrentBytes is not null)
                    {
                        var file = new ByteArrayContent(torrentBytes);
                        file.Headers.ContentType = new MediaTypeHeaderValue("application/x-bittorrent");

                        content.Add(file, "torrents", "download.torrent");
                    }
                    else
                    {
                        content.Add(new StringContent(magnet!), "urls");
                    }

                    content.Add(new StringContent(savePath), "savepath");
                    content.Add(new StringContent(tag), "tags");
                    content.Add(new StringContent("false"), "paused");
                    content.Add(new StringContent("false"), "stopped");

                    return content;
                });

            if (response is null)
            {
                return new TorrentAddResult { Success = false, ErrorMessage = "qBittorrent's address isn't set (see Settings)." };
            }

            var body = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                return new TorrentAddResult
                {
                    Success = false,
                    ErrorMessage = $"qBittorrent returned HTTP {(int)response.StatusCode} {response.ReasonPhrase}: {body}".Trim()
                };
            }

            return body.Trim().Equals("Fails.", StringComparison.OrdinalIgnoreCase)
                ? new TorrentAddResult { Success = false, ErrorMessage = "qBittorrent refused the torrent (usually because it's already in the client)." }
                : new TorrentAddResult { Success = true };
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            return new TorrentAddResult { Success = false, ErrorMessage = exception.Message };
        }
    }

    // qBittorrent 5 renamed pause/resume to stop/start; try the new name
    // first and fall back for older versions.
    public Task<string?> StopTorrentAsync(
        string torrentHash) =>
        PostFormAsync(["/api/v2/torrents/stop", "/api/v2/torrents/pause"], new() { ["hashes"] = torrentHash });

    public Task<string?> StartTorrentAsync(
        string torrentHash) =>
        PostFormAsync(["/api/v2/torrents/start", "/api/v2/torrents/resume"], new() { ["hashes"] = torrentHash });

    public Task<string?> SetLocationAsync(
        string torrentHash,
        string location) =>
        PostFormAsync(["/api/v2/torrents/setLocation"], new() { ["hashes"] = torrentHash, ["location"] = location });

    public Task<string?> RecheckTorrentAsync(
        string torrentHash) =>
        PostFormAsync(["/api/v2/torrents/recheck"], new() { ["hashes"] = torrentHash });

    public Task<string?> AddTagAsync(
        string torrentHash,
        string tag) =>
        PostFormAsync(["/api/v2/torrents/addTags"], new() { ["hashes"] = torrentHash, ["tags"] = tag });

    public Task<string?> RemoveTorrentAsync(
        string torrentHash,
        bool deleteFiles) =>
        PostFormAsync(
            ["/api/v2/torrents/delete"],
            new() { ["hashes"] = torrentHash, ["deleteFiles"] = deleteFiles ? "true" : "false" });

    private async Task<string?> PostFormAsync(
        string[] paths,
        Dictionary<string, string> form)
    {
        try
        {
            foreach (var path in paths)
            {
                using var response =
                    await SendAsync(HttpMethod.Post, path, () => new FormUrlEncodedContent(form));

                if (response is null)
                {
                    return "qBittorrent's address isn't set (see Settings).";
                }

                // An older qBittorrent doesn't know the newer name.
                if (response.StatusCode == HttpStatusCode.NotFound && path != paths[^1])
                {
                    continue;
                }

                if (response.IsSuccessStatusCode)
                {
                    return null;
                }

                var body = await response.Content.ReadAsStringAsync();

                return $"qBittorrent returned HTTP {(int)response.StatusCode} {response.ReasonPhrase} {body}".Trim();
            }

            return "qBittorrent didn't recognise the request.";
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            return $"Couldn't reach qBittorrent: {exception.Message}";
        }
    }

    // ----------------------------------------------------------- connecting

    public async Task<string?> TestConnectionAsync(
        string url,
        string username,
        string password)
    {
        if (!TryGetBaseUri(url, out var baseUri))
        {
            return "That isn't a valid address. It should look like http://localhost:8080";
        }

        try
        {
            var connection = new Connection(baseUri, username, password);

            // Always try the login given, never a session remembered from
            // an earlier one.
            if (connection.HasLogin && !await LogInAsync(connection))
            {
                return "qBittorrent didn't accept that username and password.";
            }

            using var response = await SendOnceAsync(connection, HttpMethod.Get, "/api/v2/app/version", null);

            if (response.IsSuccessStatusCode)
            {
                return null;
            }

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                return string.IsNullOrWhiteSpace(username)
                    ? "qBittorrent asks for a login. Enter its Web UI username and password, or turn on \"Bypass authentication for clients on localhost\" in its Web UI options."
                    : "qBittorrent didn't accept that username and password.";
            }

            return $"qBittorrent answered HTTP {(int)response.StatusCode} {response.ReasonPhrase}. Check the address is its Web UI.";
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            return $"Couldn't reach qBittorrent at that address: {exception.Message}";
        }
    }

    private sealed record Connection(Uri BaseUri, string Username, string Password)
    {
        public string SessionKey => $"{BaseUri}|{Username}";

        public bool HasLogin => !string.IsNullOrWhiteSpace(Username);
    }

    private async Task<string?> GetStringAsync(
        string path)
    {
        using var response = await SendAsync(HttpMethod.Get, path);

        if (response is null)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>Sends with the saved settings; null when no address is set.</summary>
    private async Task<HttpResponseMessage?> SendAsync(
        HttpMethod method,
        string path,
        Func<HttpContent>? content = null)
    {
        var settings = await _settingsService.GetSettingsAsync();

        if (!TryGetBaseUri(settings.TorrentClientUrl, out var baseUri))
        {
            return null;
        }

        return await SendAsync(
            new Connection(baseUri, settings.TorrentClientUsername, settings.TorrentClientPassword),
            method,
            path,
            content);
    }

    // Sends with the current session; if qBittorrent says "log in first"
    // and there's a login to give, logs in and sends once more.
    private async Task<HttpResponseMessage> SendAsync(
        Connection connection,
        HttpMethod method,
        string path,
        Func<HttpContent>? content)
    {
        var response = await SendOnceAsync(connection, method, path, content);

        if (response.StatusCode != HttpStatusCode.Forbidden || !connection.HasLogin)
        {
            return response;
        }

        response.Dispose();

        await LogInAsync(connection);

        return await SendOnceAsync(connection, method, path, content);
    }

    private async Task<HttpResponseMessage> SendOnceAsync(
        Connection connection,
        HttpMethod method,
        string path,
        Func<HttpContent>? content)
    {
        // Relative to the address, so one behind a reverse proxy
        // (http://server/qbittorrent/) keeps its folder.
        var request = new HttpRequestMessage(method, new Uri(connection.BaseUri, path.TrimStart('/')));

        if (content is not null)
        {
            request.Content = content();
        }

        if (Sessions.TryGetValue(connection.SessionKey, out var session))
        {
            request.Headers.Add("Cookie", $"SID={session}");
        }

        // While it refuses connections, every page asking would only fail
        // again and fill the log: wait a little before trying it again.
        if (DateTime.UtcNow < _retryAfterUtc)
        {
            request.Dispose();

            throw new HttpRequestException("qBittorrent isn't answering.");
        }

        using (request)
        {
            try
            {
                var response = await _httpClient.SendAsync(request);

                NotAnsweringSinceUtc = null;

                return response;
            }
            catch (HttpRequestException exception) when (exception.InnerException is System.Net.Sockets.SocketException)
            {
                NotAnsweringSinceUtc ??= DateTime.UtcNow;
                _retryAfterUtc = DateTime.UtcNow + RetryPause;

                throw;
            }
        }
    }

    /// <summary>How long to wait after a refused connection before asking again.</summary>
    public static TimeSpan RetryPause { get; set; } = TimeSpan.FromSeconds(30);

    private static DateTime _retryAfterUtc;

    /// <summary>
    /// When qBittorrent started refusing connections, or null while it
    /// answers. Home shows it as "qBittorrent isn't answering".
    /// </summary>
    public static DateTime? NotAnsweringSinceUtc { get; private set; }

    /// <summary>True when qBittorrent accepted the login.</summary>
    private async Task<bool> LogInAsync(
        Connection connection)
    {
        Sessions.TryRemove(connection.SessionKey, out _);

        using var request =
            new HttpRequestMessage(HttpMethod.Post, new Uri(connection.BaseUri, "api/v2/auth/login"))
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["username"] = connection.Username,
                    ["password"] = connection.Password
                })
            };

        // qBittorrent checks the request comes from its own address.
        request.Headers.Referrer = connection.BaseUri;

        using var response = await _httpClient.SendAsync(request);

        if (!response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            return false;
        }

        foreach (var cookie in cookies)
        {
            var pair = cookie.Split(';', 2)[0].Trim();

            if (pair.StartsWith("SID=", StringComparison.OrdinalIgnoreCase))
            {
                Sessions[connection.SessionKey] = pair[4..];

                return true;
            }
        }

        return false;
    }

    private static bool TryGetBaseUri(
        string? url,
        out Uri baseUri)
    {
        baseUri = null!;

        return !string.IsNullOrWhiteSpace(url) &&
               Uri.TryCreate(url.Trim().TrimEnd('/') + "/", UriKind.Absolute, out baseUri!) &&
               baseUri.Scheme is "http" or "https";
    }

    private static bool IsConnectionProblem(
        Exception exception) =>
        exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or IOException;

    private static string GetString(
        JsonElement element,
        string propertyName) =>
        element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? string.Empty
            : string.Empty;

    private static long GetLong(
        JsonElement element,
        string propertyName) =>
        element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.Number
            ? property.GetInt64()
            : 0;
}
