using System.Net;
using System.Text.Json;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// fanart.tv: posters and backdrops for a film, by the TMDB or IMDb id the
/// matching source found. Uses the fanart.tv key already in Settings.
/// </summary>
public class FanartMovieSource : IMetadataSource
{
    public const string SourceName = "fanart.tv";

    private readonly HttpClient _httpClient;

    public FanartMovieSource(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public string Name => SourceName;

    public MetadataKind Kind => MetadataKind.Movies;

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
        var id = MetadataIds.Get(ids, "tmdb") is { Length: > 0 } tmdb ? tmdb : MetadataIds.Get(ids, "imdb");

        if (id.Length == 0)
        {
            return null;
        }

        using var response =
            await _httpClient.GetAsync(
                $"https://webservice.fanart.tv/v3/movies/{Uri.EscapeDataString(id)}?api_key={Uri.EscapeDataString(settings.FanartApiKey.Trim())}",
                cancellationToken);

        // fanart.tv answers "not found" for a film it has no art for.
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

        if (Best(document.RootElement, "movieposter", [language, "en", "00", ""]) is { } poster)
        {
            values[MetadataFields.Poster] = [poster];
        }

        // A backdrop is best without words on it.
        if (Best(document.RootElement, "moviebackground", ["00", "", language, "en"]) is { } backdrop)
        {
            values[MetadataFields.Backdrop] = [backdrop];
        }

        return new MetadataFound { Source = Name, Values = values };
    }

    /// <summary>The most liked picture of this kind, in the first language that has one.</summary>
    public static string? Best(JsonElement root, string kind, IReadOnlyList<string> languages)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(kind, out var pictures) ||
            pictures.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var all =
            pictures.EnumerateArray()
                .Select(picture => (Url: Text(picture, "url"), Language: Text(picture, "lang"), Likes: int.TryParse(Text(picture, "likes"), out var likes) ? likes : 0))
                .Where(picture => picture.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                .ToList();

        foreach (var language in languages)
        {
            var best = all.Where(picture => picture.Language == language).OrderByDescending(picture => picture.Likes).FirstOrDefault();

            if (best.Url is not null)
            {
                return best.Url;
            }
        }

        return all.OrderByDescending(picture => picture.Likes).FirstOrDefault().Url;
    }

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
