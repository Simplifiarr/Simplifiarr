using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>A movie in Radarr or a show in Sonarr, found by its folder.</summary>
public sealed record ArrItem(
    string Source,
    int Id,
    string Title,
    string Path,
    int? Year = null,
    bool Monitored = false,
    bool Upcoming = false,
    bool Airing = false,
    DateTime? AddedUtc = null,
    int FilesOnRecord = 0);

/// <summary>A file Radarr or Sonarr says it has, on disk or not, and what is in it.</summary>
public sealed record ArrRecordedFile(
    string RelativePath,
    long SizeBytes,
    int? Season,
    IReadOnlyList<int> Episodes,
    IReadOnlyList<DateOnly> AirDates)
{
    /// <summary>"S01E02", or the file's name for a movie.</summary>
    public string Label =>
        Season is { } season && Episodes.Count > 0
            ? $"S{season:00}" + string.Concat(Episodes.Order().Select(episode => $"E{episode:00}"))
            : System.IO.Path.GetFileName(RelativePath.Replace('\\', '/'));
}

/// <summary>
/// Finds which Radarr movie or Sonarr show owns a folder, and tells it the
/// folder has moved. Radarr and Sonarr are told not to move anything
/// themselves: Simplifiarr has already moved the files.
/// </summary>
public interface IArrPathService
{
    /// <summary>True when the app for this kind (movies: Radarr, TV: Sonarr) is set up.</summary>
    Task<bool> IsSetUpAsync(string kind);

    /// <summary>
    /// Null when the app isn't set up or nothing in it uses this folder.
    /// When nothing uses it exactly, an item whose own folder is gone and
    /// has the same name counts (it was moved without telling the app).
    /// </summary>
    Task<ArrItem?> FindByFolderAsync(string kind, string folderPath);

    /// <summary>Every movie (Radarr) or show (Sonarr). Empty when not set up.</summary>
    Task<IReadOnlyList<ArrItem>> GetAllAsync(string kind);

    /// <summary>The app's own root folders. Empty when not set up.</summary>
    Task<IReadOnlyList<string>> GetRootFoldersAsync(string kind);

    /// <summary>Points the item at its new folder. Null on success, otherwise why not.</summary>
    Task<string?> SetFolderAsync(string kind, ArrItem item, string newFolderPath, string newLibraryPath);

    /// <summary>Removes the item from the app without touching its files. Null on success.</summary>
    Task<string?> RemoveAsync(string kind, ArrItem item);

    /// <summary>Asks the app to look at the item's files again. Failure is not an error.</summary>
    Task RescanAsync(string kind, ArrItem item);

    /// <summary>
    /// The files the app says this item has, whether or not they are on
    /// disk. Throws when the app can't be asked. Movies and TV only.
    /// </summary>
    Task<IReadOnlyList<ArrRecordedFile>> GetRecordedFilesAsync(string kind, ArrItem item) =>
        Task.FromResult<IReadOnlyList<ArrRecordedFile>>([]);

    /// <summary>
    /// Has the app look at the item's files again and waits until it has.
    /// False when it couldn't be asked, failed or took too long.
    /// </summary>
    async Task<bool> RescanAndWaitAsync(string kind, ArrItem item)
    {
        await RescanAsync(kind, item);

        return true;
    }

    /// <summary>How music folders are named: Lidarr's naming settings, or its defaults when Lidarr isn't set up or doesn't answer.</summary>
    Task<MusicLayout> GetMusicLayoutAsync() => Task.FromResult(MusicLayout.Default);
}

public class ArrPathService : IArrPathService
{
    private readonly HttpClient _http;
    private readonly ISettingsService _settings;

    public ArrPathService(HttpClient http, ISettingsService settings)
    {
        _http = http;
        _settings = settings;
    }

    /// <summary>One app's API: Lidarr's is version 1 and calls its title "artistName".</summary>
    private sealed record App(string Name, string Url, string Key, string Resource, string RefreshCommand, string IdField, string Api = "v3", string TitleField = "title");

    private async Task<App?> AppForAsync(string kind)
    {
        var settings = await _settings.GetSettingsAsync();

        var app =
            kind switch
            {
                StorageKinds.Movies => new App("Radarr", settings.RadarrUrl, settings.RadarrApiKey, "movie", "RefreshMovie", "movieIds"),
                StorageKinds.Tv => new App("Sonarr", settings.SonarrUrl, settings.SonarrApiKey, "series", "RefreshSeries", "seriesId"),
                StorageKinds.Music => new App("Lidarr", settings.LidarrUrl, settings.LidarrApiKey, "artist", "RefreshArtist", "artistId", "v1", "artistName"),
                _ => null
            };

        return app is null || string.IsNullOrWhiteSpace(app.Url) || string.IsNullOrWhiteSpace(app.Key)
            ? null
            : app;
    }

    public async Task<bool> IsSetUpAsync(string kind) =>
        await AppForAsync(kind) is not null;

    public async Task<ArrItem?> FindByFolderAsync(string kind, string folderPath)
    {
        var items = await GetAllAsync(kind);

        return items.FirstOrDefault(item => SamePath(item.Path, folderPath))
               ?? FindStale(items, folderPath, Directory.Exists);
    }

    /// <summary>
    /// The one item named like this folder whose own folder no longer
    /// exists, or null when there is none or more than one.
    /// </summary>
    public static ArrItem? FindStale(IEnumerable<ArrItem> items, string folderPath, Func<string, bool> folderExists)
    {
        var name = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(folderPath));

        var matches =
            items
                .Where(item => string.Equals(
                    System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(item.Path.Replace('/', '\\'))),
                    name,
                    StringComparison.OrdinalIgnoreCase))
                .Where(item => !folderExists(item.Path))
                .ToList();

        return matches.Count == 1 ? matches[0] : null;
    }

    public async Task<IReadOnlyList<string>> GetRootFoldersAsync(string kind)
    {
        if (await AppForAsync(kind) is not { } app)
        {
            return [];
        }

        using var response = await SendAsync(app, HttpMethod.Get, $"/api/{app.Api}/rootfolder");

        if (!response.IsSuccessStatusCode)
        {
            return [];
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        return document.RootElement.EnumerateArray()
            .Select(entry => entry.TryGetProperty("path", out var path) ? path.GetString() : null)
            .OfType<string>()
            .ToList();
    }

    public async Task<IReadOnlyList<ArrItem>> GetAllAsync(string kind)
    {
        if (await AppForAsync(kind) is not { } app)
        {
            return [];
        }

        using var response = await SendAsync(app, HttpMethod.Get, $"/api/{app.Api}/{app.Resource}");

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"{app.Name} answered {(int)response.StatusCode} when asked for its list.");
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        var items = new List<ArrItem>();

        foreach (var entry in document.RootElement.EnumerateArray())
        {
            var path = entry.TryGetProperty("path", out var value) ? value.GetString() : null;

            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            items.Add(
                new ArrItem(
                    app.Name,
                    entry.GetProperty("id").GetInt32(),
                    entry.TryGetProperty(app.TitleField, out var title) ? title.GetString() ?? string.Empty : string.Empty,
                    path,
                    entry.TryGetProperty("year", out var year) && year.ValueKind == JsonValueKind.Number && year.GetInt32() > 0
                        ? year.GetInt32()
                        : null,
                    entry.TryGetProperty("monitored", out var monitored) && monitored.ValueKind == JsonValueKind.True,
                    // Not out yet: there is nothing to have on disk.
                    entry.TryGetProperty("status", out var status) &&
                    status.GetString() is "tba" or "announced" or "inCinemas" or "upcoming",
                    // A show with new episodes still coming.
                    status.ValueKind == JsonValueKind.String && status.GetString() == "continuing",
                    entry.TryGetProperty("added", out var added) && added.ValueKind == JsonValueKind.String &&
                    DateTime.TryParse(added.GetString(), null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var addedUtc)
                        ? addedUtc
                        : null,
                    FilesOnRecord(entry)));
        }

        return items;
    }

    // Sonarr counts a show's files; Radarr says whether the movie has one.
    private static int FilesOnRecord(JsonElement entry)
    {
        if (entry.TryGetProperty("statistics", out var statistics) && statistics.ValueKind == JsonValueKind.Object &&
            Number(statistics, "episodeFileCount") is > 0 and var episodes)
        {
            return episodes;
        }

        return entry.TryGetProperty("hasFile", out var hasFile) && hasFile.ValueKind == JsonValueKind.True ? 1 : 0;
    }

    private static int Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : 0;

    public async Task<IReadOnlyList<ArrRecordedFile>> GetRecordedFilesAsync(string kind, ArrItem item)
    {
        if (kind is not (StorageKinds.Movies or StorageKinds.Tv) || await AppForAsync(kind) is not { } app)
        {
            return [];
        }

        async Task<JsonDocument> Read(string relative)
        {
            using var response = await SendAsync(app, HttpMethod.Get, relative);

            return response.IsSuccessStatusCode
                ? JsonDocument.Parse(await response.Content.ReadAsStringAsync())
                : throw new HttpRequestException($"{app.Name} answered {(int)response.StatusCode} when asked for the files of {item.Title}.");
        }

        using var files = await Read(kind == StorageKinds.Tv ? $"/api/v3/episodefile?seriesId={item.Id}" : $"/api/v3/moviefile?movieId={item.Id}");
        using var episodes = kind == StorageKinds.Tv ? await Read($"/api/v3/episode?seriesId={item.Id}") : null;

        // One file can hold several episodes.
        var byFile =
            (episodes is null ? [] : episodes.RootElement.EnumerateArray().ToList())
                .Where(episode => Number(episode, "episodeFileId") > 0)
                .ToLookup(episode => Number(episode, "episodeFileId"));

        return files.RootElement.EnumerateArray()
            .Select(file =>
            {
                var held = byFile[Number(file, "id")].ToList();

                return new ArrRecordedFile(
                    file.TryGetProperty("relativePath", out var path) && path.ValueKind == JsonValueKind.String ? path.GetString()! : string.Empty,
                    file.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number ? size.GetInt64() : 0,
                    kind == StorageKinds.Tv ? Number(file, "seasonNumber") : null,
                    held.Select(episode => Number(episode, "episodeNumber")).ToList(),
                    held.Select(episode => episode.TryGetProperty("airDate", out var aired) && aired.ValueKind == JsonValueKind.String &&
                                           DateOnly.TryParseExact(aired.GetString(), "yyyy-MM-dd", out var date) ? date : (DateOnly?)null)
                        .OfType<DateOnly>()
                        .ToList());
            })
            .ToList();
    }

    /// <summary>How long a rescan may take before it counts as not confirmed.</summary>
    public static TimeSpan RescanTimeout { get; set; } = TimeSpan.FromMinutes(3);

    public static TimeSpan RescanPoll { get; set; } = TimeSpan.FromSeconds(2);

    public async Task<bool> RescanAndWaitAsync(string kind, ArrItem item)
    {
        if (kind is not (StorageKinds.Movies or StorageKinds.Tv) || await AppForAsync(kind) is not { } app)
        {
            return false;
        }

        // The plain rescan: a refresh skips the disk when the app is set to
        // never rescan after one.
        var command =
            kind == StorageKinds.Tv
                ? new JsonObject { ["name"] = "RescanSeries", ["seriesId"] = item.Id }
                : new JsonObject { ["name"] = "RescanMovie", ["movieId"] = item.Id };

        try
        {
            using var started = await SendAsync(app, HttpMethod.Post, "/api/v3/command", command.ToJsonString());

            if (!started.IsSuccessStatusCode)
            {
                return false;
            }

            using var answer = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
            var id = Number(answer.RootElement, "id");
            var waited = System.Diagnostics.Stopwatch.StartNew();

            while (waited.Elapsed < RescanTimeout)
            {
                using var response = await SendAsync(app, HttpMethod.Get, $"/api/v3/command/{id}");

                if (!response.IsSuccessStatusCode)
                {
                    return false;
                }

                using var state = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

                switch (state.RootElement.TryGetProperty("status", out var status) ? status.GetString() : null)
                {
                    case "completed":
                        return true;
                    case "queued" or "started":
                        await Task.Delay(RescanPoll);
                        break;
                    default:
                        return false;
                }
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            AppLog.Warn($"Couldn't wait for {app.Name} to rescan {item.Title}.", exception);
        }

        return false;
    }

    public async Task<string?> SetFolderAsync(string kind, ArrItem item, string newFolderPath, string newLibraryPath)
    {
        if (await AppForAsync(kind) is not { } app)
        {
            return "It isn't set up in Settings.";
        }

        using var current = await SendAsync(app, HttpMethod.Get, $"/api/{app.Api}/{app.Resource}/{item.Id}");

        if (!current.IsSuccessStatusCode)
        {
            return $"{app.Name} answered {(int)current.StatusCode} when asked for {item.Title}.";
        }

        var body = JsonNode.Parse(await current.Content.ReadAsStringAsync())!.AsObject();

        body["path"] = newFolderPath;
        body["rootFolderPath"] = Path.TrimEndingDirectorySeparator(newLibraryPath);

        // moveFiles=false: the files are already there.
        using var update =
            await SendAsync(
                app,
                HttpMethod.Put,
                $"/api/{app.Api}/{app.Resource}/{item.Id}?moveFiles=false",
                body.ToJsonString());

        if (!update.IsSuccessStatusCode)
        {
            var reason = await update.Content.ReadAsStringAsync();

            return $"{app.Name} refused the new folder ({(int)update.StatusCode}): {Shorten(reason)}";
        }

        return null;
    }

    public async Task<string?> RemoveAsync(string kind, ArrItem item)
    {
        if (await AppForAsync(kind) is not { } app)
        {
            return "It isn't set up in Settings.";
        }

        // Files stay: Simplifiarr sends them to the Recycle Bin itself, so
        // they can still be brought back. No import exclusion, so it can be
        // asked for again.
        using var response =
            await SendAsync(
                app,
                HttpMethod.Delete,
                $"/api/{app.Api}/{app.Resource}/{item.Id}?deleteFiles=false&addImportExclusion=false");

        return response.IsSuccessStatusCode
            ? null
            : $"{app.Name} refused to remove it ({(int)response.StatusCode}).";
    }

    public async Task RescanAsync(string kind, ArrItem item)
    {
        if (await AppForAsync(kind) is not { } app)
        {
            return;
        }

        try
        {
            var command =
                new JsonObject
                {
                    ["name"] = app.RefreshCommand,
                    [app.IdField] = app.IdField.EndsWith('s') ? new JsonArray(item.Id) : item.Id
                };

            using var _ = await SendAsync(app, HttpMethod.Post, $"/api/{app.Api}/command", command.ToJsonString());
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            AppLog.Warn($"Couldn't ask {app.Name} to rescan {item.Title}.", exception);
        }
    }

    public async Task<MusicLayout> GetMusicLayoutAsync()
    {
        if (await AppForAsync(StorageKinds.Music) is not { } app)
        {
            return MusicLayout.Default;
        }

        try
        {
            using var response = await SendAsync(app, HttpMethod.Get, "/api/v1/config/naming");

            if (!response.IsSuccessStatusCode)
            {
                return MusicLayout.Default;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = document.RootElement;

            string? Text(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

            return MusicLayout.FromLidarr(Text("artistFolderFormat"), Text("standardTrackFormat"), Text("multiDiscTrackFormat"));
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            AppLog.Warn("Couldn't read Lidarr's naming, so music is tidied to Lidarr's standard naming.", exception);

            return MusicLayout.Default;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(App app, HttpMethod method, string relative, string? json = null)
    {
        var request = new HttpRequestMessage(method, app.Url.TrimEnd('/') + relative);

        request.Headers.Add("X-Api-Key", app.Key);

        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return await _http.SendAsync(request);
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(a.Replace('/', '\\')),
            Path.TrimEndingDirectorySeparator(b.Replace('/', '\\')),
            StringComparison.OrdinalIgnoreCase);

    private static string Shorten(string text) =>
        text.Length <= 300 ? text : text[..300] + "...";
}
