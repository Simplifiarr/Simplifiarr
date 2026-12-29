using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services;

/// <summary>How a change asked of Sonarr went.</summary>
public enum SonarrChange
{
    Done,

    /// <summary>Sonarr said no, or its work failed.</summary>
    Failed,

    /// <summary>It may still be at it.</summary>
    Unknown
}

/// <summary>A file's new name, as Sonarr would give it.</summary>
public sealed record SonarrRename(int FileId, string RelativePath, string NewRelativePath);

/// <summary>Reads and changes which file Sonarr has for which episodes. Throws when Sonarr can't be asked.</summary>
public interface ISonarrMatchClient
{
    Task<bool> IsSetUpAsync();

    /// <summary>Every show with files, but not daily ones: their episodes go by date.</summary>
    Task<IReadOnlyList<(int Id, string Title, string Folder)>> GetShowsAsync();

    /// <summary>Null when Sonarr no longer has it.</summary>
    Task<SonarrMatchShow?> GetShowAsync(int seriesId);

    /// <summary>Whether Sonarr's Rename Episodes is on. Off, it never renames a file.</summary>
    Task<bool> RenamesEpisodesAsync();

    /// <summary>
    /// Matches files to other episodes, as Sonarr's own Manage Episodes
    /// does. The files stay as they are; Sonarr gives them new ids.
    /// </summary>
    Task<SonarrChange> SetMatchesAsync(int seriesId, int season, IReadOnlyDictionary<int, IReadOnlyList<int>> episodesByFile);

    /// <summary>The season's files whose name isn't what Sonarr would name them.</summary>
    Task<IReadOnlyList<SonarrRename>> GetRenamesAsync(int seriesId, int season);

    Task<SonarrChange> RenameAsync(int seriesId, IReadOnlyCollection<int> fileIds);
}

public sealed class SonarrMatchClient(HttpClient http, ISettingsService settings) : ISonarrMatchClient
{
    /// <summary>How long Sonarr may take over one change.</summary>
    public static TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(5);

    public static TimeSpan Poll { get; set; } = TimeSpan.FromSeconds(1);

    public async Task<bool> IsSetUpAsync()
    {
        var saved = await settings.GetSettingsAsync();

        return !string.IsNullOrWhiteSpace(saved.SonarrUrl) && !string.IsNullOrWhiteSpace(saved.SonarrApiKey);
    }

    public async Task<IReadOnlyList<(int Id, string Title, string Folder)>> GetShowsAsync()
    {
        using var shows = await ReadAsync("/api/v3/series");

        return shows.RootElement.EnumerateArray()
            .Where(show => Text(show, "seriesType") != "daily" &&
                           show.TryGetProperty("statistics", out var statistics) && Number(statistics, "episodeFileCount") > 0)
            .Select(show => (Number(show, "id"), Text(show, "title"), Text(show, "path")))
            .OrderBy(show => show.Item2, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SonarrMatchShow?> GetShowAsync(int seriesId)
    {
        using var response = await SendAsync(HttpMethod.Get, $"/api/v3/series/{seriesId}");

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        using var show = await ParseAsync(response);
        using var files = await ReadAsync($"/api/v3/episodefile?seriesId={seriesId}");
        using var episodes = await ReadAsync($"/api/v3/episode?seriesId={seriesId}");

        return new SonarrMatchShow(
            seriesId,
            Text(show.RootElement, "title"),
            Text(show.RootElement, "path"),
            files.RootElement.EnumerateArray()
                .Select(file => new SonarrMatchFile(
                    Number(file, "id"),
                    Number(file, "seasonNumber"),
                    Text(file, "relativePath"),
                    Text(file, "path"),
                    file.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number ? size.GetInt64() : 0,
                    file.TryGetProperty("mediaInfo", out var info) && info.ValueKind == JsonValueKind.Object ? Length(Text(info, "runTime")) : null))
                .ToList(),
            episodes.RootElement.EnumerateArray()
                .Select(episode => new SonarrMatchEpisode(
                    Number(episode, "id"),
                    Number(episode, "seasonNumber"),
                    Number(episode, "episodeNumber"),
                    Text(episode, "title"),
                    Number(episode, "episodeFileId"),
                    Number(episode, "runtime"),
                    episode.TryGetProperty("airDateUtc", out var aired) && aired.ValueKind == JsonValueKind.String &&
                    aired.TryGetDateTimeOffset(out var date) && date <= DateTimeOffset.UtcNow))
                .ToList());
    }

    public async Task<bool> RenamesEpisodesAsync()
    {
        using var naming = await ReadAsync("/api/v3/config/naming");

        return naming.RootElement.TryGetProperty("renameEpisodes", out var on) && on.ValueKind == JsonValueKind.True;
    }

    public async Task<SonarrChange> SetMatchesAsync(int seriesId, int season, IReadOnlyDictionary<int, IReadOnlyList<int>> episodesByFile)
    {
        // Sonarr's own answer has the quality, languages and release group,
        // which have to be sent back or they would be lost.
        using var response = await SendAsync(HttpMethod.Get, $"/api/v3/manualimport?seriesId={seriesId}&seasonNumber={season}");

        if (!response.IsSuccessStatusCode)
        {
            return SonarrChange.Failed;
        }

        var known =
            (JsonNode.Parse(await response.Content.ReadAsStringAsync()) as JsonArray ?? [])
                .OfType<JsonObject>()
                .Where(file => (int?)file["episodeFileId"] is > 0)
                .ToDictionary(file => (int)file["episodeFileId"]!);

        // An older Sonarr doesn't say which file is which: then nothing is changed.
        if (episodesByFile.Keys.Any(id => !known.ContainsKey(id)))
        {
            return SonarrChange.Failed;
        }

        var files = new JsonArray();

        foreach (var (id, episodes) in episodesByFile)
        {
            var file = known[id];

            files.Add(new JsonObject
            {
                ["path"] = file["path"]?.DeepClone(),
                ["seriesId"] = seriesId,
                ["episodeIds"] = new JsonArray(episodes.Select(episode => (JsonNode)episode).ToArray()),
                ["episodeFileId"] = id,
                ["quality"] = file["quality"]?.DeepClone(),
                ["languages"] = file["languages"]?.DeepClone(),
                ["releaseGroup"] = file["releaseGroup"]?.DeepClone(),
                ["indexerFlags"] = file["indexerFlags"]?.DeepClone() ?? 0,
                ["releaseType"] = ReleaseType((string?)file["releaseType"], episodes.Count)
            });
        }

        return await RunAsync(new JsonObject { ["name"] = "ManualImport", ["importMode"] = "auto", ["files"] = files });
    }

    public async Task<IReadOnlyList<SonarrRename>> GetRenamesAsync(int seriesId, int season)
    {
        using var renames = await ReadAsync($"/api/v3/rename?seriesId={seriesId}&seasonNumber={season}");

        return renames.RootElement.EnumerateArray()
            .Select(rename => new SonarrRename(Number(rename, "episodeFileId"), Text(rename, "existingPath"), Text(rename, "newPath")))
            .ToList();
    }

    public Task<SonarrChange> RenameAsync(int seriesId, IReadOnlyCollection<int> fileIds) =>
        RunAsync(new JsonObject
        {
            ["name"] = "RenameFiles",
            ["seriesId"] = seriesId,
            ["files"] = new JsonArray(fileIds.Select(id => (JsonNode)id).ToArray())
        });

    // Hands Sonarr a job and waits for it to be finished.
    private async Task<SonarrChange> RunAsync(JsonObject command)
    {
        using var started = await SendAsync(HttpMethod.Post, "/api/v3/command", command.ToJsonString());

        if (!started.IsSuccessStatusCode)
        {
            return SonarrChange.Failed;
        }

        // From here on Sonarr has the job, whatever happens to the connection.
        try
        {
            using var answer = await ParseAsync(started);
            var id = Number(answer.RootElement, "id");
            var waited = Stopwatch.StartNew();

            while (waited.Elapsed < Timeout)
            {
                using var state = await ReadAsync($"/api/v3/command/{id}");

                switch (Text(state.RootElement, "status"))
                {
                    case "completed":
                        return SonarrChange.Done;
                    case "queued" or "started":
                        await Task.Delay(Poll);
                        break;
                    default:
                        return SonarrChange.Failed;
                }
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            Utilities.AppLog.Warn("Lost sight of a change Sonarr was making.", exception);
        }

        return SonarrChange.Unknown;
    }

    private async Task<JsonDocument> ReadAsync(string relative)
    {
        using var response = await SendAsync(HttpMethod.Get, relative);

        return await ParseAsync(response);
    }

    private static async Task<JsonDocument> ParseAsync(HttpResponseMessage response) =>
        response.IsSuccessStatusCode
            ? JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            : throw new HttpRequestException($"Sonarr answered {(int)response.StatusCode}.");

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string relative, string? json = null)
    {
        var saved = await settings.GetSettingsAsync();
        using var request = new HttpRequestMessage(method, saved.SonarrUrl.TrimEnd('/') + relative);

        request.Headers.Add("X-Api-Key", saved.SonarrApiKey);

        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return await http.SendAsync(request);
    }

    // Only what the change makes untrue: a season pack stays one.
    private static string ReleaseType(string? now, int episodes) =>
        now is "singleEpisode" or "multiEpisode" ? episodes > 1 ? "multiEpisode" : "singleEpisode" : now ?? "unknown";

    // "44:05" or "1:28:10".
    private static TimeSpan? Length(string text)
    {
        var seconds = 0;

        foreach (var part in text.Split(':'))
        {
            if (!int.TryParse(part, out var number))
            {
                return null;
            }

            seconds = seconds * 60 + number;
        }

        return seconds > 0 ? TimeSpan.FromSeconds(seconds) : null;
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty;

    private static int Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : 0;
}
