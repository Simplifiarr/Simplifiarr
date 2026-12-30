using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services.Metadata;

namespace Simplifiarr.Core.Services;

/// <summary>A show in Sonarr, to find its episode list by.</summary>
public sealed record SonarrListedShow(int Id, string Folder, string TvdbId, bool IsAnime);

/// <summary>Reads Sonarr's episode lists: which episode each file is, running numbers and air dates. Changes nothing.</summary>
public interface ISonarrEpisodeLists
{
    /// <summary>Every show; empty when Sonarr isn't set up. Throws when it can't be asked.</summary>
    Task<IReadOnlyList<SonarrListedShow>> GetShowsAsync(CancellationToken cancellationToken);

    Task<EpisodeList> GetAsync(SonarrListedShow show, CancellationToken cancellationToken);
}

public sealed class SonarrEpisodeLists(HttpClient http, ISettingsService settings) : ISonarrEpisodeLists
{
    public async Task<IReadOnlyList<SonarrListedShow>> GetShowsAsync(CancellationToken cancellationToken)
    {
        var saved = await settings.GetSettingsAsync();

        if (string.IsNullOrWhiteSpace(saved.SonarrUrl) || string.IsNullOrWhiteSpace(saved.SonarrApiKey))
        {
            return [];
        }

        using var shows = await ReadAsync("/api/v3/series", cancellationToken);

        return shows.RootElement.EnumerateArray()
            .Select(show => new SonarrListedShow(
                Number(show, "id") ?? 0,
                Text(show, "path"),
                Number(show, "tvdbId") is > 0 and var id ? id.ToString()! : string.Empty,
                Text(show, "seriesType") == "anime"))
            .ToList();
    }

    public async Task<EpisodeList> GetAsync(SonarrListedShow show, CancellationToken cancellationToken)
    {
        using var files = await ReadAsync($"/api/v3/episodefile?seriesId={show.Id}", cancellationToken);
        using var episodes = await ReadAsync($"/api/v3/episode?seriesId={show.Id}", cancellationToken);

        var listed =
            episodes.RootElement.EnumerateArray()
                .Select(episode => (
                    File: Number(episode, "episodeFileId") ?? 0,
                    Episode: new ListedEpisode(
                        Number(episode, "seasonNumber") ?? 0,
                        Number(episode, "episodeNumber") ?? 0,
                        Number(episode, "absoluteEpisodeNumber") is > 0 and var running ? running : null,
                        Text(episode, "airDate"),
                        Number(episode, "tvdbId") is > 0 and var id ? id.ToString()! : string.Empty,
                        Text(episode, "title"))))
                .ToList();

        var held = listed.Where(entry => entry.File > 0).ToLookup(entry => entry.File, entry => entry.Episode);
        var byPath = new Dictionary<string, IReadOnlyList<ListedEpisode>>();

        foreach (var file in files.RootElement.EnumerateArray())
        {
            if (Text(file, "path") is { Length: > 0 } path && Number(file, "id") is { } id && held.Contains(id))
            {
                byPath[EpisodeNumbers.PathKey(path)] = held[id].OrderBy(episode => episode.Number).ToList();
            }
        }

        return new EpisodeList("Sonarr", show.IsAnime, listed.Select(entry => entry.Episode).ToList()) { Files = byPath };
    }

    private async Task<JsonDocument> ReadAsync(string relative, CancellationToken cancellationToken)
    {
        var saved = await settings.GetSettingsAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, saved.SonarrUrl.TrimEnd('/') + relative);

        request.Headers.Add("X-Api-Key", saved.SonarrApiKey);

        using var response = await http.SendAsync(request, cancellationToken);

        return response.IsSuccessStatusCode
            ? JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken))
            : throw new HttpRequestException($"Sonarr answered {(int)response.StatusCode}.");
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty;

    private static int? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;
}
