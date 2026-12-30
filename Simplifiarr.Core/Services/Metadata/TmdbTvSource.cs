using System.Globalization;
using System.Text.Json;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// The Movie Database for TV: finds which show an item is, fills the
/// show's fields, and an episode's from its season (one request a season).
/// </summary>
public class TmdbTvSource : IMetadataSource
{
    public const string SourceName = "TMDB";

    private const int CastKept = 15;

    private readonly TmdbClient _tmdb;

    public TmdbTvSource(HttpClient httpClient)
        : this(new TmdbClient(httpClient))
    {
    }

    public TmdbTvSource(TmdbClient tmdb)
    {
        _tmdb = tmdb;
    }

    public string Name => SourceName;

    public MetadataKind Kind => MetadataKind.Tv;

    public bool IsMatcher => true;

    public IReadOnlyCollection<string> Provides { get; } =
    [
        MetadataFields.Title,
        MetadataFields.OriginalTitle,
        MetadataFields.Year,
        MetadataFields.Plot,
        MetadataFields.Genres,
        MetadataFields.Studios,
        MetadataFields.ContentRating,
        MetadataFields.Rating,
        MetadataFields.Cast,
        MetadataFields.Ids,
        MetadataFields.Poster,
        MetadataFields.Backdrop,
        MetadataFields.Aired,
        MetadataFields.Directors,
        MetadataFields.Writers,
        MetadataFields.Thumb
    ];

    public string? NotReady(SimplifiarrSettings settings) =>
        string.IsNullOrWhiteSpace(settings.TmdbApiKey)
            ? "Add a TMDB API key in Settings, under Connections."
            : null;

    public Task<MetadataFound?> LookupAsync(
        MetadataItem item,
        IReadOnlyList<string> ids,
        SimplifiarrSettings settings,
        string? chosenId,
        CancellationToken cancellationToken) =>
        item.Level == MetadataLevel.Episode
            ? EpisodeAsync(item, ids, settings, cancellationToken)
            : SeriesAsync(item, ids, settings, chosenId, cancellationToken);

    private async Task<MetadataFound?> SeriesAsync(
        MetadataItem item,
        IReadOnlyList<string> ids,
        SimplifiarrSettings settings,
        string? chosenId,
        CancellationToken cancellationToken)
    {
        var key = settings.TmdbApiKey.Trim();
        var language = TmdbMovieSource.Language(settings);

        var (id, match) =
            !string.IsNullOrWhiteSpace(chosenId)
                ? (chosenId.Trim(), MetadataMatch.Exact)
                : await FindAsync(item, ids, key, language, cancellationToken);

        if (id.Length == 0)
        {
            return new MetadataFound { Source = Name, Match = MetadataMatch.None };
        }

        var json = await ShowAsync(id, key, language, cancellationToken);

        if (json is null)
        {
            return new MetadataFound { Source = Name, Match = MetadataMatch.None };
        }

        using var document = JsonDocument.Parse(json);

        var values = SeriesValues(document.RootElement, TmdbMovieSource.Country(language));
        var title = TmdbClient.Text(document.RootElement, "name");
        var year = values.GetValueOrDefault(MetadataFields.Year)?.FirstOrDefault();

        return new MetadataFound
        {
            Source = Name,
            Match = match,
            FoundAs = year is null ? title : $"{title} ({year})",
            Link = $"https://www.themoviedb.org/tv/{Uri.EscapeDataString(id)}",
            Values = values
        };
    }

    private Task<string?> ShowAsync(string id, string key, string language, CancellationToken cancellationToken) =>
        _tmdb.GetAsync(
            $"/tv/{Uri.EscapeDataString(id)}?append_to_response=credits,content_ratings,external_ids&language={Uri.EscapeDataString(language)}",
            key,
            cancellationToken);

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

        foreach (var (source, external) in new[] { ("tvdb", "tvdb_id"), ("imdb", "imdb_id") })
        {
            if (MetadataIds.Get(ids, source) is { Length: > 0 } known &&
                await FindByAsync(known, external, key, cancellationToken) is { Length: > 0 } found)
            {
                return (found, MetadataMatch.Exact);
            }
        }

        // By name and year: first as the server names it, then as the folder does.
        var guesses = new List<(string Title, int? Year)> { (item.Name, item.Year) };

        if (TmdbMovieSource.FromName(Path.GetFileName(item.Path.TrimEnd('\\', '/'))) is { } folder &&
            !string.Equals(TmdbMovieSource.Normal(folder.Title), TmdbMovieSource.Normal(item.Name), StringComparison.Ordinal))
        {
            guesses.Add(folder);
        }

        foreach (var (title, year) in guesses)
        {
            if (TmdbMovieSource.Normal(title).Length == 0)
            {
                continue;
            }

            var results = await SearchAsync(title, year, key, language, cancellationToken);

            if (results.Count == 0 && year is not null)
            {
                results = await SearchAsync(title, null, key, language, cancellationToken);
            }

            if (TmdbMovieSource.Pick(results, title, year) is { } picked)
            {
                return picked;
            }
        }

        return (string.Empty, MetadataMatch.None);
    }

    /// <summary>The show's TMDB id from another site's id ("tvdb_id", "imdb_id").</summary>
    private async Task<string> FindByAsync(string id, string external, string key, CancellationToken cancellationToken)
    {
        var json = await _tmdb.GetAsync($"/find/{Uri.EscapeDataString(id)}?external_source={external}", key, cancellationToken);

        if (json is null)
        {
            return string.Empty;
        }

        using var document = JsonDocument.Parse(json);

        return TmdbClient.Array(document.RootElement, "tv_results").Select(show => TmdbClient.Id(show)).FirstOrDefault(found => found.Length > 0)
               ?? string.Empty;
    }

    private async Task<List<(string Id, string Title, string OriginalTitle, int? Year)>> SearchAsync(
        string title,
        int? year,
        string key,
        string language,
        CancellationToken cancellationToken)
    {
        var json =
            await _tmdb.GetAsync(
                $"/search/tv?query={Uri.EscapeDataString(title)}&include_adult=false&language={Uri.EscapeDataString(language)}" +
                (year is null ? string.Empty : $"&first_air_date_year={year}"),
                key,
                cancellationToken);

        if (json is null)
        {
            return [];
        }

        using var document = JsonDocument.Parse(json);

        return TmdbClient.Array(document.RootElement, "results")
            .Take(20)
            .Select(show => (Id: TmdbClient.Id(show), Title: TmdbClient.Text(show, "name"), OriginalTitle: TmdbClient.Text(show, "original_name"), Year: TmdbClient.YearOf(TmdbClient.Text(show, "first_air_date"))))
            .Where(show => show.Id.Length > 0)
            .ToList();
    }

    /// <summary>Every field from a show's details.</summary>
    public static Dictionary<string, List<string>> SeriesValues(JsonElement show, string country)
    {
        var values = new Dictionary<string, List<string>>();

        void Set(string field, IEnumerable<string> list) => Put(values, field, list);

        Set(MetadataFields.Title, [TmdbClient.Text(show, "name")]);
        Set(MetadataFields.OriginalTitle, [TmdbClient.Text(show, "original_name")]);
        Set(MetadataFields.Plot, [TmdbClient.Text(show, "overview")]);

        if (TmdbClient.YearOf(TmdbClient.Text(show, "first_air_date")) is { } year)
        {
            Set(MetadataFields.Year, [year.ToString(CultureInfo.InvariantCulture)]);
        }

        Set(MetadataFields.Genres, TmdbClient.Names(show, "genres"));
        Set(MetadataFields.Studios, TmdbClient.Names(show, "networks").Take(3));
        Set(MetadataFields.Rating, [TmdbClient.Rating(show)]);

        if (show.TryGetProperty("content_ratings", out var ratings))
        {
            Set(
                MetadataFields.ContentRating,
                TmdbClient.Array(ratings, "results")
                    .Where(rating => string.Equals(TmdbClient.Text(rating, "iso_3166_1"), country, StringComparison.OrdinalIgnoreCase))
                    .Select(rating => TmdbClient.Text(rating, "rating"))
                    .Take(1));
        }

        if (show.TryGetProperty("credits", out var credits))
        {
            Set(MetadataFields.Cast, Cast(TmdbClient.Array(credits, "cast")));
        }

        var ids = new List<string>();

        if (TmdbClient.Id(show) is { Length: > 0 } tmdb)
        {
            ids.Add(MetadataIds.Make("tmdb", tmdb));
        }

        if (show.TryGetProperty("external_ids", out var external))
        {
            if (TmdbClient.Id(external, "tvdb_id") is { Length: > 0 } tvdb)
            {
                ids.Add(MetadataIds.Make("tvdb", tvdb));
            }

            if (TmdbClient.Text(external, "imdb_id") is { Length: > 0 } imdb)
            {
                ids.Add(MetadataIds.Make("imdb", imdb));
            }
        }

        Set(MetadataFields.Ids, ids);

        if (TmdbClient.Text(show, "poster_path") is { Length: > 0 } poster)
        {
            Set(MetadataFields.Poster, [TmdbClient.Images + poster]);
        }

        if (TmdbClient.Text(show, "backdrop_path") is { Length: > 0 } backdrop)
        {
            Set(MetadataFields.Backdrop, [TmdbClient.Images + backdrop]);
        }

        return values;
    }

    private async Task<MetadataFound?> EpisodeAsync(MetadataItem item, IReadOnlyList<string> ids, SimplifiarrSettings settings, CancellationToken cancellationToken)
    {
        // Named by the day it aired, a daily show's episode may have no number at all.
        var aired =
            item.Known is { Aired.Length: > 0 } known ? known.Aired
            : item.EpisodeCode.Length == 0 && MetadataPlanner.AirDateIn(Path.GetFileNameWithoutExtension(item.Path)) is { } date ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;

        if (item.EpisodeCode.Length == 0 && aired is null)
        {
            return null;
        }

        var season = item.Season ?? 0;
        var number = item.Episode ?? 0;
        var byId = false;
        var key = settings.TmdbApiKey.Trim();
        var language = TmdbMovieSource.Language(settings);

        var show = MetadataIds.Get(item.SeriesIds, "tmdb");

        // TMDB can number seasons differently from TVDB (and so from Sonarr).
        // The episode's own TVDB id says which of TMDB's episodes it is.
        if (MetadataIds.Get(ids, "tvdb") is { Length: > 0 } tvdbEpisode &&
            await _tmdb.GetAsync($"/find/{Uri.EscapeDataString(tvdbEpisode)}?external_source=tvdb_id", key, cancellationToken) is { } byTvdb)
        {
            using var found = JsonDocument.Parse(byTvdb);

            var entry = TmdbClient.Array(found.RootElement, "tv_episode_results").FirstOrDefault();

            if (entry.ValueKind == JsonValueKind.Object &&
                TmdbClient.Id(entry, "show_id") is { Length: > 0 } foundShow &&
                entry.TryGetProperty("season_number", out var s) && s.ValueKind == JsonValueKind.Number &&
                entry.TryGetProperty("episode_number", out var n) && n.ValueKind == JsonValueKind.Number)
            {
                show = foundShow;
                season = s.GetInt32();
                number = n.GetInt32();
                byId = true;
            }
        }

        if (show.Length == 0 && MetadataIds.Get(item.SeriesIds, "tvdb") is { Length: > 0 } tvdb)
        {
            show = await FindByAsync(tvdb, "tvdb_id", key, cancellationToken);
        }

        if (show.Length == 0)
        {
            return null;
        }

        // TMDB often puts a show's seasons together, or splits them otherwise:
        // the day it aired tells which of its episodes this is.
        if (!byId && aired is not null && season < 1900)
        {
            if (item.EpisodeCode.Length == 0 || !await AiredAsync(show, season, number, aired, key, language, cancellationToken))
            {
                if (await ByAirDateAsync(show, int.Parse(aired[..4], CultureInfo.InvariantCulture), aired, key, language, cancellationToken) is not { } dated)
                {
                    return new MetadataFound { Source = Name, Match = MetadataMatch.None };
                }

                (season, number) = dated;
            }
        }

        // A season named by its year ("Season 1980") isn't a season TMDB
        // has: the episode is found by the day it aired instead.
        if (season >= 1900)
        {
            if (await ByAirDateAsync(show, season, aired ?? item.Get(MetadataFields.Aired).FirstOrDefault(), key, language, cancellationToken) is not { } dated)
            {
                return null;
            }

            (season, number) = dated;
        }

        var json =
            await _tmdb.GetAsync(
                $"/tv/{Uri.EscapeDataString(show)}/season/{season}?language={Uri.EscapeDataString(language)}",
                key,
                cancellationToken);

        if (json is null)
        {
            return new MetadataFound { Source = Name, Match = MetadataMatch.None };
        }

        using var document = JsonDocument.Parse(json);

        var episode =
            TmdbClient.Array(document.RootElement, "episodes")
                .FirstOrDefault(entry => entry.TryGetProperty("episode_number", out var value) && value.ValueKind == JsonValueKind.Number && value.GetInt32() == number);

        if (episode.ValueKind != JsonValueKind.Object)
        {
            return new MetadataFound { Source = Name, Match = MetadataMatch.None };
        }

        var values = EpisodeValues(episode);

        // For one without a number of its own, TMDB's is the best there is.
        if (item.EpisodeCode.Length == 0)
        {
            values[MetadataFields.Number] = [EpisodeNumbers.Code(season, number)];
        }

        return new MetadataFound
        {
            Source = Name,
            Match = MetadataMatch.Exact,
            FoundAs = $"{(item.EpisodeCode.Length > 0 ? item.EpisodeCode : EpisodeNumbers.Code(season, number))} {TmdbClient.Text(episode, "name")}",
            Link = $"https://www.themoviedb.org/tv/{Uri.EscapeDataString(show)}/season/{season}/episode/{number}",
            Values = values
        };
    }

    /// <summary>Whether TMDB's episode with this number aired around that day (or it doesn't say when).</summary>
    private async Task<bool> AiredAsync(string show, int season, int number, string aired, string key, string language, CancellationToken cancellationToken)
    {
        if (await _tmdb.GetAsync($"/tv/{Uri.EscapeDataString(show)}/season/{season}?language={Uri.EscapeDataString(language)}", key, cancellationToken) is not { } json)
        {
            return false;
        }

        using var document = JsonDocument.Parse(json);

        var episode =
            TmdbClient.Array(document.RootElement, "episodes")
                .FirstOrDefault(entry => entry.TryGetProperty("episode_number", out var value) && value.ValueKind == JsonValueKind.Number && value.GetInt32() == number);

        return episode.ValueKind == JsonValueKind.Object &&
               (!DateOnly.TryParse(TmdbClient.Text(episode, "air_date"), CultureInfo.InvariantCulture, out var there) ||
                !DateOnly.TryParse(aired, CultureInfo.InvariantCulture, out var here) ||
                Math.Abs(there.DayNumber - here.DayNumber) <= 3);
    }

    /// <summary>
    /// TMDB's season and episode for one that aired on <paramref name="aired"/>
    /// ("yyyy-MM-dd"), looking only in the last seasons begun by
    /// <paramref name="year"/>. Null when it isn't found.
    /// </summary>
    private async Task<(int Season, int Episode)?> ByAirDateAsync(string show, int year, string? aired, string key, string language, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(aired) ||
            await _tmdb.GetAsync($"/tv/{Uri.EscapeDataString(show)}?language={Uri.EscapeDataString(language)}", key, cancellationToken) is not { } details)
        {
            return null;
        }

        List<int> seasons;

        using (var document = JsonDocument.Parse(details))
        {
            seasons =
                TmdbClient.Array(document.RootElement, "seasons")
                    .Where(entry =>
                        entry.TryGetProperty("season_number", out var number) && number.ValueKind == JsonValueKind.Number &&
                        TmdbClient.Text(entry, "air_date") is { Length: >= 4 } date &&
                        int.TryParse(date[..4], out var started) && started <= year)
                    .Select(entry => entry.GetProperty("season_number").GetInt32())
                    .OrderByDescending(number => number)
                    .Take(3)
                    .ToList();
        }

        foreach (var season in seasons)
        {
            if (await _tmdb.GetAsync($"/tv/{Uri.EscapeDataString(show)}/season/{season}?language={Uri.EscapeDataString(language)}", key, cancellationToken) is not { } json)
            {
                continue;
            }

            using var document = JsonDocument.Parse(json);

            var episode =
                TmdbClient.Array(document.RootElement, "episodes")
                    .FirstOrDefault(entry => TmdbClient.Text(entry, "air_date") == aired);

            if (episode.ValueKind == JsonValueKind.Object &&
                episode.TryGetProperty("episode_number", out var number) && number.ValueKind == JsonValueKind.Number)
            {
                return (season, number.GetInt32());
            }
        }

        return null;
    }

    /// <summary>Every field from one episode in a season's details.</summary>
    public static Dictionary<string, List<string>> EpisodeValues(JsonElement episode)
    {
        var values = new Dictionary<string, List<string>>();

        void Set(string field, IEnumerable<string> list) => Put(values, field, list);

        Set(MetadataFields.Title, [TmdbClient.Text(episode, "name")]);
        Set(MetadataFields.Plot, [TmdbClient.Text(episode, "overview")]);
        Set(MetadataFields.Aired, [TmdbClient.Text(episode, "air_date")]);
        Set(MetadataFields.Rating, [TmdbClient.Rating(episode)]);

        var crew = TmdbClient.Array(episode, "crew").ToList();

        Set(MetadataFields.Directors, crew.Where(person => TmdbClient.Text(person, "job") == "Director").Select(person => TmdbClient.Text(person, "name")));
        Set(MetadataFields.Writers, crew.Where(person => TmdbClient.Text(person, "department") == "Writing").Select(person => TmdbClient.Text(person, "name")).Take(5));
        Set(MetadataFields.Cast, Cast(TmdbClient.Array(episode, "guest_stars")));

        if (TmdbClient.Id(episode) is { Length: > 0 } id)
        {
            Set(MetadataFields.Ids, [MetadataIds.Make("tmdb", id)]);
        }

        if (TmdbClient.Text(episode, "still_path") is { Length: > 0 } still)
        {
            Set(MetadataFields.Thumb, [TmdbClient.Images + still]);
        }

        return values;
    }

    private static IEnumerable<string> Cast(IEnumerable<JsonElement> people) =>
        people
            .Take(CastKept)
            .Select(person => TmdbClient.Text(person, "character") is { Length: > 0 } role
                ? $"{TmdbClient.Text(person, "name")}{MetadataFields.CastSeparator}{role}"
                : TmdbClient.Text(person, "name"));

    internal static void Put(Dictionary<string, List<string>> values, string field, IEnumerable<string> list)
    {
        var kept = list.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()).Distinct().ToList();

        if (kept.Count > 0)
        {
            values[field] = kept;
        }
    }
}
