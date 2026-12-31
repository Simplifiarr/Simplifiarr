using System.Collections.Concurrent;
using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Finds covers for the albums, books and audiobooks Jellyfin shows
/// without one, and adds the ones chosen.
/// </summary>
public interface ICoverService
{
    /// <summary>Every title (or album artist) of this kind in Jellyfin, with or without a cover.</summary>
    Task<IReadOnlyList<CoverItem>> AllAsync(CoverKind kind);

    /// <summary>Titles of this kind without a cover, or with a broken one, less any skipped.</summary>
    Task<IReadOnlyList<CoverItem>> MissingAsync(CoverKind kind);

    /// <summary>
    /// Asks Jellyfin for each of these titles' covers, to find the ones it
    /// lists but can't show, telling <paramref name="done"/> how many are
    /// checked. Ones that showed a short while ago aren't asked for again.
    /// <see cref="Marked"/> gives the outcome.
    /// </summary>
    Task CheckAsync(IReadOnlyList<CoverItem> items, Action<int, int>? done = null, CancellationToken cancellation = default);

    /// <summary>These titles, with the covers found broken counted as missing.</summary>
    IReadOnlyList<CoverItem> Marked(IEnumerable<CoverItem> items);

    /// <summary>What was found for this title earlier, if anything.</summary>
    CoverSuggestion? Found(string itemId);

    /// <summary>Looks for this title's cover on the cover sites.</summary>
    Task<CoverSuggestion> FindAsync(CoverItem item, CancellationToken cancellation = default);

    /// <summary>
    /// Looks for every one of these, a few at a time, telling
    /// <paramref name="found"/> as each one is done.
    /// </summary>
    Task FindManyAsync(IReadOnlyList<CoverItem> items, Action<CoverSuggestion> found, CancellationToken cancellation = default);

    /// <summary>
    /// Adds each chosen cover: saved next to the title when it has a folder
    /// of its own, then picked up by Jellyfin; given to Jellyfin directly
    /// when it can't be saved there or Jellyfin doesn't pick it up.
    /// </summary>
    Task<IReadOnlyList<CoverResult>> AddAsync(IReadOnlyList<(CoverItem Item, CoverOption Option)> choices, IProgress<int>? progress = null, CancellationToken cancellation = default);

    /// <summary>Adds a picture of the person's own the same way.</summary>
    Task<CoverResult> AddOwnAsync(CoverItem item, byte[] image, CancellationToken cancellation = default);

    /// <summary>Adds the picture at this web address the same way.</summary>
    Task<CoverResult> AddFromLinkAsync(CoverItem item, string link, CancellationToken cancellation = default);

    /// <summary>Leaves this title out of the list from now on.</summary>
    void Skip(string itemId);

    bool IsSkipped(string itemId);

    /// <summary>Puts every skipped title back in the list.</summary>
    void ShowSkipped();

    int SkippedCount { get; }
}

/// <summary>Where a cover would be saved, or why it can't be saved there.</summary>
public sealed record CoverTarget(string? File, string? WhyNot)
{
    /// <summary>The cover pictures already in the folder that the new one replaces.</summary>
    public IReadOnlyList<string> Replaces { get; init; } = [];
}

public sealed partial class CoverService : ICoverService
{
    // Sources are told who is asking (the app and its project page, never
    // anything about the person using it), which the Cover Art Archive and
    // Open Library ask for.
    private const string Deezer = "https://api.deezer.com/search/album";
    private const string DeezerArtists = "https://api.deezer.com/search/artist";
    private const string ITunes = "https://itunes.apple.com/search";
    private const string ITunesLookup = "https://itunes.apple.com/lookup";
    private const string Audible = "https://api.audible.com/1.0/catalog/products";
    private const string AudibleGroups = "response_groups=media,product_attrs,contributors&image_sizes=500,2400";
    private const string CoverArtArchive = "https://coverartarchive.org/";
    private const string OpenLibrary = "https://openlibrary.org/search.json";
    private const string OpenLibraryFields = "fields=key,title,author_name,cover_i,first_publish_year";
    private const string OpenLibraryCovers = "https://covers.openlibrary.org/b/id/";
    private const string OpenLibraryAuthors = "https://openlibrary.org/search/authors.json";
    private const string OpenLibraryAuthorPhotoBase = "https://covers.openlibrary.org/a/id/";
    private const string AudnexusAuthors = "https://api.audnex.us/authors";
    private const string Wikipedia = "https://en.wikipedia.org/w/api.php";
    private const string Hardcover = "https://api.hardcover.app/v1/graphql";

    private const int FindAtOnce = 4;
    private const int CheckAtOnce = 6;
    private const int SizeProbeBytes = 128 * 1024;

    private static readonly TimeSpan FoundKeptFor = TimeSpan.FromHours(6);
    private static readonly TimeSpan ShowsKeptFor = TimeSpan.FromHours(6);
    private static readonly TimeSpan FoldersKeptFor = TimeSpan.FromMinutes(10);

    private static readonly string[] BookExtensions =
        [".epub", ".pdf", ".mobi", ".azw", ".azw3", ".cbz", ".cbr", ".cb7", ".cbt", ".fb2", ".djvu", ".txt"];

    private static readonly string[] AudioExtensions =
        [".m4b", ".m4a", ".mp3", ".flac", ".ogg", ".opus", ".aac", ".wma", ".wav", ".mka", ".cue"];

    /// <summary>Picture names Jellyfin reads as a title's cover from its folder.</summary>
    private static readonly string[] CoverNamesInFolder = ["folder", "cover", "poster", "default", "front"];

    private static readonly string[] PictureExtensions = [".jpg", ".jpeg", ".png", ".webp"];

    private readonly HttpClient _web;
    private readonly IJellyfinClient _jellyfin;
    private readonly IHistoryService _history;
    private readonly Func<Task<string>>? _hardcoverToken;
    private readonly IPictureChanges? _changes;
    private readonly string _skippedPath;
    private readonly object _sync = new();

    private readonly ConcurrentDictionary<string, (DateTime FoundUtc, CoverSuggestion Suggestion)> _found = new();
    private readonly ConcurrentDictionary<string, (DateTime AskedUtc, Task<IReadOnlyList<(CoverOption Option, string Title, string Artist)>?> Albums)> _artistAlbums = new();

    /// <summary>Item id -> whether the cover with this tag could be shown when last asked for.</summary>
    private readonly ConcurrentDictionary<string, (string Tag, bool Shows, DateTime CheckedUtc)> _checked = new();

    private HashSet<string> _skipped;
    private (DateTime ReadUtc, IReadOnlyList<string> Folders)? _libraryFolders;

    public CoverService(
        HttpClient web,
        IJellyfinClient jellyfin,
        IHistoryService history,
        string userAgent,
        Func<Task<string>>? hardcoverToken = null,
        IPictureChanges? changes = null)
    {
        _hardcoverToken = hardcoverToken;
        _changes = changes;

        _web = web;
        _web.Timeout = TimeSpan.FromSeconds(30);

        if (_web.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _web.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        }

        _jellyfin = jellyfin;
        _history = history;

        _skippedPath = AppPaths.DataFile("covers-skipped.json");
        _skipped = new HashSet<string>(JsonFileStore.Load<List<string>>(_skippedPath) ?? [], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>How long to wait for Jellyfin to pick up a cover saved in a folder.</summary>
    public TimeSpan PickUpWait { get; set; } = TimeSpan.FromSeconds(20);

    public TimeSpan PickUpCheckEvery { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The least time between two iTunes searches (it allows about 20 a minute).</summary>
    public TimeSpan ITunesGap { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>How long to wait when iTunes says it's had too many searches.</summary>
    public TimeSpan ITunesBusyWait { get; set; } = TimeSpan.FromSeconds(30);

    public int SkippedCount
    {
        get
        {
            lock (_sync)
            {
                return _skipped.Count;
            }
        }
    }

    public async Task<IReadOnlyList<CoverItem>> AllAsync(CoverKind kind) =>
        Marked(await _jellyfin.GetCoverItemsAsync(kind));

    public async Task CheckAsync(IReadOnlyList<CoverItem> items, Action<int, int>? done = null, CancellationToken cancellation = default)
    {
        // Broken ones are always asked for again, so one put right (or on a
        // drive that is back) stops being counted.
        var todo =
            items
                .Where(item => item.CoverTag.Length > 0)
                .Where(item => !(_checked.TryGetValue(item.Id, out var last) &&
                                 last.Shows &&
                                 last.Tag == item.CoverTag &&
                                 DateTime.UtcNow - last.CheckedUtc < ShowsKeptFor))
                .ToList();

        var count = 0;

        await Parallel.ForEachAsync(
            todo,
            new ParallelOptions { MaxDegreeOfParallelism = CheckAtOnce, CancellationToken = cancellation },
            async (item, token) =>
            {
                // No answer says nothing about the cover: what was known stays.
                if (await _jellyfin.PosterShowsAsync(item.Id, token) is { } shows)
                {
                    _checked[item.Id] = (item.CoverTag, shows, DateTime.UtcNow);
                }

                done?.Invoke(Interlocked.Increment(ref count), todo.Count);
            });
    }

    public IReadOnlyList<CoverItem> Marked(IEnumerable<CoverItem> items) =>
        items
            .Select(item =>
                item.CoverTag.Length > 0 && _checked.TryGetValue(item.Id, out var last) && last.Tag == item.CoverTag
                    ? item with { HasCover = last.Shows, IsBroken = !last.Shows }
                    : item)
            .ToList();

    public async Task<IReadOnlyList<CoverItem>> MissingAsync(CoverKind kind)
    {
        var items = await _jellyfin.GetCoverItemsAsync(kind);

        await CheckAsync(items);

        items = Marked(items);

        lock (_sync)
        {
            return items.Where(item => !item.HasCover && !_skipped.Contains(item.Id)).ToList();
        }
    }

    public void Skip(string itemId)
    {
        lock (_sync)
        {
            _skipped.Add(itemId);
            JsonFileStore.Save(_skippedPath, _skipped.Order(StringComparer.OrdinalIgnoreCase).ToList());
        }
    }

    public bool IsSkipped(string itemId)
    {
        lock (_sync)
        {
            return _skipped.Contains(itemId);
        }
    }

    public void ShowSkipped()
    {
        lock (_sync)
        {
            _skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            JsonFileStore.Save(_skippedPath, new List<string>());
        }
    }

    public CoverSuggestion? Found(string itemId) =>
        _found.TryGetValue(itemId, out var kept) && DateTime.UtcNow - kept.FoundUtc < FoundKeptFor
            ? kept.Suggestion
            : null;

    // Albums are told twice: first with what the quick sites found, then,
    // artist by artist, with iTunes's bigger covers added, since iTunes
    // only allows a search every few seconds.
    public async Task FindManyAsync(IReadOnlyList<CoverItem> items, Action<CoverSuggestion> found, CancellationToken cancellation = default)
    {
        using var gate = new SemaphoreSlim(FindAtOnce);

        var first = new CoverSuggestion[items.Count];

        await Task.WhenAll(items.Select(async (item, index) =>
        {
            await gate.WaitAsync(cancellation);

            try
            {
                first[index] = Found(item.Id) ?? await FindAsync(item, withITunes: false, cancellation);

                found(first[index]);
            }
            finally
            {
                gate.Release();
            }
        }));

        var stillLooking = first.Where(suggestion => suggestion.StillLooking).ToList();

        // An artist with one album here costs one album search; with more,
        // two searches (who they are, then all their albums) cover them all.
        var albumsByArtist =
            stillLooking
                .GroupBy(suggestion => CoverNames.Normalize(CoverNames.UsableCreator(suggestion.Item.Creator)))
                .ToDictionary(group => group.Key, group => group.Count());

        foreach (var quick in stillLooking)
        {
            cancellation.ThrowIfCancellationRequested();

            var several = albumsByArtist[CoverNames.Normalize(CoverNames.UsableCreator(quick.Item.Creator))] > 1;

            found(await AddITunesAsync(quick, several, cancellation));
        }
    }

    public Task<CoverSuggestion> FindAsync(CoverItem item, CancellationToken cancellation = default) =>
        FindAsync(item, withITunes: true, cancellation);

    private async Task<CoverSuggestion> AddITunesAsync(CoverSuggestion quick, bool byArtist, CancellationToken cancellation)
    {
        var notes = quick.Notes.ToList();

        var more =
            await FromSiteAsync(
                "iTunes",
                notes,
                () => FromITunesAsync(CoverNames.AlbumForSearch(quick.Item.Name), CoverNames.UsableCreator(quick.Item.Creator), cancellation, byArtist),
                cancellation);

        return await FinishAsync(quick.Item, [.. quick.Options, .. more], notes, cancellation);
    }

    private async Task<CoverSuggestion> FindAsync(CoverItem item, bool withITunes, CancellationToken cancellation)
    {
        var options = new List<CoverOption>();
        var notes = new List<string>();

        try
        {
            switch (item.Kind)
            {
                case CoverKind.Album:
                    await FindAlbumAsync(item, options, notes, withITunes, cancellation);

                    if (!withITunes)
                    {
                        return (await FinishAsync(item, options, notes, cancellation, keep: false)) with { StillLooking = true };
                    }

                    break;
                case CoverKind.Book:
                    var books =
                        await Task.WhenAll(
                            FromSiteAsync("Open Library", notes, async () => { var found = new List<CoverOption>(); await FindBookAsync(item, found, cancellation); return found; }, cancellation),
                            FromSiteAsync("Hardcover", notes, () => HardcoverBookAsync(item, cancellation), cancellation));

                    options.AddRange(books.SelectMany(list => list));
                    break;
                case CoverKind.Artist:
                    var artists =
                        await Task.WhenAll(
                            FromSiteAsync("Deezer", notes, () => DeezerArtistAsync(item.Name, cancellation), cancellation),
                            FromSiteAsync("Wikipedia", notes, () => WikipediaPhotoAsync(item.Name, cancellation), cancellation));

                    options.AddRange(artists.SelectMany(list => list));
                    break;
                case CoverKind.Author:
                    var authors =
                        await Task.WhenAll(
                            FromSiteAsync("Audible", notes, () => AudibleAuthorAsync(item.Name, cancellation), cancellation),
                            FromSiteAsync("Open Library", notes, () => OpenLibraryAuthorAsync(item.Name, cancellation), cancellation),
                            FromSiteAsync("Wikipedia", notes, () => WikipediaPhotoAsync(item.Name, cancellation), cancellation),
                            FromSiteAsync("Hardcover", notes, () => HardcoverAuthorAsync(item.Name, cancellation), cancellation));

                    options.AddRange(authors.SelectMany(list => list));
                    break;
                default:
                    await FindAudiobookAsync(item, options, cancellation);
                    break;
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException || (exception is TaskCanceledException && !cancellation.IsCancellationRequested))
        {
            AppLog.Warn($"Cover search failed for a {item.Kind}.", exception);
            notes.Add("A cover site didn't answer. Try again later.");
        }

        // Jellyfin's own picture search (its plugins), for books, artists and authors.
        // For albums it asks MusicBrainz, taking seconds an album, for what
        // the album sites already have; for audiobooks it only reads the file.
        if (item.Kind is CoverKind.Book or CoverKind.Artist or CoverKind.Author)
        {
            try
            {
                options.AddRange(
                    (await _jellyfin.GetRemotePostersAsync(item.Id))
                        .Select(image => new CoverOption(
                            image.Provider.Length > 0 ? image.Provider : "Jellyfin",
                            image.Url,
                            image.ThumbnailUrl.Length > 0 ? image.ThumbnailUrl : image.Url,
                            image.Width,
                            image.Height,
                            $"Found by Jellyfin for this {item.Kind switch { CoverKind.Artist => "artist", CoverKind.Author => "author", _ => "title" }}",
                            CoverMatch.Close)));
            }
            catch (InvalidOperationException exception)
            {
                notes.Add($"Jellyfin's own picture search didn't answer: {exception.Message}");
            }
        }

        return await FinishAsync(item, options, notes, cancellation);
    }

    /// <summary>
    /// The found covers without repeats, with real sizes read for the likely
    /// ones, best first; kept for next time unless a site didn't answer.
    /// </summary>
    private async Task<CoverSuggestion> FinishAsync(CoverItem item, IReadOnlyList<CoverOption> options, List<string> notes, CancellationToken cancellation, bool keep = true)
    {
        var distinct =
            options
                .GroupBy(option => option.Url, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderBy(option => option.Match).First())
                .ToList();

        // Real sizes, read from the start of each picture, for the ones
        // that might be suggested.
        await Task.WhenAll(
            distinct
                .Select((option, index) => (option, index))
                .Where(entry => entry.option.Width is null)
                .OrderBy(entry => entry.option.Match)
                .Take(8)
                .Select(async entry =>
                {
                    if (await ProbeSizeAsync(entry.option.Url, cancellation) is { } size)
                    {
                        distinct[entry.index] = entry.option with { Width = size.Width, Height = size.Height };
                    }
                }));

        var suggestion =
            new CoverSuggestion(item, Rank(distinct), notes);

        // A search a site didn't answer is asked again next time.
        if (keep && notes.Count == 0)
        {
            _found[item.Id] = (DateTime.UtcNow, suggestion);
        }

        return suggestion;
    }

    /// <summary>Surest first; of those, the biggest.</summary>
    public static IReadOnlyList<CoverOption> Rank(IEnumerable<CoverOption> options) =>
        options
            .OrderBy(option => option.Match)
            .ThenByDescending(option => (long)(option.Width ?? 0) * (option.Height ?? 0))
            .ToList();

    // ------------------------------------------------------------ Albums

    // Albums are looked for on Deezer and iTunes at once, and on the Cover
    // Art Archive when Jellyfin knows the album's MusicBrainz id. (Searching
    // MusicBrainz itself was far too slow: one search a second, and often
    // "busy".) A site that doesn't answer doesn't stop the others.
    private async Task FindAlbumAsync(CoverItem item, List<CoverOption> options, List<string> notes, bool withITunes, CancellationToken cancellation)
    {
        var title = CoverNames.AlbumForSearch(item.Name);
        var artist = CoverNames.UsableCreator(item.Creator);

        var found = await Task.WhenAll(
            FromSiteAsync("The Cover Art Archive", notes, () => ByMusicBrainzIdAsync(item, title, artist, cancellation), cancellation),
            FromSiteAsync("Deezer", notes, () => FromDeezerAsync(title, artist, cancellation), cancellation),
            withITunes
                ? FromSiteAsync("iTunes", notes, () => FromITunesAsync(title, artist, cancellation), cancellation)
                : Task.FromResult<IReadOnlyList<CoverOption>>([]));

        options.AddRange(found.SelectMany(list => list));
    }

    private static async Task<IReadOnlyList<CoverOption>> FromSiteAsync(
        string site,
        List<string> notes,
        Func<Task<IReadOnlyList<CoverOption>>> find,
        CancellationToken cancellation)
    {
        try
        {
            return await find();
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException || (exception is TaskCanceledException && !cancellation.IsCancellationRequested))
        {
            AppLog.Warn($"{site} didn't answer a cover search: {exception.Message}");

            lock (notes)
            {
                notes.Add($"{site} didn't answer. Try again later.");
            }

            return [];
        }
    }

    private async Task<IReadOnlyList<CoverOption>> ByMusicBrainzIdAsync(CoverItem item, string title, string artist, CancellationToken cancellation)
    {
        foreach (var (kind, id) in new[] { ("release-group", item.MusicBrainzReleaseGroup), ("release", item.MusicBrainzRelease) })
        {
            if (id.Length > 0 && await CoverArtAsync(kind, id, cancellation) is { } exact)
            {
                return [exact with { FoundAs = $"{title}{(artist.Length > 0 ? $" · {artist}" : "")} (its MusicBrainz id)", Match = CoverMatch.Exact }];
            }
        }

        return [];
    }

    /// <summary>Deezer's album search, by artist and album when the artist is known.</summary>
    public static string DeezerSearchUrl(string artist, string title, bool strict = true)
    {
        static string Plain(string text) => CoverNames.Safe(text).Replace("\"", string.Empty);

        var query =
            strict && artist.Length > 0
                ? $"artist:\"{Plain(artist)}\" album:\"{Plain(title)}\""
                : $"{Plain(artist)} {Plain(title)}".Trim();

        return $"{Deezer}?q={Uri.EscapeDataString(query)}&limit=10";
    }

    private async Task<IReadOnlyList<CoverOption>> FromDeezerAsync(string title, string artist, CancellationToken cancellation)
    {
        if (title.Length == 0)
        {
            return [];
        }

        var found = await DeezerAsync(DeezerSearchUrl(artist, title), cancellation);

        // Its artist-and-album search wants both spelled as it has them;
        // a plain search is more forgiving.
        if (found.Count == 0 && artist.Length > 0)
        {
            found = await DeezerAsync(DeezerSearchUrl(artist, title, strict: false), cancellation);
        }

        return Judged(found, title, artist);
    }

    private async Task<IReadOnlyList<(CoverOption Option, string Title, string Artist)>> DeezerAsync(string url, CancellationToken cancellation)
    {
        using var document = await GetJsonAsync(url, cancellation);

        if (document is null)
        {
            return [];
        }

        // Deezer says it is busy in the answer itself, not with a status.
        if (document.RootElement.TryGetProperty("error", out var error))
        {
            throw new HttpRequestException($"Deezer said: {Text(error, "message")}");
        }

        return ParseDeezer(document.RootElement);
    }

    /// <summary>Each album in a Deezer search that has a cover, with the title and artist it is under.</summary>
    public static IReadOnlyList<(CoverOption Option, string Title, string Artist)> ParseDeezer(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var albums) || albums.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var found = new List<(CoverOption, string, string)>();

        foreach (var album in albums.EnumerateArray())
        {
            var url = Text(album, "cover_xl");

            // An album without a cover still has addresses, with no picture id in them.
            if (url.Length == 0 || Text(album, "md5_image").Length == 0)
            {
                continue;
            }

            var title = Text(album, "title");
            var artist = album.TryGetProperty("artist", out var credit) ? Text(credit, "name") : string.Empty;
            var thumbnail = Text(album, "cover_big");

            // Deezer's biggest cover is 1000 pixels square.
            found.Add((
                new CoverOption("Deezer", url, thumbnail.Length > 0 ? thumbnail : url, 1000, 1000, $"{title}{(artist.Length > 0 ? $" · {artist}" : "")}", CoverMatch.Close),
                title,
                artist));
        }

        return found;
    }

    /// <summary>Deezer's artist search, by name.</summary>
    public static string DeezerArtistUrl(string artist) =>
        $"{DeezerArtists}?q={Uri.EscapeDataString(CoverNames.Safe(artist).Replace("\"", string.Empty))}&limit=5";

    private async Task<IReadOnlyList<CoverOption>> DeezerArtistAsync(string artist, CancellationToken cancellation)
    {
        if (CoverNames.UsableCreator(artist).Length == 0)
        {
            return [];
        }

        using var document = await GetJsonAsync(DeezerArtistUrl(artist), cancellation);

        if (document is null)
        {
            return [];
        }

        if (document.RootElement.TryGetProperty("error", out var error))
        {
            throw new HttpRequestException($"Deezer said: {Text(error, "message")}");
        }

        return ParseDeezerArtists(document.RootElement, artist);
    }

    /// <summary>
    /// The artist pictures in a Deezer search: close when the name is the
    /// same, only one to check when it is only like it.
    /// </summary>
    public static IReadOnlyList<CoverOption> ParseDeezerArtists(JsonElement root, string artist)
    {
        if (!root.TryGetProperty("data", out var artists) || artists.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var found = new List<CoverOption>();

        foreach (var entry in artists.EnumerateArray())
        {
            var name = Text(entry, "name");
            var url = Text(entry, "picture_xl");

            // An artist without a picture still has addresses, with no picture id in them.
            if (url.Length == 0 || url.Contains("/artist//", StringComparison.Ordinal))
            {
                continue;
            }

            var match =
                CoverNames.Normalize(name) == CoverNames.Normalize(artist)
                    ? CoverMatch.Close
                    : CoverNames.TitleScore(artist, name) >= 0.5 ? CoverMatch.Unsure : (CoverMatch?)null;

            if (match is { } sure)
            {
                var thumbnail = Text(entry, "picture_big");

                found.Add(new CoverOption("Deezer", url, thumbnail.Length > 0 ? thumbnail : url, 1000, 1000, name, sure));
            }
        }

        return found;
    }

    // ----------------------------------------------------------- Authors

    /// <summary>Open Library's author search, by name.</summary>
    public static string OpenLibraryAuthorUrl(string author) =>
        $"{OpenLibraryAuthors}?q={Uri.EscapeDataString(CoverNames.Safe(author))}&limit=5";

    /// <summary>An Open Library author's record (it lists their photos).</summary>
    public static string OpenLibraryAuthorRecordUrl(string key) =>
        $"https://openlibrary.org/authors/{Uri.EscapeDataString(key)}.json";

    /// <summary>Audible's authors under this name, through Audnexus.</summary>
    public static string AudnexusAuthorsUrl(string author) =>
        $"{AudnexusAuthors}?name={Uri.EscapeDataString(CoverNames.Safe(author))}&region=us";

    /// <summary>
    /// How sure a found author is the one: close when the name is the same,
    /// one to check when it's only like it, null when it's someone else.
    /// </summary>
    public static CoverMatch? AuthorMatch(string author, string found) =>
        CoverNames.Normalize(found) == CoverNames.Normalize(author) ? CoverMatch.Close
        : CoverNames.SameCreator(author, [found]) == true ? CoverMatch.Unsure
        : null;

    /// <summary>Open Library's photos of the authors with this name (at most two of them).</summary>
    private async Task<IReadOnlyList<CoverOption>> OpenLibraryAuthorAsync(string author, CancellationToken cancellation)
    {
        if (CoverNames.UsableCreator(author).Length == 0)
        {
            return [];
        }

        using var search = await GetJsonAsync(OpenLibraryAuthorUrl(author), cancellation);
        var found = new List<CoverOption>();

        foreach (var (key, name, match) in ParseOpenLibraryAuthors(search?.RootElement, author).Take(2))
        {
            using var record = await GetJsonAsync(OpenLibraryAuthorRecordUrl(key), cancellation);

            found.AddRange(OpenLibraryAuthorPhotos(record?.RootElement, name, match));
        }

        return found;
    }

    /// <summary>The authors in Open Library's search that are this one, best known first.</summary>
    public static IReadOnlyList<(string Key, string Name, CoverMatch Match)> ParseOpenLibraryAuthors(JsonElement? root, string author)
    {
        if (root is not { } element || !element.TryGetProperty("docs", out var docs) || docs.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return docs.EnumerateArray()
            .Select(doc => (
                Key: Text(doc, "key").Replace("/authors/", string.Empty),
                Name: Text(doc, "name"),
                Works: doc.TryGetProperty("work_count", out var works) && works.ValueKind == JsonValueKind.Number ? works.GetInt32() : 0))
            .Where(doc => doc.Key.Length > 0 && AuthorMatch(author, doc.Name) is not null)
            .OrderBy(doc => AuthorMatch(author, doc.Name))
            .ThenByDescending(doc => doc.Works)
            .Select(doc => (doc.Key, doc.Name, AuthorMatch(author, doc.Name)!.Value))
            .ToList();
    }

    /// <summary>The photos an Open Library author record lists (a negative id is a removed one).</summary>
    public static IReadOnlyList<CoverOption> OpenLibraryAuthorPhotos(JsonElement? record, string name, CoverMatch match) =>
        record is { } element && element.TryGetProperty("photos", out var photos) && photos.ValueKind == JsonValueKind.Array
            ? photos.EnumerateArray()
                .Where(photo => photo.ValueKind == JsonValueKind.Number && photo.GetInt64() > 0)
                .Take(3)
                .Select(photo => new CoverOption(
                    "Open Library",
                    $"{OpenLibraryAuthorPhotoBase}{photo.GetInt64()}-L.jpg",
                    $"{OpenLibraryAuthorPhotoBase}{photo.GetInt64()}-M.jpg",
                    null,
                    null,
                    name,
                    match))
                .ToList()
            : [];

    /// <summary>Audible's author photos, through Audnexus.</summary>
    private async Task<IReadOnlyList<CoverOption>> AudibleAuthorAsync(string author, CancellationToken cancellation)
    {
        if (CoverNames.UsableCreator(author).Length == 0)
        {
            return [];
        }

        using var search = await GetJsonAsync(AudnexusAuthorsUrl(author), cancellation);
        var found = new List<CoverOption>();
        var asked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (asin, name, match) in ParseAudnexusAuthors(search?.RootElement, author))
        {
            if (!asked.Add(asin) || asked.Count > 3)
            {
                continue;
            }

            using var record = await GetJsonAsync($"{AudnexusAuthors}/{Uri.EscapeDataString(asin)}?region=us", cancellation);

            if (AudnexusAuthorPhoto(record?.RootElement, name, match) is { } photo)
            {
                found.Add(photo);
            }
        }

        return found;
    }

    /// <summary>The authors Audnexus lists under this name that are this one.</summary>
    public static IReadOnlyList<(string Asin, string Name, CoverMatch Match)> ParseAudnexusAuthors(JsonElement? root, string author) =>
        root is { ValueKind: JsonValueKind.Array } list
            ? list.EnumerateArray()
                .Select(entry => (Asin: Text(entry, "asin"), Name: Text(entry, "name")))
                .Where(entry => entry.Asin.Length > 0 && AuthorMatch(author, entry.Name) is not null)
                .Select(entry => (entry.Asin, entry.Name, AuthorMatch(author, entry.Name)!.Value))
                .OrderBy(entry => entry.Value)
                .ToList()
            : [];

    /// <summary>An Audible author's photo, at full size (Audible's addresses name a size to leave out).</summary>
    public static CoverOption? AudnexusAuthorPhoto(JsonElement? record, string name, CoverMatch match)
    {
        var url = record is { } element ? Https(Text(element, "image")) : string.Empty;

        if (url.Length == 0)
        {
            return null;
        }

        var full = AudibleSize().Replace(url, ".");

        return new CoverOption("Audible", full, url, null, null, name, match) { FallbackUrl = url };
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\._[A-Z]{2}\d*_\.|\._[A-Z0-9_,]+_\.")]
    private static partial System.Text.RegularExpressions.Regex AudibleSize();

    // --------------------------------------------------------- Wikipedia

    /// <summary>Wikipedia's search for a person or band, with each page's main picture.</summary>
    public static string WikipediaSearchUrl(string name) =>
        $"{Wikipedia}?action=query&format=json&formatversion=2&redirects=1&generator=search&gsrlimit=4&gsrsearch={Uri.EscapeDataString(CoverNames.Safe(name))}&prop=pageimages%7Cdescription&piprop=original%7Cthumbnail&pithumbsize=500";

    private async Task<IReadOnlyList<CoverOption>> WikipediaPhotoAsync(string name, CancellationToken cancellation)
    {
        if (CoverNames.UsableCreator(name).Length == 0)
        {
            return [];
        }

        using var document = await GetJsonAsync(WikipediaSearchUrl(name), cancellation);

        return ParseWikipediaPhotos(document?.RootElement, name);
    }

    /// <summary>
    /// The main pictures of the Wikipedia pages named for this person or
    /// band ("Ada Moss", "Low Tide (band)"), not their albums' or songs' pages.
    /// </summary>
    public static IReadOnlyList<CoverOption> ParseWikipediaPhotos(JsonElement? root, string name)
    {
        if (root is not { } element ||
            !element.TryGetProperty("query", out var query) || query.ValueKind != JsonValueKind.Object ||
            !query.TryGetProperty("pages", out var pages) || pages.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var found = new List<(CoverOption Option, int Rank)>();

        foreach (var page in pages.EnumerateArray())
        {
            var title = Text(page, "title");
            var named = WikipediaQualifier().Replace(title, string.Empty).Trim();
            var description = Text(page, "description");

            if (AuthorMatch(name, named) is not { } match ||
                WikipediaNotAPerson().IsMatch(description) || WikipediaNotAPerson().IsMatch(title) ||
                !page.TryGetProperty("original", out var original) || original.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            // Without the tracking Wikipedia adds to the address.
            var url = Text(original, "source").Split('?')[0];

            // A drawing or logo (an .svg) isn't a photo of them.
            if (url.Length == 0 || url.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int? Size(string property) =>
                original.TryGetProperty(property, out var size) && size.ValueKind == JsonValueKind.Number ? size.GetInt32() : null;

            var thumbnail = page.TryGetProperty("thumbnail", out var small) && small.ValueKind == JsonValueKind.Object ? Text(small, "source").Split('?')[0] : string.Empty;
            var rank = page.TryGetProperty("index", out var index) && index.ValueKind == JsonValueKind.Number ? index.GetInt32() : 99;

            found.Add((
                new CoverOption("Wikipedia", url, thumbnail.Length > 0 ? thumbnail : url, Size("width"), Size("height"), description.Length > 0 ? $"{title} · {description}" : title, match),
                rank));
        }

        return found.OrderBy(entry => entry.Rank).Select(entry => entry.Option).ToList();
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*\([^()]*\)\s*$")]
    private static partial System.Text.RegularExpressions.Regex WikipediaQualifier();

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(?:album|song|single|EP|soundtrack|discography|bibliography|list of|concert tour)\b|\b(?:novel|book|film|series|episode|video game|play|poem) (?:by|written)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex WikipediaNotAPerson();

    // --------------------------------------------------------- Hardcover

    /// <summary>A Hardcover question, with the token from Settings; null when there's no token.</summary>
    private async Task<JsonDocument?> HardcoverAsync(string query, Dictionary<string, object> variables, CancellationToken cancellation)
    {
        var token = _hardcoverToken is null ? string.Empty : (await _hardcoverToken())?.Trim() ?? string.Empty;

        if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = token[7..].Trim();
        }

        if (token.Length == 0)
        {
            return null;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, Hardcover)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("authorization", $"Bearer {token}");

        using var response = await _web.SendAsync(request, cancellation);

        if (!response.IsSuccessStatusCode)
        {
            // Never the token itself.
            throw new HttpRequestException(
                response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
                    ? "Hardcover didn't take the API token (Settings, Connections)."
                    : $"Hardcover answered {(int)response.StatusCode}.");
        }

        var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));

        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();

            throw new HttpRequestException("Hardcover couldn't answer.");
        }

        return document;
    }

    private async Task<IReadOnlyList<CoverOption>> HardcoverAuthorAsync(string author, CancellationToken cancellation)
    {
        if (CoverNames.UsableCreator(author).Length == 0)
        {
            return [];
        }

        using var document =
            await HardcoverAsync(
                "query Author($name: String!) { authors(where: {name: {_eq: $name}}, limit: 5) { name books_count image { url width height } } }",
                new Dictionary<string, object> { ["name"] = author.Trim() },
                cancellation);

        return ParseHardcoverAuthors(document?.RootElement, author);
    }

    /// <summary>The photos of the Hardcover authors with this name, the best known first.</summary>
    public static IReadOnlyList<CoverOption> ParseHardcoverAuthors(JsonElement? root, string author)
    {
        if (root is not { } element ||
            !element.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("authors", out var authors) || authors.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return authors.EnumerateArray()
            .Select(entry => (
                Name: Text(entry, "name"),
                Books: entry.TryGetProperty("books_count", out var books) && books.ValueKind == JsonValueKind.Number ? books.GetInt32() : 0,
                Image: entry.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.Object ? image : default))
            .Where(entry => entry.Image.ValueKind == JsonValueKind.Object && Text(entry.Image, "url").Length > 0 && AuthorMatch(author, entry.Name) is not null)
            .OrderByDescending(entry => entry.Books)
            .Select(entry => HardcoverPicture(entry.Image, entry.Name, AuthorMatch(author, entry.Name)!.Value))
            .ToList();
    }

    private static CoverOption HardcoverPicture(JsonElement image, string foundAs, CoverMatch match)
    {
        int? Size(string property) =>
            image.TryGetProperty(property, out var size) && size.ValueKind == JsonValueKind.Number && size.GetInt32() > 0 ? size.GetInt32() : null;

        var url = Text(image, "url");

        return new CoverOption("Hardcover", url, url, Size("width"), Size("height"), foundAs, match);
    }

    private async Task<IReadOnlyList<CoverOption>> HardcoverBookAsync(CoverItem item, CancellationToken cancellation)
    {
        var (title, writtenAuthor) = CoverNames.BookForSearch(item.Name);
        var author = CoverNames.UsableCreator(item.Creator.Length > 0 ? item.Creator : writtenAuthor);

        if (CoverNames.IsIsbn(item.Isbn))
        {
            using var byIsbn =
                await HardcoverAsync(
                    "query Isbn($isbn: String!) { editions(where: {_or: [{isbn_13: {_eq: $isbn}}, {isbn_10: {_eq: $isbn}}]}, limit: 1) { title image { url width height } book { title image { url width height } } } }",
                    new Dictionary<string, object> { ["isbn"] = item.Isbn },
                    cancellation);

            if (byIsbn?.RootElement.GetProperty("data") is { } data &&
                data.TryGetProperty("editions", out var editions) && editions.ValueKind == JsonValueKind.Array && editions.GetArrayLength() > 0)
            {
                var edition = editions[0];
                var book = edition.TryGetProperty("book", out var found) && found.ValueKind == JsonValueKind.Object ? found : default;
                var pictures =
                    new[] { edition, book }
                        .Where(entry => entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.Object && Text(image, "url").Length > 0)
                        .Select(entry => HardcoverPicture(entry.GetProperty("image"), $"{Text(entry, "title")} (its ISBN)", CoverMatch.Exact))
                        .ToList();

                if (pictures.Count > 0)
                {
                    return pictures;
                }
            }
        }

        if (title.Length == 0)
        {
            return [];
        }

        using var search =
            await HardcoverAsync(
                "query Find($q: String!) { search(query: $q, query_type: \"Book\", per_page: 8, page: 1) { results } }",
                new Dictionary<string, object> { ["q"] = author.Length > 0 ? $"{title} {author}" : title },
                cancellation);

        return ParseHardcoverSearch(search?.RootElement, title, author);
    }

    /// <summary>The covers of the books in a Hardcover search that are this one.</summary>
    public static IReadOnlyList<CoverOption> ParseHardcoverSearch(JsonElement? root, string title, string author)
    {
        if (root is not { } element ||
            !element.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("search", out var search) || search.ValueKind != JsonValueKind.Object ||
            !search.TryGetProperty("results", out var results))
        {
            return [];
        }

        if (results.ValueKind == JsonValueKind.String)
        {
            try
            {
                results = JsonDocument.Parse(results.GetString()!).RootElement.Clone();
            }
            catch (JsonException)
            {
                return [];
            }
        }

        if (results.ValueKind != JsonValueKind.Object || !results.TryGetProperty("hits", out var hits) || hits.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var found = new List<CoverOption>();

        foreach (var hit in hits.EnumerateArray())
        {
            if (!hit.TryGetProperty("document", out var document) || document.ValueKind != JsonValueKind.Object ||
                !document.TryGetProperty("image", out var image) || image.ValueKind != JsonValueKind.Object || Text(image, "url").Length == 0)
            {
                continue;
            }

            var foundTitle = Text(document, "title");
            var authors =
                document.TryGetProperty("author_names", out var names) && names.ValueKind == JsonValueKind.Array
                    ? names.EnumerateArray().Where(name => name.ValueKind == JsonValueKind.String).Select(name => name.GetString()!).ToList()
                    : [];

            if (CoverNames.Judge(CoverNames.TitleScore(title, foundTitle), CoverNames.SameCreator(author, authors)) is { } match)
            {
                found.Add(HardcoverPicture(image, $"{foundTitle}{(authors.Count > 0 ? $" · {string.Join(", ", authors)}" : "")}", match));
            }
        }

        return found;
    }

    /// <summary>The artists iTunes has under this name.</summary>
    public static string ITunesArtistUrl(string artist) =>
        $"{ITunes}?term={Uri.EscapeDataString(CoverNames.Safe(artist))}&media=music&entity=musicArtist&limit=10";

    /// <summary>Every album of these iTunes artists.</summary>
    public static string ITunesAlbumsUrl(IEnumerable<long> artistIds) =>
        $"{ITunesLookup}?id={string.Join(',', artistIds)}&entity=album&limit=200";

    /// <summary>iTunes's album search by artist and album together.</summary>
    public static string ITunesSearchUrl(string artist, string title) =>
        $"{ITunes}?term={Uri.EscapeDataString($"{CoverNames.Safe(artist)} {CoverNames.Safe(title)}".Trim())}&media=music&entity=album&limit=10";

    // iTunes allows about 20 searches a minute, so it is asked twice per
    // artist (who they are, then every album of theirs in one answer), and
    // searched by album name only when it doesn't know the artist.
    private async Task<IReadOnlyList<CoverOption>> FromITunesAsync(string title, string artist, CancellationToken cancellation, bool byArtist = true)
    {
        if (title.Length == 0)
        {
            return [];
        }

        // An artist already asked about costs nothing more.
        var asked = _artistAlbums.ContainsKey(CoverNames.Normalize(artist));

        if (artist.Length > 0 && (byArtist || asked) && await ITunesArtistAlbumsAsync(artist, cancellation) is { } albums)
        {
            return Judged(albums, title, artist);
        }

        using var search = await ITunesJsonAsync(ITunesSearchUrl(artist, title), cancellation);

        var found = Judged(search is null ? [] : ParseITunes(search.RootElement), title, artist);

        // Not among the album search's few answers: all the artist's albums, then.
        if (found.Count == 0 && artist.Length > 0 && !byArtist && !asked &&
            await ITunesArtistAlbumsAsync(artist, cancellation) is { } all)
        {
            return Judged(all, title, artist);
        }

        return found;
    }

    /// <summary>Every album of the artist's on iTunes; null when iTunes doesn't know the artist.</summary>
    private Task<IReadOnlyList<(CoverOption Option, string Title, string Artist)>?> ITunesArtistAlbumsAsync(string artist, CancellationToken cancellation)
    {
        var key = CoverNames.Normalize(artist);

        if (_artistAlbums.TryGetValue(key, out var kept) &&
            DateTime.UtcNow - kept.AskedUtc < FoundKeptFor &&
            !kept.Albums.IsFaulted &&
            !kept.Albums.IsCanceled)
        {
            return kept.Albums;
        }

        // Albums by the same artist looked for at once share one search.
        var asked = (DateTime.UtcNow, AskAsync());

        _artistAlbums[key] = asked;

        return asked.Item2;

        async Task<IReadOnlyList<(CoverOption Option, string Title, string Artist)>?> AskAsync()
        {
            List<long> ids;

            using (var artists = await ITunesJsonAsync(ITunesArtistUrl(artist), cancellation))
            {
                ids = artists is null ? [] : ITunesArtistIds(artists.RootElement, artist);
            }

            if (ids.Count == 0)
            {
                return null;
            }

            using var albums = await ITunesJsonAsync(ITunesAlbumsUrl(ids), cancellation);

            return albums is null ? [] : ParseITunes(albums.RootElement);
        }
    }

    /// <summary>The iTunes ids of the artists with exactly this name (a few, as some names are shared).</summary>
    public static List<long> ITunesArtistIds(JsonElement root, string artist)
    {
        if (!root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var name = CoverNames.Normalize(artist);

        return results.EnumerateArray()
            .Where(result => Text(result, "wrapperType") == "artist" && CoverNames.Normalize(Text(result, "artistName")) == name)
            .Select(result => result.TryGetProperty("artistId", out var id) && id.TryGetInt64(out var value) ? value : 0)
            .Where(id => id > 0)
            .Distinct()
            .Take(3)
            .ToList();
    }

    /// <summary>
    /// JSON from iTunes, no sooner than <see cref="ITunesGap"/> after the
    /// last ask. When it says it's busy, it is asked once more after a wait.
    /// </summary>
    private async Task<JsonDocument?> ITunesJsonAsync(string url, CancellationToken cancellation)
    {
        await ITunesPace.Gate.WaitAsync(cancellation);

        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var wait = ITunesPace.LastUtc + ITunesGap - DateTime.UtcNow;

                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, cancellation);
                }

                ITunesPace.LastUtc = DateTime.UtcNow;

                using var response = await _web.GetAsync(url, cancellation);

                if (response.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests && attempt == 1)
                {
                    await Task.Delay(ITunesBusyWait, cancellation);

                    continue;
                }

                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    return null;
                }

                response.EnsureSuccessStatusCode();

                return JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
            }
        }
        finally
        {
            ITunesPace.Gate.Release();
        }
    }

    /// <summary>Each album in an iTunes answer, with the title and artist it is under.</summary>
    public static IReadOnlyList<(CoverOption Option, string Title, string Artist)> ParseITunes(JsonElement root)
    {
        if (!root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var found = new List<(CoverOption, string, string)>();

        foreach (var album in results.EnumerateArray())
        {
            var artwork = Text(album, "artworkUrl100");

            if (Text(album, "wrapperType") != "collection" || artwork.Length == 0)
            {
                continue;
            }

            var title = Text(album, "collectionName");
            var artist = Text(album, "artistName");
            var year = Text(album, "releaseDate") is { Length: >= 4 } date ? $" ({date[..4]})" : string.Empty;

            // Its pictures come at any size asked for, up to the one the
            // label sent (usually 3000 pixels); the real size is read later.
            found.Add((
                new CoverOption("iTunes", ITunesArtwork(artwork, 3000), ITunesArtwork(artwork, 600), null, null, $"{title}{(artist.Length > 0 ? $" · {artist}" : "")}{year}", CoverMatch.Close)
                {
                    FallbackUrl = ITunesArtwork(artwork, 1200)
                },
                title,
                artist));
        }

        return found;
    }

    /// <summary>An iTunes picture address at another size: ".../100x100bb.jpg" becomes ".../3000x3000bb.jpg".</summary>
    public static string ITunesArtwork(string url, int size)
    {
        var slash = url.LastIndexOf('/');

        return slash > 0 && ITunesSize().IsMatch(url[(slash + 1)..])
            ? $"{url[..(slash + 1)]}{size}x{size}bb.jpg"
            : url;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^\d+x\d+(bb)?(-\d+)?\.(jpg|jpeg|png|webp)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex ITunesSize();

    /// <summary>
    /// The found albums that are this one, judged by name and artist, surest
    /// first; a few at most from each site.
    /// </summary>
    private static IReadOnlyList<CoverOption> Judged(IEnumerable<(CoverOption Option, string Title, string Artist)> found, string title, string artist) =>
        found
            .Select(entry => (
                entry.Option,
                Match: CoverNames.Judge(
                    CoverNames.TitleScore(title, CoverNames.StoreTitle(entry.Title)),
                    CoverNames.SameCreator(artist, [entry.Artist]))))
            .Where(entry => entry.Match is not null)
            .OrderBy(entry => entry.Match)
            .Take(4)
            .Select(entry => entry.Option with { Match = entry.Match!.Value })
            .ToList();

    /// <summary>The front cover the Cover Art Archive has for this release or release group.</summary>
    private async Task<CoverOption?> CoverArtAsync(string kind, string id, CancellationToken cancellation)
    {
        using var document =
            await GetJsonAsync($"{CoverArtArchive}{kind}/{Uri.EscapeDataString(id)}", cancellation);

        return document is null ? null : ParseCoverArt(document.RootElement);
    }

    public static CoverOption? ParseCoverArt(JsonElement root)
    {
        if (!root.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var image in images.EnumerateArray())
        {
            if (!image.TryGetProperty("front", out var front) || front.ValueKind != JsonValueKind.True)
            {
                continue;
            }

            var url = Https(Text(image, "image"));

            if (url.Length == 0)
            {
                continue;
            }

            var thumbnails =
                image.TryGetProperty("thumbnails", out var sizes) && sizes.ValueKind == JsonValueKind.Object
                    ? sizes
                    : default;

            string Thumb(string name) =>
                thumbnails.ValueKind == JsonValueKind.Object ? Https(Text(thumbnails, name)) : string.Empty;

            var small = Thumb("500") is { Length: > 0 } five ? five : Thumb("large");

            return new CoverOption("Cover Art Archive", url, small.Length > 0 ? small : url, null, null, string.Empty, CoverMatch.Close)
            {
                FallbackUrl = Thumb("1200") is { Length: > 0 } big ? big : small
            };
        }

        return null;
    }

    // -------------------------------------------------------- Audiobooks

    private async Task FindAudiobookAsync(CoverItem item, List<CoverOption> options, CancellationToken cancellation)
    {
        var author = CoverNames.UsableCreator(item.Creator);

        if (item.Asin.Length > 0)
        {
            using var document =
                await GetJsonAsync($"{Audible}/{Uri.EscapeDataString(item.Asin)}?{AudibleGroups}", cancellation);

            if (document is not null &&
                document.RootElement.TryGetProperty("product", out var product) &&
                ParseAudible(product) is { } exact)
            {
                options.Add(exact with { FoundAs = $"{exact.FoundAs} (its Audible id)", Match = CoverMatch.Exact });

                return;
            }
        }

        var title = CoverNames.Safe(CoverNames.AudiobookForSearch(item.Name));
        var full = CoverNames.AudiobookForSearch(item.FullTitle);

        if (title.Length == 0)
        {
            return;
        }

        var query = $"title={Uri.EscapeDataString(title)}" + (author.Length > 0 ? $"&author={Uri.EscapeDataString(CoverNames.Safe(author))}" : "");

        using var search =
            await GetJsonAsync($"{Audible}?{query}&num_results=10&products_sort_by=Relevance&{AudibleGroups}", cancellation);

        if (search is null ||
            !search.RootElement.TryGetProperty("products", out var products) ||
            products.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var product in products.EnumerateArray().Take(5))
        {
            if (ParseAudible(product) is not { } option)
            {
                continue;
            }

            var theirs = Text(product, "title") + (Text(product, "subtitle") is { Length: > 0 } subtitle ? ": " + subtitle : "");

            var score =
                Math.Max(
                    CoverNames.TitleScore(title, theirs),
                    full.Length > 0 ? CoverNames.TitleScore(full, theirs) : 0);

            if (CoverNames.Judge(score, CoverNames.SameCreator(author, Authors(product))) is { } match)
            {
                options.Add(option with { Match = match });
            }
        }
    }

    public static CoverOption? ParseAudible(JsonElement product)
    {
        var title = Text(product, "title");

        if (title.Length == 0 ||
            !product.TryGetProperty("product_images", out var images) ||
            images.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var sizes =
            images.EnumerateObject()
                .Where(image => image.Value.ValueKind == JsonValueKind.String && int.TryParse(image.Name, out _))
                .Select(image => (Size: int.Parse(image.Name), Url: image.Value.GetString() ?? string.Empty))
                .Where(image => image.Url.Length > 0)
                .OrderBy(image => image.Size)
                .ToList();

        if (sizes.Count == 0)
        {
            return null;
        }

        var authors = string.Join(", ", Authors(product));
        var largest = sizes[^1].Url;

        return new CoverOption(
            "Audible",
            AmazonOriginal(largest),
            sizes.FirstOrDefault(image => image.Size >= 300).Url ?? sizes[0].Url,
            null,
            null,
            $"{title}{(Text(product, "subtitle") is { Length: > 0 } subtitle ? ": " + subtitle : "")}{(authors.Length > 0 ? $" · {authors}" : "")}",
            CoverMatch.Close)
        {
            FallbackUrl = largest
        };
    }

    /// <summary>
    /// An Amazon picture at the size it was made, not scaled: "…/91abc._SL2400_.jpg"
    /// becomes "…/91abc.jpg".
    /// </summary>
    public static string AmazonOriginal(string url)
    {
        var slash = url.LastIndexOf('/');
        var name = url[(slash + 1)..];
        var first = name.IndexOf('.');
        var last = name.LastIndexOf('.');

        return first > 0 && last > first && url.Contains("media-amazon.com", StringComparison.OrdinalIgnoreCase)
            ? url[..(slash + 1)] + name[..first] + name[last..]
            : url;
    }

    private static IEnumerable<string> Authors(JsonElement product) =>
        product.TryGetProperty("authors", out var authors) && authors.ValueKind == JsonValueKind.Array
            ? authors.EnumerateArray().Select(author => Text(author, "name")).Where(name => name.Length > 0).ToList()
            : [];

    // ------------------------------------------------------------- Books

    private async Task FindBookAsync(CoverItem item, List<CoverOption> options, CancellationToken cancellation)
    {
        var (title, writtenAuthor) = CoverNames.BookForSearch(item.Name);
        var author = CoverNames.UsableCreator(item.Creator.Length > 0 ? item.Creator : writtenAuthor);

        if (item.Isbn.Length > 0)
        {
            using var byIsbn =
                await GetJsonAsync($"{OpenLibrary}?isbn={Uri.EscapeDataString(item.Isbn)}&{OpenLibraryFields}&limit=1", cancellation);

            foreach (var (found, _, _) in ParseOpenLibrary(byIsbn))
            {
                options.Add(found with { FoundAs = $"{found.FoundAs} (its ISBN)", Match = CoverMatch.Exact });

                return;
            }
        }

        title = CoverNames.Safe(title);

        if (title.Length == 0)
        {
            return;
        }

        var safeAuthor = CoverNames.Safe(author);
        var query = $"title={Uri.EscapeDataString(title)}" + (safeAuthor.Length > 0 ? $"&author={Uri.EscapeDataString(safeAuthor)}" : "");

        using var search =
            await GetJsonAsync($"{OpenLibrary}?{query}&{OpenLibraryFields}&limit=5", cancellation);

        var results = ParseOpenLibrary(search).ToList();

        // An author written only in the name may be wrong; try without it.
        if (results.Count == 0 && safeAuthor.Length > 0)
        {
            using var titleOnly =
                await GetJsonAsync($"{OpenLibrary}?title={Uri.EscapeDataString(title)}&{OpenLibraryFields}&limit=5", cancellation);

            results = ParseOpenLibrary(titleOnly).ToList();
        }

        foreach (var (found, foundTitle, foundAuthors) in results)
        {
            if (CoverNames.Judge(CoverNames.TitleScore(title, foundTitle), CoverNames.SameCreator(author, foundAuthors)) is { } match)
            {
                options.Add(found with { Match = match });
            }
        }
    }

    /// <summary>Each book with a cover, with the title and authors it was found under.</summary>
    public static IEnumerable<(CoverOption Option, string Title, IReadOnlyList<string> Authors)> ParseOpenLibrary(JsonDocument? document)
    {
        if (document is null ||
            !document.RootElement.TryGetProperty("docs", out var docs) ||
            docs.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var book in docs.EnumerateArray())
        {
            if (!book.TryGetProperty("cover_i", out var cover) || !cover.TryGetInt64(out var coverId) || coverId <= 0)
            {
                continue;
            }

            var title = Text(book, "title");

            IReadOnlyList<string> authors =
                book.TryGetProperty("author_name", out var names) && names.ValueKind == JsonValueKind.Array
                    ? names.EnumerateArray().Select(name => name.GetString() ?? string.Empty).Where(name => name.Length > 0).ToList()
                    : [];

            var year =
                book.TryGetProperty("first_publish_year", out var published) && published.TryGetInt32(out var value) ? $" ({value})" : "";

            // Without a size, Open Library sends the picture as it was
            // uploaded, often three times the size of its "large" one.
            var option =
                new CoverOption(
                    "Open Library",
                    $"{OpenLibraryCovers}{coverId}.jpg",
                    $"{OpenLibraryCovers}{coverId}-M.jpg",
                    null,
                    null,
                    $"{title}{(authors.Count > 0 ? $" · {string.Join(", ", authors.Take(2))}" : "")}{year}",
                    CoverMatch.Close)
                {
                    FallbackUrl = $"{OpenLibraryCovers}{coverId}-L.jpg"
                };

            yield return (option, title, authors);
        }
    }

    // ------------------------------------------------------------ Adding

    public Task<IReadOnlyList<CoverResult>> AddAsync(
        IReadOnlyList<(CoverItem Item, CoverOption Option)> choices,
        IProgress<int>? progress = null,
        CancellationToken cancellation = default) =>
        AddCoreAsync(
            choices.Select(choice => (choice.Item, (Func<CancellationToken, Task<byte[]>>)(token => DownloadAsync(choice.Option, token)))).ToList(),
            progress,
            cancellation);

    public async Task<CoverResult> AddOwnAsync(CoverItem item, byte[] image, CancellationToken cancellation = default) =>
        (await AddCoreAsync([(item, _ => Task.FromResult(image))], null, cancellation))[0];

    public async Task<CoverResult> AddFromLinkAsync(CoverItem item, string link, CancellationToken cancellation = default)
    {
        if (!Uri.TryCreate(link.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return new CoverResult(item.Id, false, "That isn't a web address (it should start with https://).");
        }

        return (await AddCoreAsync([(item, token => DownloadAsync(uri.AbsoluteUri, token))], null, cancellation))[0];
    }

    private async Task<IReadOnlyList<CoverResult>> AddCoreAsync(
        IReadOnlyList<(CoverItem Item, Func<CancellationToken, Task<byte[]>> Fetch)> choices,
        IProgress<int>? progress,
        CancellationToken cancellation)
    {
        var results = new Dictionary<string, CoverResult>(StringComparer.OrdinalIgnoreCase);
        var waiting = new List<(CoverItem Item, byte[] Image, string Type, string File)>();
        var done = 0;

        IReadOnlyList<string> libraryFolders;

        try
        {
            libraryFolders = await LibraryFoldersAsync();
        }
        catch (InvalidOperationException exception)
        {
            return choices.Select(choice => new CoverResult(choice.Item.Id, false, exception.Message)).ToList();
        }

        // First every cover is fetched and saved, and Jellyfin asked to look...
        foreach (var (item, fetch) in choices)
        {
            cancellation.ThrowIfCancellationRequested();

            try
            {
                var image = await fetch(cancellation);

                var type =
                    PosterService.ImageType(image)
                    ?? throw new InvalidOperationException("What the cover site sent isn't a picture.");

                // A title that has a cover now gets it replaced.
                var target = TargetFor(item, type, libraryFolders, replace: item.HasCover);
                var whyNot = target.WhyNot;

                if (target.File is { } file)
                {
                    if (TryWrite(file, image, target.Replaces, out var writeProblem))
                    {
                        await _jellyfin.RefreshItemAsync(item.Id);

                        waiting.Add((item, image, type, file));

                        continue;
                    }

                    whyNot = $"it couldn't be saved in its folder ({writeProblem})";
                }

                // ...or, when it can't go in the title's folder, given to Jellyfin.
                await _jellyfin.SetPosterAsync(item.Id, image, type);

                results[item.Id] =
                    new CoverResult(item.Id, true, item.Kind is CoverKind.Artist or CoverKind.Author ? "Jellyfin shows it now." : $"Given to Jellyfin: {whyNot}.");
            }
            catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or IOException or TaskCanceledException && !cancellation.IsCancellationRequested)
            {
                results[item.Id] = new CoverResult(item.Id, false, exception.Message);
            }

            progress?.Report(++done);
        }

        // ...then a wait for Jellyfin to pick up the saved ones, which are
        // given to it directly if it hasn't by then.
        var pickedUp = await WaitForCoversAsync(waiting.Select(entry => entry.Item).ToList(), cancellation);

        foreach (var (item, image, type, file) in waiting)
        {
            var name = Path.GetFileName(file);

            if (pickedUp.Contains(item.Id))
            {
                results[item.Id] = new CoverResult(item.Id, true, $"Saved as {name} in its folder. Jellyfin shows it now.", file);
            }
            else
            {
                try
                {
                    await _jellyfin.SetPosterAsync(item.Id, image, type);

                    results[item.Id] = new CoverResult(item.Id, true, $"Saved as {name} in its folder, and given to Jellyfin too, as it hadn't picked it up yet.", file);
                }
                catch (InvalidOperationException exception)
                {
                    results[item.Id] = new CoverResult(item.Id, true, $"Saved as {name} in its folder. Jellyfin hasn't shown it yet ({exception.Message}); it will at its next library scan.", file);
                }
            }

            progress?.Report(++done);
        }

        var ordered = choices.Select(choice => results[choice.Item.Id]).ToList();

        foreach (var (result, (item, _)) in ordered.Zip(choices))
        {
            if (result.Done)
            {
                _found.TryRemove(item.Id, out _);
                _checked.TryRemove(item.Id, out _);
                _changes?.Mark(item.Id);
            }

            await _history.AddRecordAsync(new HistoryRecord
            {
                ActionType = HistoryActionType.CoverAdded,
                FileName = item.Name,
                LibraryPath = result.SavedTo ?? item.Path,
                Success = result.Done,
                Message = result.Message
            });
        }

        return ordered;
    }

    /// <summary>
    /// Where this title's cover is saved: "cover" for a book, "folder" for an
    /// album or audiobook (the names Jellyfin reads for each), in the
    /// title's own folder. Not when the folder holds other titles or is a
    /// library's own folder; and when it already has a cover picture, only
    /// when <paramref name="replace"/> (the pictures it replaces are listed)
    /// or when its cover is broken and so is every picture there.
    /// Never for an artist: Jellyfin keeps their pictures itself.
    /// </summary>
    public static CoverTarget TargetFor(CoverItem item, string contentType, IReadOnlyCollection<string> libraryFolders, bool replace = false)
    {
        if (item.Kind is CoverKind.Artist or CoverKind.Author)
        {
            return new CoverTarget(null, $"Jellyfin keeps {(item.Kind == CoverKind.Artist ? "artist" : "author")} pictures itself");
        }

        var extension = contentType switch { "image/png" => ".png", "image/webp" => ".webp", _ => ".jpg" };
        var name = (item.Kind == CoverKind.Book ? "cover" : "folder") + extension;

        string? folder;
        var isFolderItem = Directory.Exists(item.Path);

        if (item.Kind == CoverKind.Album || isFolderItem)
        {
            folder = isFolderItem ? item.Path : null;
        }
        else
        {
            folder = File.Exists(item.Path) ? Path.GetDirectoryName(item.Path) : null;
        }

        if (folder is null)
        {
            return new CoverTarget(null, "its folder can't be reached from here");
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

        if (libraryFolders.Any(library => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(library)), full, StringComparison.OrdinalIgnoreCase)))
        {
            return new CoverTarget(null, "it sits straight in a library folder, not one of its own");
        }

        if (!isFolderItem && item.Kind != CoverKind.Album)
        {
            var own = Path.GetFileNameWithoutExtension(item.Path);
            var extensions = item.Kind == CoverKind.Book ? BookExtensions : AudioExtensions;

            var others =
                Directory.EnumerateFiles(full)
                    .Where(file => extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                    .Any(file => !string.Equals(Path.GetFileNameWithoutExtension(file), own, StringComparison.OrdinalIgnoreCase));

            if (others)
            {
                return new CoverTarget(null, "its folder holds other titles too");
            }
        }

        var existing =
            Directory.EnumerateFiles(full)
                .Where(file =>
                    CoverNamesInFolder.Contains(Path.GetFileNameWithoutExtension(file), StringComparer.OrdinalIgnoreCase) &&
                    PictureExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                .ToList();

        if (!replace && existing.FirstOrDefault(file => !item.IsBroken || !IsBrokenFile(file)) is { } kept)
        {
            return new CoverTarget(null, $"its folder already has {Path.GetFileName(kept)}, which is left as it is");
        }

        return new CoverTarget(Path.Combine(full, name), null) { Replaces = existing };
    }

    /// <summary>Read, and not a picture (empty, say). One that can't be read might be fine.</summary>
    private static bool IsBrokenFile(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            var start = new byte[1024];

            return !PosterService.IsPicture(start.AsSpan(0, stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryWrite(string file, byte[] image, IReadOnlyList<string> replaces, out string? whyNot)
    {
        try
        {
            // The pictures Jellyfin would read as the old cover go, so the new
            // one is the only one; otherwise nothing already there is written over.
            foreach (var old in replaces.Where(old => !string.Equals(old, file, StringComparison.OrdinalIgnoreCase)))
            {
                File.Delete(old);
            }

            using (var stream = new FileStream(file, replaces.Count > 0 ? FileMode.Create : FileMode.CreateNew, FileAccess.Write))
            {
                stream.Write(image);
            }

            whyNot = null;

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("Couldn't save a cover in its title's folder.", exception);

            whyNot = exception.Message;

            return false;
        }
    }

    /// <summary>The items Jellyfin shows a new cover for (a different one, when it had one) within the wait.</summary>
    private async Task<IReadOnlySet<string>> WaitForCoversAsync(IReadOnlyList<CoverItem> items, CancellationToken cancellation)
    {
        var picked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (items.Count == 0)
        {
            return picked;
        }

        var ids = items.Select(item => item.Id).ToList();
        var until = DateTime.UtcNow + PickUpWait;

        while (true)
        {
            try
            {
                var tags = await _jellyfin.CoverTagsAsync(ids.Where(id => !picked.Contains(id)).ToList());

                picked.UnionWith(
                    items
                        .Where(item => tags.TryGetValue(item.Id, out var tag) && tag != item.CoverTag)
                        .Select(item => item.Id));
            }
            catch (InvalidOperationException exception)
            {
                AppLog.Warn($"Couldn't check whether Jellyfin picked up the covers: {exception.Message}");
            }

            if (picked.Count == ids.Count || DateTime.UtcNow >= until)
            {
                return picked;
            }

            await Task.Delay(PickUpCheckEvery, cancellation);
        }
    }

    private async Task<IReadOnlyList<string>> LibraryFoldersAsync()
    {
        if (_libraryFolders is { } kept && DateTime.UtcNow - kept.ReadUtc < FoldersKeptFor)
        {
            return kept.Folders;
        }

        var folders = await _jellyfin.GetLibraryFoldersAsync();

        _libraryFolders = (DateTime.UtcNow, folders);

        return folders;
    }

    private async Task<byte[]> DownloadAsync(CoverOption option, CancellationToken cancellation)
    {
        try
        {
            return await DownloadAsync(option.Url, cancellation);
        }
        catch (InvalidOperationException) when (option.FallbackUrl.Length > 0 && option.FallbackUrl != option.Url)
        {
            return await DownloadAsync(option.FallbackUrl, cancellation);
        }
    }

    private async Task<byte[]> DownloadAsync(string url, CancellationToken cancellation)
    {
        try
        {
            using var response = await _web.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation);

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"The cover couldn't be fetched ({(int)response.StatusCode} {response.ReasonPhrase}).");
            }

            if (response.Content.Headers.ContentLength > PosterService.MaxImageBytes)
            {
                throw new InvalidOperationException("That cover is too big (over 25 MB).");
            }

            return await PosterService.ReadLimitedAsync(await response.Content.ReadAsStreamAsync(cancellation));
        }
        catch (HttpRequestException exception)
        {
            throw new InvalidOperationException($"The cover couldn't be fetched from {new Uri(url).Host}.", exception);
        }
    }

    // ------------------------------------------------------------- Sizes

    private async Task<(int Width, int Height)?> ProbeSizeAsync(string url, CancellationToken cancellation)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);

            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, SizeProbeBytes - 1);

            using var response = await _web.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellation);

            var buffer = new byte[SizeProbeBytes];
            var read = 0;

            while (read < buffer.Length)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(read), cancellation);

                if (count == 0)
                {
                    break;
                }

                read += count;
            }

            return ImageSize(buffer.AsSpan(0, read));
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException || (exception is TaskCanceledException && !cancellation.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>A JPEG's, PNG's or WebP's width and height, from its first bytes.</summary>
    public static (int Width, int Height)? ImageSize(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 24 && PosterService.ImageType(bytes) == "image/png")
        {
            return (ReadBigEndian(bytes[16..20]), ReadBigEndian(bytes[20..24]));
        }

        if (bytes.Length >= 30 && PosterService.ImageType(bytes) == "image/webp")
        {
            var chunk = System.Text.Encoding.ASCII.GetString(bytes[12..16]);

            return chunk switch
            {
                "VP8X" => (1 + (bytes[24] | bytes[25] << 8 | bytes[26] << 16), 1 + (bytes[27] | bytes[28] << 8 | bytes[29] << 16)),
                "VP8 " => ((bytes[26] | bytes[27] << 8) & 0x3FFF, (bytes[28] | bytes[29] << 8) & 0x3FFF),
                "VP8L" => (1 + ((bytes[21] | bytes[22] << 8) & 0x3FFF), 1 + ((bytes[22] >> 6 | bytes[23] << 2 | bytes[24] << 10) & 0x3FFF)),
                _ => null
            };
        }

        if (bytes.Length < 4 || PosterService.ImageType(bytes) != "image/jpeg")
        {
            return null;
        }

        var index = 2;

        while (index + 9 < bytes.Length)
        {
            if (bytes[index] != 0xFF)
            {
                index++;

                continue;
            }

            var marker = bytes[index + 1];

            // Start-of-frame markers carry the size; DHT, JPG and DAC don't.
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                return ((bytes[index + 7] << 8) | bytes[index + 8], (bytes[index + 5] << 8) | bytes[index + 6]);
            }

            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7) or 0xFF)
            {
                index += marker == 0xFF ? 1 : 2;

                continue;
            }

            index += 2 + ((bytes[index + 2] << 8) | bytes[index + 3]);
        }

        return null;
    }

    private static int ReadBigEndian(ReadOnlySpan<byte> bytes) =>
        bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3];

    // ----------------------------------------------------------- Helpers

    /// <summary>JSON from a cover site; null for "not found".</summary>
    private async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken cancellation)
    {
        using var response = await _web.GetAsync(url, cancellation);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();

        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
    }

    private static string Https(string url) =>
        url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "https://" + url[7..] : url;

    private static string Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
