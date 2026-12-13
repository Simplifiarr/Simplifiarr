using System.Text.Json;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Reads Sonarr's and Radarr's history for the releases each title came
/// from: what was grabbed or imported, and the name a file had before it
/// was renamed. Read only.
/// </summary>
public static class ArrHistory
{
    /// <summary>The most history records read, newest first.</summary>
    public const int MostRecords = 20000;

    private const int PageSize = 1000;

    /// <summary>
    /// Every page of /api/v3/history, newest first, through
    /// <paramref name="send"/> (a path in, the reply out, null on failure).
    /// </summary>
    public static async Task<List<ArrGrab>> ReadAsync(Func<string, Task<string?>> send, string include)
    {
        var grabs = new List<ArrGrab>();

        for (var page = 1; (page - 1) * PageSize < MostRecords; page++)
        {
            string? json;

            try
            {
                json = await send($"/api/v3/history?page={page}&pageSize={PageSize}&sortKey=date&sortDirection=descending&{include}");
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                break;
            }

            if (json is null)
            {
                break;
            }

            var (found, records) = Parse(json);

            grabs.AddRange(found);

            if (records < PageSize)
            {
                break;
            }
        }

        return grabs;
    }

    /// <summary>One page of history: the releases in it, and how many records it had.</summary>
    public static (List<ArrGrab> Grabs, int Records) Parse(string json)
    {
        var grabs = new List<ArrGrab>();

        using var document = JsonDocument.Parse(json);

        var records =
            document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement
            : document.RootElement.TryGetProperty("records", out var paged) ? paged
            : default;

        if (records.ValueKind != JsonValueKind.Array)
        {
            return (grabs, 0);
        }

        var count = 0;

        foreach (var record in records.EnumerateArray())
        {
            count++;

            var type = Text(record, "eventType");
            var source = Text(record, "sourceTitle");

            if (string.IsNullOrWhiteSpace(source) || type is null)
            {
                continue;
            }

            // Renamed: the old file's name is what the release called it.
            var renamed = type.EndsWith("FileRenamed", StringComparison.OrdinalIgnoreCase);

            if (!renamed &&
                !type.Equals("grabbed", StringComparison.OrdinalIgnoreCase) &&
                !type.Equals("downloadFolderImported", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var owner =
                record.TryGetProperty("movie", out var movie) && movie.ValueKind == JsonValueKind.Object ? movie
                : record.TryGetProperty("series", out var series) && series.ValueKind == JsonValueKind.Object ? series
                : default;

            var folder = owner.ValueKind == JsonValueKind.Object ? Text(owner, "path") : null;

            if (string.IsNullOrWhiteSpace(folder))
            {
                continue;
            }

            int? season =
                record.TryGetProperty("episode", out var episode) && episode.ValueKind == JsonValueKind.Object &&
                episode.TryGetProperty("seasonNumber", out var number) && number.TryGetInt32(out var value)
                    ? value
                    : null;

            var name = renamed ? Path.GetFileNameWithoutExtension(source.Replace('/', '\\').Split('\\')[^1]) : source.Trim();
            var hash = renamed ? null : Text(record, "downloadId");

            string? indexer =
                record.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object ? Text(data, "indexer") : null;

            var when =
                record.TryGetProperty("date", out var date) && date.TryGetDateTime(out var at) ? at.ToUniversalTime() : DateTime.MinValue;

            grabs.Add(new ArrGrab(folder, season, name, string.IsNullOrWhiteSpace(hash) ? null : hash, indexer, when));
        }

        return (grabs, count);
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
