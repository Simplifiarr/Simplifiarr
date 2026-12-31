using System.Net.Http.Headers;
using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>A release (one edition of an album) as MusicBrainz has it.</summary>
public sealed record MbRelease(
    string Id,
    string Title,
    string Artist,
    string? Year,
    string? Country,
    string? Disambiguation,
    IReadOnlyList<MbMedium> Media)
{
    public int TrackCount => Media.Sum(medium => medium.Tracks.Count);

    /// <summary>Where it was found, one of <see cref="MusicAlbumSources"/>; only MusicBrainz's releases carry its ids.</summary>
    public string Source { get; init; } = MusicAlbumSources.MusicBrainz;

    /// <summary>Its page on the source's site, when that isn't MusicBrainz.</summary>
    public string? Link { get; init; }

    public string Url => Link ?? $"https://musicbrainz.org/release/{Id}";

    /// <summary>The album this is an edition of.</summary>
    public string? ReleaseGroupId { get; init; }

    /// <summary>The first credited artist's id.</summary>
    public string? ArtistId { get; init; }

    /// <summary>Its genres, the most voted first.</summary>
    public IReadOnlyList<string> Genres { get; init; } = [];

    /// <summary>Its barcode (UPC/EAN), when the source lists one: the surest way to find it on MusicBrainz.</summary>
    public string? Barcode { get; init; }

    /// <summary>What kind of release its album is: "Album", "Single", "EP" (MusicBrainz only).</summary>
    public string? PrimaryType { get; init; }

    /// <summary>"Compilation", "Live", "Soundtrack" and the like (MusicBrainz only).</summary>
    public IReadOnlyList<string> SecondaryTypes { get; init; } = [];

    /// <summary>"Official", "Promotion", "Bootleg" (MusicBrainz only).</summary>
    public string? Status { get; init; }
}

/// <summary>A recording a search by title found, and the releases it's on.</summary>
public sealed record MbRecordingHit(string Id, string Title, string Artist, int? LengthMs, IReadOnlyList<string> ReleaseIds);

public sealed record MbMedium(int Position, string? Format, IReadOnlyList<MbTrack> Tracks);

public sealed record MbTrack(int Position, string Title, string Artist)
{
    /// <summary>This track on this release.</summary>
    public string? Id { get; init; }

    /// <summary>The recording, the same on every release it's on.</summary>
    public string? RecordingId { get; init; }

    /// <summary>The first credited artist's id.</summary>
    public string? ArtistId { get; init; }

    /// <summary>How long it is on this release, in milliseconds, when MusicBrainz knows.</summary>
    public int? LengthMs { get; init; }
}

public interface IMusicBrainzClient : IMusicAlbumSource
{
    /// <summary>One release by its id, or null when MusicBrainz doesn't have it (or can't be reached: see <paramref name="answer"/>).</summary>
    Task<MbRelease?> GetReleaseAsync(string id, MusicLookupAnswer? answer = null);

    /// <summary>The genres of an album (release group), the most voted first.</summary>
    Task<IReadOnlyList<string>> GetReleaseGroupGenresAsync(string id);

    /// <summary>The releases with this barcode, the closest track count first (two requests at most, not a search by name).</summary>
    IAsyncEnumerable<MbRelease> FindByBarcodeAsync(string barcode, int trackCount, MusicLookupAnswer? answer = null, CancellationToken cancellationToken = default);

    /// <summary>Every edition of an album (release group), with their tracks: one request.</summary>
    Task<IReadOnlyList<MbRelease>> GetEditionsAsync(string releaseGroupId, MusicLookupAnswer? answer = null) =>
        Task.FromResult<IReadOnlyList<MbRelease>>([]);

    /// <summary>Recordings of this title by this artist, with their lengths and the releases they're on.</summary>
    Task<IReadOnlyList<MbRecordingHit>> FindRecordingsAsync(string title, string artist, MusicLookupAnswer? answer = null) =>
        Task.FromResult<IReadOnlyList<MbRecordingHit>>([]);
}

/// <summary>
/// Asks MusicBrainz (free, no account) about albums. Its rules: no more
/// than one request a second, and a User-Agent naming the app and a way to
/// reach its maker; that is the project's GitHub page, never anything of
/// the person using Simplifiarr.
/// </summary>
public sealed class MusicBrainzClient : IMusicBrainzClient
{
    private const string Api = "https://musicbrainz.org/ws/2/";

    private const string Includes = "recordings+artist-credits+genres+release-groups";

    /// <summary>Lookups by id change rarely, so they're kept this long; searches are always asked again.</summary>
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);

    private static readonly SemaphoreSlim OneAtATime = new(1, 1);
    private static DateTime _lastRequestUtc = DateTime.MinValue;

    /// <summary>After it turns a request away (busy, down), nothing is asked of it until then.</summary>
    private static DateTime _restUntilUtc = DateTime.MinValue;

    /// <summary>How long it's left alone after turning a request away: 10 seconds was often too soon (it turned the next one away too).</summary>
    private static readonly TimeSpan Rest = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The least time between two requests. Its rule is one a second, but
    /// at that pace it turns most away after a few: the limit is counted per
    /// address, and an address is often shared. Every two seconds gets
    /// more through.
    /// </summary>
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(2);

    /// <summary>How many times a patient request is sent before it's left for the next round.</summary>
    private const int PatientTries = 3;

    /// <summary>It turned a request away a moment ago and is being left alone for a few seconds.</summary>
    private static bool IsResting => _restUntilUtc > DateTime.UtcNow;

    private static DateTime Max(DateTime one, DateTime other) => one > other ? one : other;

    /// <summary>The most search results whose track lists are fetched for one album name.</summary>
    private const int Candidates = 4;

    private readonly HttpClient _http;
    private readonly string? _cacheFolder;

    public string Name => MusicAlbumSources.MusicBrainz;

    public MusicBrainzClient(HttpClient http, IUpdateService updates, string? cacheFolder = null)
    {
        _http = http;
        _cacheFolder = cacheFolder ?? Path.Combine(AppPaths.DataDirectory, "musicbrainz");
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.UserAgent.Clear();
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"Simplifiarr/{updates.CurrentVersion} ( https://github.com/{UpdateService.Repository} )");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async IAsyncEnumerable<MbRelease> FindReleasesAsync(
        string artist,
        string album,
        int trackCount,
        string? year,
        MusicLookupAnswer? answer = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var query = $"release:\"{Escape(album)}\"" + (string.IsNullOrWhiteSpace(artist) ? string.Empty : $" AND artist:\"{Escape(artist)}\"");

        var ids = await SearchAsync(query, trackCount, year, answer);

        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (await GetReleaseAsync(id, answer) is { } release)
            {
                yield return release;
            }
        }
    }

    public async IAsyncEnumerable<MbRelease> FindByBarcodeAsync(
        string barcode,
        int trackCount,
        MusicLookupAnswer? answer = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var digits = new string(barcode.Where(char.IsAsciiDigit).ToArray());

        if (digits.Length < 8)
        {
            yield break;
        }

        // A barcode is usually one release: only the likeliest is fetched.
        foreach (var id in (await SearchAsync($"barcode:{digits}", trackCount, null, answer)).Take(1))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (await GetReleaseAsync(id, answer) is { } release)
            {
                yield return release;
            }
        }
    }

    // The ids of the search's releases, the likeliest first.
    private async Task<List<string>> SearchAsync(string query, int trackCount, string? year, MusicLookupAnswer? answer)
    {
        using var search = await GetAsync($"release/?query={Uri.EscapeDataString(query)}&limit=25&fmt=json", answer: answer);

        if (search is null || !search.RootElement.TryGetProperty("releases", out var found))
        {
            return [];
        }

        // Of the good name matches, the editions that look most like the
        // folder: about as many tracks (not fewer), then the same year.
        return
            found.EnumerateArray()
                .Select(release => (
                    Id: Text(release, "id"),
                    Score: release.TryGetProperty("score", out var score) && score.TryGetInt32(out var value) ? value : 0,
                    Tracks: release.TryGetProperty("track-count", out var count) && count.TryGetInt32(out var tracks) ? tracks : 0,
                    Year: Text(release, "date") is { Length: >= 4 } date ? date[..4] : null,
                    Official: Text(release, "status") == "Official"))
                .Where(release => release.Id.Length > 0 && release.Score >= 70)
                .OrderBy(release => release.Tracks >= trackCount ? release.Tracks - trackCount : (trackCount - release.Tracks) * 3)
                .ThenByDescending(release => year is not null && release.Year == year)
                .ThenByDescending(release => release.Official)
                .ThenByDescending(release => release.Score)
                .Take(Candidates)
                .Select(release => release.Id)
                .ToList();
    }

    public async Task<MbRelease?> GetReleaseAsync(string id, MusicLookupAnswer? answer = null)
    {
        if (!Guid.TryParse(id, out var guid))
        {
            return null;
        }

        using var detail = await GetAsync($"release/{guid:D}?inc={Includes}&fmt=json", cache: true, answer: answer);

        return detail is null ? null : Parse(detail.RootElement);
    }

    public async Task<IReadOnlyList<MbRelease>> GetEditionsAsync(string releaseGroupId, MusicLookupAnswer? answer = null)
    {
        if (!Guid.TryParse(releaseGroupId, out var guid))
        {
            return [];
        }

        using var editions = await GetAsync($"release?release-group={guid:D}&inc=recordings+artist-credits+release-groups&limit=50&fmt=json", cache: true, answer: answer);

        return editions is not null && editions.RootElement.TryGetProperty("releases", out var releases)
            ? releases.EnumerateArray().Select(Parse).Where(release => release.Id.Length > 0).ToList()
            : [];
    }

    public async Task<IReadOnlyList<MbRecordingHit>> FindRecordingsAsync(string title, string artist, MusicLookupAnswer? answer = null)
    {
        var query = $"recording:\"{Escape(title)}\"" + (string.IsNullOrWhiteSpace(artist) ? string.Empty : $" AND artist:\"{Escape(artist)}\"");

        using var search = await GetAsync($"recording/?query={Uri.EscapeDataString(query)}&limit=10&fmt=json", answer: answer);

        if (search is null || !search.RootElement.TryGetProperty("recordings", out var recordings))
        {
            return [];
        }

        return recordings.EnumerateArray()
            .Where(recording => !recording.TryGetProperty("score", out var score) || score.ValueKind != JsonValueKind.Number || !score.TryGetInt32(out var value) || value >= 80)
            .Select(recording => new MbRecordingHit(
                Text(recording, "id"),
                Text(recording, "title"),
                Credit(recording) ?? string.Empty,
                recording.TryGetProperty("length", out var length) && length.ValueKind == JsonValueKind.Number && length.TryGetInt32(out var ms) ? ms : null,
                recording.TryGetProperty("releases", out var on)
                    ? on.EnumerateArray()
                        // The likeliest home first: official, then an album before an EP before a single, then not a compilation or live.
                        .OrderBy(release => Text(release, "status") == "Official" ? 0 : 1)
                        .ThenBy(release => release.TryGetProperty("release-group", out var group)
                            ? Text(group, "primary-type") switch { "Album" => 0, "EP" => 1, "Single" => 2, _ => 3 }
                            : 3)
                        .ThenBy(release => release.TryGetProperty("release-group", out var group) && group.TryGetProperty("secondary-types", out var types) && types.ValueKind == JsonValueKind.Array
                            ? types.GetArrayLength()
                            : 0)
                        .Select(release => Text(release, "id"))
                        .Where(id => id.Length > 0)
                        .ToList()
                    : []))
            .Where(hit => hit.Id.Length > 0)
            .ToList();
    }

    public async Task<IReadOnlyList<string>> GetReleaseGroupGenresAsync(string id)
    {
        if (!Guid.TryParse(id, out var guid))
        {
            return [];
        }

        using var group = await GetAsync($"release-group/{guid:D}?inc=genres&fmt=json", cache: true);

        return group is null ? [] : Genres(group.RootElement);
    }

    /// <summary>
    /// Genres as MusicBrainz votes them: the three with the most votes, in
    /// title case ("alternative rock" becomes "Alternative Rock").
    /// </summary>
    public static IReadOnlyList<string> Genres(JsonElement element) =>
        element.TryGetProperty("genres", out var genres) && genres.ValueKind == JsonValueKind.Array
            ? genres.EnumerateArray()
                .Select(genre => (Name: Text(genre, "name"), Count: genre.TryGetProperty("count", out var count) && count.TryGetInt32(out var votes) ? votes : 0))
                .Where(genre => genre.Name.Length > 0)
                .OrderByDescending(genre => genre.Count)
                .Take(3)
                .Select(genre => System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(genre.Name))
                .ToList()
            : [];

    public static MbRelease Parse(JsonElement release)
    {
        var media =
            release.TryGetProperty("media", out var mediaList)
                ? mediaList.EnumerateArray()
                    .Select(medium => new MbMedium(
                        medium.TryGetProperty("position", out var position) && position.TryGetInt32(out var number) ? number : 1,
                        Text(medium, "format"),
                        medium.TryGetProperty("tracks", out var tracks)
                            ? tracks.EnumerateArray()
                                .Select(track => new MbTrack(
                                    track.TryGetProperty("position", out var trackPosition) && trackPosition.TryGetInt32(out var trackNumber) ? trackNumber : 0,
                                    Text(track, "title"),
                                    Credit(track) ?? Credit(release) ?? string.Empty)
                                {
                                    Id = Text(track, "id") is { Length: > 0 } trackId ? trackId : null,
                                    RecordingId = track.TryGetProperty("recording", out var recording) && Text(recording, "id") is { Length: > 0 } recordingId ? recordingId : null,
                                    ArtistId = FirstArtistId(track) ?? FirstArtistId(release),
                                    LengthMs = track.TryGetProperty("length", out var length) && length.ValueKind == JsonValueKind.Number && length.TryGetInt32(out var ms) ? ms
                                        : track.TryGetProperty("recording", out var heard) && heard.TryGetProperty("length", out var heardLength) && heardLength.ValueKind == JsonValueKind.Number && heardLength.TryGetInt32(out var heardMs) ? heardMs
                                        : null
                                })
                                .ToList()
                            : []))
                    .ToList()
                : [];

        var date = Text(release, "date");

        return new MbRelease(
            Text(release, "id"),
            Text(release, "title"),
            Credit(release) ?? string.Empty,
            date.Length >= 4 ? date[..4] : null,
            Text(release, "country") is { Length: > 0 } country ? country : null,
            Text(release, "disambiguation") is { Length: > 0 } note ? note : null,
            media)
        {
            ReleaseGroupId = release.TryGetProperty("release-group", out var group) && Text(group, "id") is { Length: > 0 } groupId ? groupId : null,
            ArtistId = FirstArtistId(release),
            Genres = Genres(release) is { Count: > 0 } genres ? genres : group.ValueKind == JsonValueKind.Object ? Genres(group) : [],
            PrimaryType = group.ValueKind == JsonValueKind.Object && Text(group, "primary-type") is { Length: > 0 } type ? type : null,
            SecondaryTypes = group.ValueKind == JsonValueKind.Object && group.TryGetProperty("secondary-types", out var types) && types.ValueKind == JsonValueKind.Array
                ? types.EnumerateArray().Select(kind => kind.GetString() ?? string.Empty).Where(kind => kind.Length > 0).ToList()
                : [],
            Status = Text(release, "status") is { Length: > 0 } status ? status : null
        };
    }

    private static string? FirstArtistId(JsonElement element) =>
        element.TryGetProperty("artist-credit", out var credits) &&
        credits.ValueKind == JsonValueKind.Array &&
        credits.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } first &&
        first.TryGetProperty("artist", out var artist) &&
        Text(artist, "id") is { Length: > 0 } id
            ? id
            : null;

    // "Artist A & Artist B", the way MusicBrainz joins its credits.
    private static string? Credit(JsonElement element)
    {
        if (!element.TryGetProperty("artist-credit", out var credits) || credits.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var text = string.Concat(credits.EnumerateArray().Select(credit => Text(credit, "name") + Text(credit, "joinphrase")));

        return text.Length > 0 ? text : null;
    }

    private async Task<JsonDocument?> GetAsync(string path, bool cache = false, MusicLookupAnswer? answer = null)
    {
        var cached = cache && _cacheFolder is not null ? Path.Combine(_cacheFolder, CacheName(path)) : null;

        if (cached is not null && File.Exists(cached) && DateTime.UtcNow - File.GetLastWriteTimeUtc(cached) < KeepFor && FreshLookups.Allows(File.GetLastWriteTimeUtc(cached)))
        {
            try
            {
                return JsonDocument.Parse(await File.ReadAllTextAsync(cached));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                // Asked of MusicBrainz again below.
            }
        }

        // Turning requests away: every request now would only be counted
        // against this address too. A first look leaves it for later; a
        // patient one (or one with nobody to tell) waits.
        var patient = answer is null || answer.Patient;

        if (!patient && IsResting)
        {
            answer!.Unanswered = true;

            return null;
        }

        await OneAtATime.WaitAsync();

        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var wait = Max(_lastRequestUtc + Gap, _restUntilUtc) - DateTime.UtcNow;

                if (wait > TimeSpan.Zero)
                {
                    if (!patient && _restUntilUtc > DateTime.UtcNow)
                    {
                        answer!.Unanswered = true;

                        return null;
                    }

                    await Task.Delay(wait);
                }

                _lastRequestUtc = DateTime.UtcNow;

                using var response = await _http.GetAsync(Api + path);

                // Busy or down (5xx) isn't the same as "it has nothing": it
                // rests, and a patient request asks again once it has.
                if ((int)response.StatusCode >= 500)
                {
                    _restUntilUtc = DateTime.UtcNow + Rest;

                    if (patient && attempt < PatientTries)
                    {
                        continue;
                    }

                    if (answer is not null)
                    {
                        answer.Unanswered = true;
                    }
                }

                if (!response.IsSuccessStatusCode)
                {
                    AppLog.Warn($"MusicBrainz answered {(int)response.StatusCode} for {path.Split('?')[0]}.");

                    return null;
                }

                var text = await response.Content.ReadAsStringAsync();
                var document = JsonDocument.Parse(text);

                if (cached is not null)
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
                        await File.WriteAllTextAsync(cached, text);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        AppLog.Warn($"Couldn't keep MusicBrainz's answer: {exception.Message}");
                    }
                }

                return document;
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            AppLog.Warn($"Couldn't reach MusicBrainz: {exception.Message}");

            if (exception is not JsonException)
            {
                _restUntilUtc = DateTime.UtcNow + Rest;
            }

            if (exception is not JsonException && answer is not null)
            {
                answer.Unanswered = true;
            }

            return null;
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    // "release/0b6b...?inc=...": the kind and id, which is all that differs between lookups.
    // A browse ("release?release-group=...") is told apart by what it browses.
    private static string CacheName(string path)
    {
        var parts = path.Split('?');
        var name = parts[0].Contains('/') || parts.Length == 1 ? parts[0] : parts[0] + "-" + parts[1].Split('&')[0];

        return string.Concat(name.Select(character => char.IsLetterOrDigit(character) || character == '-' ? character : '_')) + ".json";
    }

    // Lucene's special characters, escaped.
    private static string Escape(string text) =>
        string.Concat(text.Select(character => "+-&|!(){}[]^\"~*?:\\/".Contains(character) ? "\\" + character : character.ToString()));

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
}
