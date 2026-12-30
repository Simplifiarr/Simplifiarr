using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// AniDB, for anime only. AniDB bans clients that ask too much, so this is
/// careful: it needs a client registered at AniDB, asks at most once every
/// 2.5 seconds, keeps every answer on disk for a week, downloads the title
/// list at most once a day, and stops for an hour if AniDB complains. A
/// show is only looked up when it already has an AniDB id or its name
/// matches exactly one anime; an episode by its number in season 1, or its
/// running number, which is how AniDB numbers a series.
/// </summary>
public partial class AniDbSource : IMetadataSource
{
    public const string SourceName = "AniDB";

    private const string Api = "http://api.anidb.net:9001/httpapi";
    private const string TitlesUrl = "https://anidb.net/api/anime-titles.xml.gz";
    private const string Pictures = "https://cdn-eu.anidb.net/images/main/";
    private const int CastKept = 15;

    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan AnimeKeptFor = TimeSpan.FromDays(7);
    private static readonly TimeSpan TitlesKeptFor = TimeSpan.FromDays(1);

    private readonly HttpClient _httpClient;
    private readonly string _folder;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime _lastAskedUtc = DateTime.MinValue;
    private DateTime _pausedUntilUtc = DateTime.MinValue;
    private Dictionary<string, HashSet<string>>? _titles;
    private DateTime _titlesLoadedUtc;

    public AniDbSource(HttpClient httpClient, string? folder = null)
    {
        _httpClient = httpClient;
        _folder = folder ?? Path.Combine(AppPaths.DataDirectory, "anidb");
    }

    public string Name => SourceName;

    public MetadataKind Kind => MetadataKind.Tv;

    public bool IsMatcher => false;

    public IReadOnlyCollection<string> Provides { get; } =
    [
        MetadataFields.OriginalTitle,
        MetadataFields.Year,
        MetadataFields.Plot,
        MetadataFields.Studios,
        MetadataFields.Rating,
        MetadataFields.Cast,
        MetadataFields.Ids,
        MetadataFields.Poster,
        MetadataFields.Title,
        MetadataFields.Aired
    ];

    public string? NotReady(SimplifiarrSettings settings) =>
        string.IsNullOrWhiteSpace(settings.AniDbClientName)
            ? "Register a client at AniDB and add its name in Settings to use AniDB for anime."
            : null;

    public async Task<MetadataFound?> LookupAsync(
        MetadataItem item,
        IReadOnlyList<string> ids,
        SimplifiarrSettings settings,
        string? chosenId,
        CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow < _pausedUntilUtc)
        {
            return null;
        }

        try
        {
            return item.Level == MetadataLevel.Episode
                ? await EpisodeAsync(item, settings, cancellationToken)
                : await SeriesAsync(item, ids, settings, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or System.Xml.XmlException or InvalidDataException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // AniDB only adds to the other sources: a failure here leaves the item to them.
            AppLog.Warn($"AniDB lookup failed: {exception.Message}");

            return null;
        }
    }

    private async Task<MetadataFound?> SeriesAsync(MetadataItem item, IReadOnlyList<string> ids, SimplifiarrSettings settings, CancellationToken cancellationToken)
    {
        var aid = MetadataIds.Get(ids, "anidb");

        if (aid.Length == 0)
        {
            if (!IsAnime(item))
            {
                return null;
            }

            aid = await FindAsync(item, cancellationToken) ?? string.Empty;
        }

        if (aid.Length == 0 || await AnimeAsync(aid, settings, cancellationToken) is not { } anime)
        {
            return null;
        }

        var values = SeriesValues(anime, TmdbMovieSource.Language(settings).Split('-')[0]);

        return new MetadataFound
        {
            Source = Name,
            FoundAs = MainTitle(anime),
            Link = $"https://anidb.net/anime/{aid}",
            Values = values
        };
    }

    private async Task<MetadataFound?> EpisodeAsync(MetadataItem item, SimplifiarrSettings settings, CancellationToken cancellationToken)
    {
        // AniDB counts a long show through, so a later season's episode is
        // found by its running number, provided the day it aired agrees.
        if ((item.Season == 1 ? item.Episode : item.Known?.Absolute) is not { } number ||
            MetadataIds.Get(item.SeriesIds, "anidb") is not { Length: > 0 } aid ||
            await AnimeAsync(aid, settings, cancellationToken) is not { } anime)
        {
            return null;
        }

        var episode =
            anime.Root?.Element("episodes")?.Elements("episode")
                .FirstOrDefault(entry =>
                    entry.Element("epno") is { } epno &&
                    (string?)epno.Attribute("type") == "1" &&
                    int.TryParse(epno.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var found) &&
                    found == number);

        if (episode is null)
        {
            return null;
        }

        var agrees =
            DateOnly.TryParse(item.Known?.Aired, CultureInfo.InvariantCulture, out var here) &&
            DateOnly.TryParse((string?)episode.Element("airdate"), CultureInfo.InvariantCulture, out var there)
                ? Math.Abs(here.DayNumber - there.DayNumber) <= 3
                : item.Season == 1;

        if (!agrees)
        {
            return null;
        }

        return new MetadataFound
        {
            Source = Name,
            FoundAs = $"{item.EpisodeCode} {EpisodeTitle(episode, "en")}".Trim(),
            Link = $"https://anidb.net/episode/{(string?)episode.Attribute("id")}",
            Values = EpisodeValues(episode, TmdbMovieSource.Language(settings).Split('-')[0])
        };
    }

    /// <summary>Anime: AniDB knows it already, it's tagged as anime, or its original title is Japanese.</summary>
    public static bool IsAnime(MetadataItem item) =>
        MetadataIds.Get(item.Get(MetadataFields.Ids), "anidb").Length > 0 ||
        item.Get(MetadataFields.Genres).Any(genre => genre.Equals("Anime", StringComparison.OrdinalIgnoreCase)) ||
        item.Get(MetadataFields.Genres).Any(genre => genre.Equals("Animation", StringComparison.OrdinalIgnoreCase)) &&
        item.Get(MetadataFields.OriginalTitle).Any(title => Japanese().IsMatch(title));

    /// <summary>The anime with exactly this name (any of its titles), or null when none or several do.</summary>
    private async Task<string?> FindAsync(MetadataItem item, CancellationToken cancellationToken)
    {
        var titles = await TitlesAsync(cancellationToken);

        foreach (var name in new[] { item.Name }.Concat(item.Get(MetadataFields.OriginalTitle)))
        {
            if (titles.TryGetValue(TmdbMovieSource.Normal(name), out var aids) && aids.Count == 1)
            {
                return aids.First();
            }
        }

        return null;
    }

    public static Dictionary<string, List<string>> SeriesValues(XDocument anime, string language)
    {
        var values = new Dictionary<string, List<string>>();
        var root = anime.Root!;

        void Set(string field, IEnumerable<string> list) => TmdbTvSource.Put(values, field, list);

        var titles = root.Element("titles")?.Elements("title").ToList() ?? [];

        Set(MetadataFields.Title, [Title(titles, language, "official") ?? Title(titles, "en", "official") ?? MainTitle(anime)]);
        Set(MetadataFields.OriginalTitle, [Title(titles, "ja", "official") ?? string.Empty]);
        Set(MetadataFields.Plot, [Clean((string?)root.Element("description") ?? string.Empty)]);

        if (((string?)root.Element("startdate") ?? string.Empty) is { Length: >= 4 } start)
        {
            Set(MetadataFields.Year, [start[..4]]);
        }

        if (root.Element("ratings")?.Element("permanent") is { } rating &&
            double.TryParse(rating.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var score))
        {
            Set(MetadataFields.Rating, [score.ToString("0.0", CultureInfo.InvariantCulture)]);
        }

        Set(
            MetadataFields.Studios,
            root.Element("creators")?.Elements("name")
                .Where(creator => (string?)creator.Attribute("type") == "Animation Work")
                .Select(creator => creator.Value) ?? []);

        Set(
            MetadataFields.Cast,
            root.Element("characters")?.Elements("character")
                .Where(character => (string?)character.Attribute("type") is "main character in" or "secondary cast in")
                .Where(character => character.Element("seiyuu") is not null)
                .OrderBy(character => (string?)character.Attribute("type") == "main character in" ? 0 : 1)
                .Take(CastKept)
                .Select(character => $"{character.Element("seiyuu")!.Value}{MetadataFields.CastSeparator}{(string?)character.Element("name")}") ?? []);

        if ((string?)root.Attribute("id") is { Length: > 0 } aid)
        {
            Set(MetadataFields.Ids, [MetadataIds.Make("anidb", aid)]);
        }

        if ((string?)root.Element("picture") is { Length: > 0 } picture)
        {
            Set(MetadataFields.Poster, [Pictures + picture]);
        }

        return values;
    }

    public static Dictionary<string, List<string>> EpisodeValues(XElement episode, string language)
    {
        var values = new Dictionary<string, List<string>>();

        void Set(string field, IEnumerable<string> list) => TmdbTvSource.Put(values, field, list);

        Set(MetadataFields.Title, [EpisodeTitle(episode, language) is { Length: > 0 } title ? title : EpisodeTitle(episode, "en")]);
        Set(MetadataFields.Plot, [Clean((string?)episode.Element("summary") ?? string.Empty)]);
        Set(MetadataFields.Aired, [(string?)episode.Element("airdate") ?? string.Empty]);

        if (episode.Element("rating") is { } rating &&
            double.TryParse(rating.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var score))
        {
            Set(MetadataFields.Rating, [score.ToString("0.0", CultureInfo.InvariantCulture)]);
        }

        if ((string?)episode.Attribute("id") is { Length: > 0 } id)
        {
            Set(MetadataFields.Ids, [MetadataIds.Make("anidb", id)]);
        }

        return values;
    }

    private static string EpisodeTitle(XElement episode, string language) =>
        episode.Elements("title").FirstOrDefault(title => Lang(title) == language)?.Value ?? string.Empty;

    private static string MainTitle(XDocument anime) =>
        anime.Root?.Element("titles")?.Elements("title").FirstOrDefault(title => (string?)title.Attribute("type") == "main")?.Value ?? string.Empty;

    private static string? Title(List<XElement> titles, string language, string type) =>
        titles.FirstOrDefault(title => Lang(title) == language && (string?)title.Attribute("type") == type)?.Value;

    private static string? Lang(XElement element) =>
        (string?)element.Attribute(XNamespace.Xml + "lang");

    /// <summary>AniDB's text links ("http://anidb.net/ch123 [Name]") as their names, and its source notes gone.</summary>
    public static string Clean(string text)
    {
        var plain = AniDbLink().Replace(text, "$1");

        plain = SourceNote().Replace(plain, string.Empty);

        return plain.Trim();
    }

    /// <summary>One anime's record, from disk when it was asked within the week.</summary>
    private async Task<XDocument?> AnimeAsync(string aid, SimplifiarrSettings settings, CancellationToken cancellationToken)
    {
        if (!int.TryParse(aid, NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            return null;
        }

        var path = Path.Combine(_folder, $"anime-{aid}.xml");

        if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < AnimeKeptFor)
        {
            return XDocument.Load(path);
        }

        var url =
            $"{Api}?request=anime&client={Uri.EscapeDataString(settings.AniDbClientName.Trim().ToLowerInvariant())}" +
            $"&clientver={Math.Max(1, settings.AniDbClientVersion)}&protover=1&aid={aid}";

        var text = await AskAsync(url, cancellationToken);

        if (text is null)
        {
            return null;
        }

        var document = XDocument.Parse(text);

        if (document.Root?.Name.LocalName == "error")
        {
            var why = document.Root.Value;

            // Anything but "no such anime" means stop asking for a while.
            if (!why.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                _pausedUntilUtc = DateTime.UtcNow.AddHours(1);
                AppLog.Warn($"AniDB said \"{why}\"; not asking it again for an hour.");
            }

            return null;
        }

        Directory.CreateDirectory(_folder);
        await File.WriteAllTextAsync(path, text, cancellationToken);

        return document;
    }

    /// <summary>Every anime title, normalised, with the anime ids that have it.</summary>
    private async Task<Dictionary<string, HashSet<string>>> TitlesAsync(CancellationToken cancellationToken)
    {
        if (_titles is not null && DateTime.UtcNow - _titlesLoadedUtc < TitlesKeptFor)
        {
            return _titles;
        }

        var path = Path.Combine(_folder, "anime-titles.xml");

        if (!File.Exists(path) || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) >= TitlesKeptFor)
        {
            var text = await AskAsync(TitlesUrl, cancellationToken);

            if (text is not null && text.Contains("<animetitles", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(_folder);
                await File.WriteAllTextAsync(path, text, cancellationToken);
            }
        }

        var titles = new Dictionary<string, HashSet<string>>();

        if (File.Exists(path))
        {
            foreach (var anime in XDocument.Load(path).Root?.Elements("anime") ?? [])
            {
                var aid = (string?)anime.Attribute("aid") ?? string.Empty;

                foreach (var title in anime.Elements("title"))
                {
                    var key = TmdbMovieSource.Normal(title.Value);

                    if (key.Length > 0 && aid.Length > 0)
                    {
                        if (!titles.TryGetValue(key, out var aids))
                        {
                            titles[key] = aids = [];
                        }

                        aids.Add(aid);
                    }
                }
            }
        }

        _titles = titles;
        _titlesLoadedUtc = DateTime.UtcNow;

        return titles;
    }

    /// <summary>One request, never sooner than 2.5 seconds after the last; the body unzipped.</summary>
    private async Task<string?> AskAsync(string url, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);

        try
        {
            var wait = _lastAskedUtc + Gap - DateTime.UtcNow;

            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, cancellationToken);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);

            request.Headers.TryAddWithoutValidation("User-Agent", "Simplifiarr");
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");

            try
            {
                using var response = await _httpClient.SendAsync(request, cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    if ((int)response.StatusCode is 403 or 429 or >= 500)
                    {
                        _pausedUntilUtc = DateTime.UtcNow.AddHours(1);
                        AppLog.Warn($"AniDB answered {(int)response.StatusCode}; not asking it again for an hour.");
                    }

                    return null;
                }

                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);

                return Unzipped(bytes);
            }
            finally
            {
                _lastAskedUtc = DateTime.UtcNow;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public static string Unzipped(byte[] bytes)
    {
        if (bytes.Length > 2 && bytes[0] == 0x1F && bytes[1] == 0x8B)
        {
            using var zipped = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
            using var reader = new StreamReader(zipped);

            return reader.ReadToEnd();
        }

        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    [GeneratedRegex(@"https?://anidb\.net/\S+\s*\[([^\]]+)\]")]
    private static partial Regex AniDbLink();

    [GeneratedRegex(@"\n*\s*(Source|Note):.*$", RegexOptions.Singleline)]
    private static partial Regex SourceNote();

    [GeneratedRegex(@"[\p{IsHiragana}\p{IsKatakana}\p{IsCJKUnifiedIdeographs}]")]
    private static partial Regex Japanese();
}
