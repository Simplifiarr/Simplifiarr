using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// The Movie Database: finds which film an item is and fills most fields.
/// Takes either a v3 API key or a v4 read access token from Settings.
/// </summary>
public partial class TmdbMovieSource : IMetadataSource
{
    public const string SourceName = "TMDB";

    private const string Images = TmdbClient.Images;
    private const int CastKept = 15;

    private readonly TmdbClient _tmdb;

    public TmdbMovieSource(HttpClient httpClient)
        : this(new TmdbClient(httpClient))
    {
    }

    public TmdbMovieSource(TmdbClient tmdb)
    {
        _tmdb = tmdb;
    }

    public string Name => SourceName;

    public MetadataKind Kind => MetadataKind.Movies;

    public bool IsMatcher => true;

    public IReadOnlyCollection<string> Provides { get; } =
    [
        MetadataFields.Title,
        MetadataFields.OriginalTitle,
        MetadataFields.Year,
        MetadataFields.Plot,
        MetadataFields.Tagline,
        MetadataFields.Genres,
        MetadataFields.Studios,
        MetadataFields.ContentRating,
        MetadataFields.Rating,
        MetadataFields.Directors,
        MetadataFields.Writers,
        MetadataFields.Cast,
        MetadataFields.Ids,
        MetadataFields.Poster,
        MetadataFields.Backdrop
    ];

    public string? NotReady(SimplifiarrSettings settings) =>
        string.IsNullOrWhiteSpace(settings.TmdbApiKey)
            ? "Add a TMDB API key in Settings, under Connections."
            : null;

    public async Task<MetadataFound?> LookupAsync(
        MetadataItem item,
        IReadOnlyList<string> ids,
        SimplifiarrSettings settings,
        string? chosenId,
        CancellationToken cancellationToken)
    {
        var key = settings.TmdbApiKey.Trim();
        var language = Language(settings);

        var (id, match) =
            !string.IsNullOrWhiteSpace(chosenId)
                ? (chosenId.Trim(), MetadataMatch.Exact)
                : await FindAsync(item, ids, key, language, cancellationToken);

        if (id.Length == 0)
        {
            return new MetadataFound { Source = Name, Match = MetadataMatch.None };
        }

        var json =
            await GetAsync(
                $"/movie/{Uri.EscapeDataString(id)}?append_to_response=credits,release_dates,external_ids&language={Uri.EscapeDataString(language)}",
                key,
                cancellationToken);

        if (json is null)
        {
            return new MetadataFound { Source = Name, Match = MetadataMatch.None };
        }

        using var document = JsonDocument.Parse(json);

        var values = Values(document.RootElement, Country(language));
        var title = Text(document.RootElement, "title");
        var year = values.GetValueOrDefault(MetadataFields.Year)?.FirstOrDefault();

        return new MetadataFound
        {
            Source = Name,
            Match = match,
            FoundAs = year is null ? title : $"{title} ({year})",
            Link = $"https://www.themoviedb.org/movie/{Uri.EscapeDataString(id)}",
            Values = values
        };
    }

    /// <summary>The film's TMDB id, and how sure the match is.</summary>
    private async Task<(string Id, MetadataMatch Match)> FindAsync(
        MetadataItem item,
        IReadOnlyList<string> ids,
        string key,
        string language,
        CancellationToken cancellationToken)
    {
        if (MetadataIds.Get(ids, "tmdb") is { Length: > 0 } tmdb)
        {
            return (tmdb, MetadataMatch.Exact);
        }

        if (MetadataIds.Get(ids, "imdb") is { Length: > 0 } imdb &&
            await GetAsync($"/find/{Uri.EscapeDataString(imdb)}?external_source=imdb_id", key, cancellationToken) is { } found)
        {
            using var document = JsonDocument.Parse(found);

            if (document.RootElement.TryGetProperty("movie_results", out var movies) &&
                movies.ValueKind == JsonValueKind.Array &&
                movies.GetArrayLength() > 0 &&
                Id(movies[0]) is { Length: > 0 } byImdb)
            {
                return (byImdb, MetadataMatch.Exact);
            }
        }

        // By name and year: first as the server names it, then as the folder does.
        var guesses = new List<(string Title, int? Year)> { (item.Name, item.Year) };

        if (FromFolder(item.Path) is { } folder &&
            !string.Equals(Normal(folder.Title), Normal(item.Name), StringComparison.Ordinal))
        {
            guesses.Add(folder);
        }

        foreach (var (title, year) in guesses)
        {
            if (Normal(title).Length == 0)
            {
                continue;
            }

            var results = await SearchAsync(title, year, key, language, cancellationToken);

            if (results.Count == 0 && year is not null)
            {
                results = await SearchAsync(title, null, key, language, cancellationToken);
            }

            if (Pick(results, title, year) is { } picked)
            {
                return picked;
            }
        }

        return (string.Empty, MetadataMatch.None);
    }

    /// <summary>
    /// Exact: one result has the same name and year. Otherwise the best
    /// guess, marked unsure: same name within a year, or the first result.
    /// </summary>
    public static (string Id, MetadataMatch Match)? Pick(
        IReadOnlyList<(string Id, string Title, string OriginalTitle, int? Year)> results,
        string title,
        int? year)
    {
        if (results.Count == 0)
        {
            return null;
        }

        var name = Normal(title);

        bool SameName((string Id, string Title, string OriginalTitle, int? Year) result) =>
            Normal(result.Title) == name || Normal(result.OriginalTitle) == name;

        var exact =
            results.Where(result => SameName(result) && year is not null && result.Year == year).ToList();

        if (exact.Count == 1)
        {
            return (exact[0].Id, MetadataMatch.Exact);
        }

        var close =
            results.FirstOrDefault(result => SameName(result) && (year is null || result.Year is { } found && Math.Abs(found - year.Value) <= 1));

        return ((close.Id ?? results[0].Id), MetadataMatch.Unsure);
    }

    private async Task<List<(string Id, string Title, string OriginalTitle, int? Year)>> SearchAsync(
        string title,
        int? year,
        string key,
        string language,
        CancellationToken cancellationToken)
    {
        var json =
            await GetAsync(
                $"/search/movie?query={Uri.EscapeDataString(title)}&include_adult=false&language={Uri.EscapeDataString(language)}" +
                (year is null ? string.Empty : $"&year={year}"),
                key,
                cancellationToken);

        var results = new List<(string, string, string, int?)>();

        if (json is null)
        {
            return results;
        }

        using var document = JsonDocument.Parse(json);

        if (!document.RootElement.TryGetProperty("results", out var array) ||
            array.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        foreach (var result in array.EnumerateArray().Take(20))
        {
            if (Id(result) is { Length: > 0 } id)
            {
                results.Add((id, Text(result, "title"), Text(result, "original_title"), YearOf(Text(result, "release_date"))));
            }
        }

        return results;
    }

    /// <summary>Every field from a film's details.</summary>
    public static Dictionary<string, List<string>> Values(JsonElement movie, string country)
    {
        var values = new Dictionary<string, List<string>>();

        void Set(string field, IEnumerable<string> list)
        {
            var kept = list.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()).Distinct().ToList();

            if (kept.Count > 0)
            {
                values[field] = kept;
            }
        }

        Set(MetadataFields.Title, [Text(movie, "title")]);
        Set(MetadataFields.OriginalTitle, [Text(movie, "original_title")]);
        Set(MetadataFields.Plot, [Text(movie, "overview")]);
        Set(MetadataFields.Tagline, [Text(movie, "tagline")]);

        if (YearOf(Text(movie, "release_date")) is { } year)
        {
            Set(MetadataFields.Year, [year.ToString(CultureInfo.InvariantCulture)]);
        }

        Set(MetadataFields.Genres, Names(movie, "genres"));
        Set(MetadataFields.Studios, Names(movie, "production_companies").Take(3));

        if (movie.TryGetProperty("vote_count", out var votes) &&
            votes.ValueKind == JsonValueKind.Number &&
            votes.GetInt32() > 0 &&
            movie.TryGetProperty("vote_average", out var average) &&
            average.ValueKind == JsonValueKind.Number)
        {
            Set(MetadataFields.Rating, [average.GetDouble().ToString("0.0", CultureInfo.InvariantCulture)]);
        }

        Set(MetadataFields.ContentRating, [Certification(movie, country)]);

        if (movie.TryGetProperty("credits", out var credits) && credits.ValueKind == JsonValueKind.Object)
        {
            var crew =
                credits.TryGetProperty("crew", out var crewArray) && crewArray.ValueKind == JsonValueKind.Array
                    ? crewArray.EnumerateArray().ToList()
                    : [];

            Set(MetadataFields.Directors, crew.Where(person => Text(person, "job") == "Director").Select(person => Text(person, "name")));
            Set(MetadataFields.Writers, crew.Where(person => Text(person, "department") == "Writing").Select(person => Text(person, "name")).Distinct().Take(5));

            if (credits.TryGetProperty("cast", out var cast) && cast.ValueKind == JsonValueKind.Array)
            {
                Set(
                    MetadataFields.Cast,
                    cast.EnumerateArray()
                        .Take(CastKept)
                        .Select(person => Text(person, "character") is { Length: > 0 } role
                            ? $"{Text(person, "name")}{MetadataFields.CastSeparator}{role}"
                            : Text(person, "name")));
            }
        }

        var ids = new List<string>();

        if (Id(movie) is { Length: > 0 } tmdb)
        {
            ids.Add(MetadataIds.Make("tmdb", tmdb));
        }

        var imdb = Text(movie, "imdb_id");

        if (imdb.Length == 0 && movie.TryGetProperty("external_ids", out var external))
        {
            imdb = Text(external, "imdb_id");
        }

        if (imdb.Length > 0)
        {
            ids.Add(MetadataIds.Make("imdb", imdb));
        }

        Set(MetadataFields.Ids, ids);

        if (Text(movie, "poster_path") is { Length: > 0 } poster)
        {
            Set(MetadataFields.Poster, [Images + poster]);
        }

        if (Text(movie, "backdrop_path") is { Length: > 0 } backdrop)
        {
            Set(MetadataFields.Backdrop, [Images + backdrop]);
        }

        return values;
    }

    /// <summary>The film's age rating in this country, theatrical release first.</summary>
    private static string Certification(JsonElement movie, string country)
    {
        if (!movie.TryGetProperty("release_dates", out var releases) ||
            !releases.TryGetProperty("results", out var results) ||
            results.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        foreach (var place in results.EnumerateArray())
        {
            if (!string.Equals(Text(place, "iso_3166_1"), country, StringComparison.OrdinalIgnoreCase) ||
                !place.TryGetProperty("release_dates", out var dates) ||
                dates.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            return dates.EnumerateArray()
                       .Where(date => Text(date, "certification").Length > 0)
                       .OrderBy(date => date.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Number && type.GetInt32() == 3 ? 0 : 1)
                       .Select(date => Text(date, "certification"))
                       .FirstOrDefault()
                   ?? string.Empty;
        }

        return string.Empty;
    }

    /// <summary>A title and year from a folder named like "Title (2020)" or "Title.2020.1080p".</summary>
    public static (string Title, int? Year)? FromFolder(string path)
    {
        return FromName(Path.GetFileName(Path.GetDirectoryName(path) ?? string.Empty));
    }

    /// <summary>A title and year from a name like "Title (2020)" or "Title.2020.1080p".</summary>
    public static (string Title, int? Year)? FromName(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return null;
        }

        var match = FolderName().Match(folder);

        if (!match.Success)
        {
            return null;
        }

        var title = match.Groups["title"].Value.Replace('.', ' ').Replace('_', ' ').Trim();

        return title.Length == 0
            ? null
            : (title, int.Parse(match.Groups["year"].Value, CultureInfo.InvariantCulture));
    }

    /// <summary>For comparing names: lower case, "&amp;" as "and", no punctuation.</summary>
    public static string Normal(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var text = title.ToLowerInvariant().Replace("&", " and ");

        return Spaces().Replace(NotWord().Replace(text, " "), " ").Trim();
    }

    private Task<string?> GetAsync(string pathAndQuery, string key, CancellationToken cancellationToken) =>
        _tmdb.GetAsync(pathAndQuery, key, cancellationToken);

    public static string Language(SimplifiarrSettings settings) =>
        string.IsNullOrWhiteSpace(settings.MetadataLanguage) ? "en-US" : settings.MetadataLanguage.Trim();

    /// <summary>"en-US" -> "US"; a bare "en" -> "US".</summary>
    public static string Country(string language) =>
        language.Split('-') is [_, var country] && country.Length == 2 ? country.ToUpperInvariant() : "US";

    private static IEnumerable<string> Names(JsonElement element, string property) =>
        element.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Select(entry => Text(entry, "name")).ToList()
            : [];

    private static string Id(JsonElement element) =>
        element.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
            ? id.GetInt64().ToString(CultureInfo.InvariantCulture)
            : string.Empty;

    private static int? YearOf(string date) =>
        date.Length >= 4 && int.TryParse(date[..4], NumberStyles.None, CultureInfo.InvariantCulture, out var year) ? year : null;

    private static string Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    [GeneratedRegex(@"^(?<title>.+?)[\s._\-]*[\(\[]?(?<year>(19|20)\d{2})[\)\]]?(?:[\s._\-\[\(]|$)")]
    private static partial Regex FolderName();

    [GeneratedRegex(@"[^\p{L}\p{N}\s]")]
    private static partial Regex NotWord();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
