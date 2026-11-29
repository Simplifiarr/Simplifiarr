using System.Net;
using System.Text.Json;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>fanart.tv's posters and backdrops for a show, by its TVDB id.</summary>
public class FanartTvSource : IMetadataSource
{
    private readonly HttpClient _httpClient;

    public FanartTvSource(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public string Name => FanartMovieSource.SourceName;

    public MetadataKind Kind => MetadataKind.Tv;

    public bool IsMatcher => false;

    public IReadOnlyCollection<string> Provides { get; } = [MetadataFields.Poster, MetadataFields.Backdrop];

    public string? NotReady(SimplifiarrSettings settings) =>
        string.IsNullOrWhiteSpace(settings.FanartApiKey)
            ? "Add a fanart.tv key in Settings to use its pictures too."
            : null;

    public async Task<MetadataFound?> LookupAsync(
        MetadataItem item,
        IReadOnlyList<string> ids,
        SimplifiarrSettings settings,
        string? chosenId,
        CancellationToken cancellationToken)
    {
        if (item.Level == MetadataLevel.Episode || MetadataIds.Get(ids, "tvdb") is not { Length: > 0 } tvdb)
        {
            return null;
        }

        using var response =
            await _httpClient.GetAsync(
                $"https://webservice.fanart.tv/v3/tv/{Uri.EscapeDataString(tvdb)}?api_key={Uri.EscapeDataString(settings.FanartApiKey.Trim())}",
                cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? "fanart.tv didn't accept the API key in Settings."
                    : $"fanart.tv answered with an error ({(int)response.StatusCode} {response.ReasonPhrase}).");
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));

        var language = TmdbMovieSource.Language(settings).Split('-')[0].ToLowerInvariant();
        var values = new Dictionary<string, List<string>>();

        if (FanartMovieSource.Best(document.RootElement, "tvposter", [language, "en", "00", ""]) is { } poster)
        {
            values[MetadataFields.Poster] = [poster];
        }

        if (FanartMovieSource.Best(document.RootElement, "showbackground", ["00", "", language, "en"]) is { } backdrop)
        {
            values[MetadataFields.Backdrop] = [backdrop];
        }

        return new MetadataFound { Source = Name, Values = values };
    }
}
