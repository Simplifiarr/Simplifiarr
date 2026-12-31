namespace Simplifiarr.Core.Services;

/// <summary>
/// One thing Jellyfin knows about: a film, an episode, a track, a book -
/// or a collection.
/// </summary>
public sealed record JellyfinItem(
    string Id,
    string Name,
    string Type,
    string Path,
    string SeriesId = "",
    string SeasonId = "");

/// <summary>A music track in Jellyfin, with what playlist rules look at.</summary>
public sealed record JellyfinTrack(
    string Id,
    string Path,
    string Title,
    string Artist,
    string AlbumArtist,
    string Album,
    IReadOnlyList<string> Genres,
    int? Year,
    int? Disc,
    int? Track,
    DateTime Added);

/// <summary>One entry of a Jellyfin playlist: the track, and the entry's own id (needed to take it out).</summary>
public sealed record JellyfinPlaylistEntry(string ItemId, string EntryId);

/// <summary>A music playlist Jellyfin already has.</summary>
public sealed record JellyfinPlaylist(string Id, string Name, int TrackCount);

/// <summary>A film, show or episode with its file (a show's folder), ids and dates.</summary>
public sealed record JellyfinFileItem(
    string Id,
    string Name,
    string Path,
    int? Year = null,
    int? Season = null,
    int? Number = null,
    DateTime? AddedUtc = null,
    DateTime? PremieredUtc = null,
    string TmdbId = "",
    string TvdbId = "",
    string ImdbId = "")
{
    /// <summary>Every file it plays from, when it has several versions.</summary>
    public IReadOnlyList<string> Files { get; init; } = [];
}

/// <summary>A Jellyfin library and the folders it reads.</summary>
public sealed record JellyfinLibrary(string Id, string Name, IReadOnlyList<string> Folders);

/// <summary>
/// A film, show or collection in Jellyfin, as far as choosing its poster
/// goes. The ids are the ones poster sites know the title by.
/// </summary>
public sealed record JellyfinPosterItem(
    string Id,
    string Name,
    string Type,
    int? Year,
    bool HasPoster,
    string TmdbId = "",
    string TvdbId = "",
    string ImdbId = "")
{
    /// <summary>The kinds of picture it has ("Primary", "Backdrop", "Logo"...).</summary>
    public IReadOnlyList<string> Pictures { get; init; } = HasPoster ? ["Primary"] : [];

    /// <summary>How many backdrops it has.</summary>
    public int Backdrops { get; init; }

    /// <summary>For a season: its number, and the show it belongs to.</summary>
    public int? SeasonNumber { get; init; }

    public string SeriesId { get; init; } = string.Empty;

    public string SeriesTvdbId { get; init; } = string.Empty;

    public string SeriesTmdbId { get; init; } = string.Empty;

    /// <summary>Picture type -> Jellyfin's tag for the one it lists (the first backdrop's), which changes when the picture does.</summary>
    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();

    /// <summary>The kinds of picture Jellyfin lists but can't show, so they count as missing.</summary>
    public IReadOnlyList<string> Broken { get; init; } = [];

    public bool IsBroken(string pictureType) =>
        Broken.Contains(pictureType, StringComparer.OrdinalIgnoreCase);

    public bool Has(string pictureType) =>
        Pictures.Contains(pictureType, StringComparer.OrdinalIgnoreCase);

    /// <summary>A copy that now has (or no longer has) this kind of picture.</summary>
    public JellyfinPosterItem With(string pictureType, bool has, int? backdrops = null)
    {
        var pictures =
            Pictures.Where(picture => !string.Equals(picture, pictureType, StringComparison.OrdinalIgnoreCase)).ToList();

        if (has)
        {
            pictures.Add(pictureType);
        }

        return this with
        {
            HasPoster = pictureType == "Primary" ? has : HasPoster,
            Pictures = pictures,
            Backdrops = backdrops ?? Backdrops,
            // The tag was the old picture's.
            Tags = Tags.Where(tag => !string.Equals(tag.Key, pictureType, StringComparison.OrdinalIgnoreCase)).ToDictionary(),
            Broken = Broken.Where(type => !string.Equals(type, pictureType, StringComparison.OrdinalIgnoreCase)).ToList()
        };
    }
}

public sealed record JellyfinPosterPage(
    IReadOnlyList<JellyfinPosterItem> Items,
    int Total);

/// <summary>
/// A poster Jellyfin's own image search found for an item.
/// </summary>
public sealed record JellyfinRemoteImage(
    string Url,
    string ThumbnailUrl,
    string Provider,
    string Language,
    int? Width,
    int? Height,
    double? Rating);

public sealed record JellyfinImage(
    byte[] Bytes,
    string ContentType);

/// <summary>
/// The few Jellyfin calls Simplifiarr makes. Reads list what Jellyfin has;
/// the only things ever written are collections, what is in them, an
/// item's pictures (poster, backdrop, logo...) and, from the Metadata
/// Fixer, an item's metadata - never a library, a file or a user. It is
/// also asked to look at folders again.
/// </summary>
public interface IJellyfinClient
{
    /// <summary>Its version, such as "12.0.0"; null when it doesn't say.</summary>
    Task<string?> GetVersionAsync() => Task.FromResult<string?>(null);

    Task<bool> TestConnectionAsync();

    Task<bool> TestConnectionAsync(
        string url,
        string apiKey);

    /// <summary>Every Jellyfin user: id and name.</summary>
    Task<IReadOnlyList<(string Id, string Name)>> GetUsersAsync();

    /// <summary>
    /// Each movie and show as one user sees it: when it was added and
    /// whether that user has watched it.
    /// </summary>
    Task<IReadOnlyList<JellyfinWatchItem>> GetWatchItemsAsync(string userId);

    /// <summary>The file paths of every episode this user has watched.</summary>
    Task<IReadOnlyList<string>> GetWatchedEpisodePathsAsync(string userId);

    /// <summary>Every episode this user has marked a favorite.</summary>
    Task<IReadOnlyList<JellyfinFavoriteEpisode>> GetFavoriteEpisodesAsync(string userId);

    /// <summary>    /// Every film, episode, track, audiobook and book in Jellyfin's
    /// libraries that has a file path.
    /// </summary>
    Task<IReadOnlyList<JellyfinItem>> GetLibraryItemsAsync();

    /// <summary>Everything of one type ("Movie", "Series", "Episode") with a path, optionally inside one show.</summary>
    Task<IReadOnlyList<JellyfinFileItem>> GetFileItemsAsync(string itemType, string? parentId = null);

    /// <summary>
    /// The collections Jellyfin already has.
    /// </summary>
    Task<IReadOnlyList<JellyfinItem>> GetCollectionsAsync();

    /// <summary>
    /// The ids of the items inside one collection.
    /// </summary>
    Task<IReadOnlyList<string>> GetCollectionItemIdsAsync(
        string collectionId);

    /// <summary>
    /// How many "Collections" libraries Jellyfin has. It should be zero
    /// (none made yet) or one; more than one means something went wrong
    /// inside Jellyfin.
    /// </summary>
    Task<int> CountCollectionLibrariesAsync();

    /// <summary>
    /// Makes a new collection holding these items and returns its id.
    /// </summary>
    Task<string> CreateCollectionAsync(
        string name,
        IReadOnlyCollection<string> itemIds);

    Task AddToCollectionAsync(
        string collectionId,
        IReadOnlyCollection<string> itemIds);

    Task RemoveFromCollectionAsync(
        string collectionId,
        IReadOnlyCollection<string> itemIds);

    /// <summary>
    /// One page of Jellyfin's films ("Movie"), shows ("Series") or
    /// collections ("BoxSet"), by name or in another order, optionally
    /// narrowed by a search.
    /// </summary>
    Task<JellyfinPosterPage> FindPosterItemsAsync(
        string itemType,
        string? search,
        int start,
        int limit,
        Models.PictureSort sort = Models.PictureSort.NameAscending);

    /// <summary>Null when Jellyfin has no such item.</summary>
    Task<JellyfinPosterItem?> GetPosterItemAsync(
        string itemId);

    /// <summary>
    /// What is directly inside a collection.
    /// </summary>
    Task<IReadOnlyList<JellyfinPosterItem>> GetCollectionPosterItemsAsync(
        string collectionId);

    /// <summary>
    /// The posters Jellyfin's own image search (its metadata plugins) finds
    /// for an item.
    /// </summary>
    Task<IReadOnlyList<JellyfinRemoteImage>> GetRemotePostersAsync(
        string itemId,
        string imageType = "Primary");

    /// <summary>A show's seasons, each knowing its show's ids.</summary>
    Task<IReadOnlyList<JellyfinPosterItem>> GetSeasonsAsync(
        JellyfinPosterItem series);

    /// <summary>
    /// One of an item's pictures (its poster unless another type is
    /// given), or null when it has none.
    /// </summary>
    Task<JellyfinImage?> GetPosterAsync(
        string itemId,
        int? maxWidth = null,
        string imageType = "Primary",
        int index = 0);

    /// <summary>
    /// Whether a picture Jellyfin lists for an item can be shown: false
    /// when its file is gone or isn't a picture, null when Jellyfin
    /// couldn't say (it didn't answer, or was busy).
    /// </summary>
    Task<bool?> PosterShowsAsync(
        string itemId,
        string imageType = "Primary",
        CancellationToken cancellation = default);

    /// <summary>
    /// Replaces an item's picture of this type with this image. For a type
    /// it can have several of (backdrops), Jellyfin adds it to the end.
    /// </summary>
    Task SetPosterAsync(
        string itemId,
        byte[] image,
        string contentType,
        string imageType = "Primary");

    /// <summary>Removes one of an item's pictures.</summary>
    Task DeleteImageAsync(
        string itemId,
        string imageType,
        int index = 0);

    /// <summary>The files someone is playing right now, from Jellyfin's sessions.</summary>
    Task<IReadOnlyList<string>> GetPlayingPathsAsync();

    /// <summary>
    /// Tells Jellyfin these folders changed, so it looks at them again now
    /// rather than at its next library scan.
    /// </summary>
    Task FoldersChangedAsync(
        IEnumerable<string> folders);

    /// <summary>Swaps two of an item's pictures of one type (backdrops).</summary>
    Task SwapImagesAsync(
        string itemId,
        string imageType,
        int index,
        int otherIndex);

    /// <summary>
    /// Every album, book, audiobook or album artist in Jellyfin, with what
    /// helps find its cover (artist or author, ids, where it is).
    /// </summary>
    Task<IReadOnlyList<Models.CoverItem>> GetCoverItemsAsync(
        Models.CoverKind kind);

    /// <summary>
    /// The music artist with this name. Jellyfin makes one when it has none
    /// yet, so a name just given to an album can have a picture straight
    /// away. Null when it can't be asked for by its name.
    /// </summary>
    Task<Models.CoverItem?> GetArtistAsync(
        string name);

    /// <summary>
    /// The cover each of these items has now, as Jellyfin's tag for it
    /// (which changes when the picture does); items without one are left out.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> CoverTagsAsync(
        IReadOnlyCollection<string> itemIds);

    /// <summary>
    /// Asks Jellyfin to look at one item again now, pictures included,
    /// without replacing anything it already has.
    /// </summary>
    Task RefreshItemAsync(
        string itemId);

    /// <summary>Tells Jellyfin files went away from one place and arrived at another, so it looks now.</summary>
    Task ReportMovedAsync(
        IReadOnlyCollection<(string From, string To)> moves);

    /// <summary>The folders Jellyfin's libraries are made of.</summary>
    Task<IReadOnlyList<string>> GetLibraryFoldersAsync();

    /// <summary>Asks Jellyfin to scan every library now, like its own "Scan all libraries".</summary>
    Task ScanLibrariesAsync() =>
        Task.CompletedTask;

    /// <summary>Its libraries, each with the folders it reads.</summary>
    Task<IReadOnlyList<JellyfinLibrary>> GetLibrariesAsync();

    /// <summary>How many films, episodes, tracks and so on a library lists; null when Jellyfin doesn't say.</summary>
    Task<int?> CountInLibraryAsync(string libraryId);

    /// <summary>Every music track Jellyfin has, with its genres, year and album.</summary>
    Task<IReadOnlyList<JellyfinTrack>> GetAudioTracksAsync() =>
        Task.FromResult<IReadOnlyList<JellyfinTrack>>([]);

    /// <summary>Makes an audio playlist owned by this user. Returns its id.</summary>
    Task<string> CreatePlaylistAsync(string name, string userId, IReadOnlyCollection<string> itemIds) =>
        throw new NotSupportedException();

    /// <summary>The music playlists this user can see in Jellyfin.</summary>
    Task<IReadOnlyList<JellyfinPlaylist>> GetAudioPlaylistsAsync(string userId) =>
        Task.FromResult<IReadOnlyList<JellyfinPlaylist>>([]);

    /// <summary>What a playlist holds, in order; null when Jellyfin no longer has it.</summary>
    Task<IReadOnlyList<JellyfinPlaylistEntry>?> GetPlaylistEntriesAsync(string playlistId, string userId) =>
        Task.FromResult<IReadOnlyList<JellyfinPlaylistEntry>?>(null);

    Task AddToPlaylistAsync(string playlistId, string userId, IReadOnlyCollection<string> itemIds) =>
        Task.CompletedTask;

    /// <summary>Takes entries out of a playlist, by their entry ids.</summary>
    Task RemoveFromPlaylistAsync(string playlistId, IReadOnlyCollection<string> entryIds) =>
        Task.CompletedTask;

    /// <summary>Renames a playlist.</summary>
    Task RenamePlaylistAsync(string playlistId, string name) =>
        Task.CompletedTask;

    /// <summary>
    /// Every item of one type ("Movie"...) with the metadata the Metadata
    /// Fixer compares: names, plot, genres, people, ids, pictures, locks.
    /// </summary>
    Task<IReadOnlyList<System.Text.Json.JsonElement>> GetMetadataItemsAsync(
        string itemType,
        string? parentId = null);

    /// <summary>One item in full, as Jellyfin's own metadata editor reads it; null when it's gone.</summary>
    Task<string?> GetItemJsonAsync(
        string itemId);

    /// <summary>
    /// Saves an item's metadata, as Jellyfin's metadata editor does: the
    /// whole item is sent back with the fields changed.
    /// </summary>
    Task UpdateItemAsync(
        string itemId,
        string itemJson);
}

/// <summary>A movie or show as one Jellyfin user sees it.</summary>
public sealed record JellyfinWatchItem(
    string Id,
    bool IsSeries,
    string Path,
    DateTime? AddedUtc,
    bool Watched,
    bool Started,
    DateTime? LastWatchedUtc,
    bool Favorite = false);

/// <summary>An episode someone marked a favorite. Season and number are 0 when Jellyfin has none.</summary>
public sealed record JellyfinFavoriteEpisode(string Path, int Season, int Number);
