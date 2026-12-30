using System.Text.Json.Serialization;

namespace Simplifiarr.Core.Models;

/// <summary>The Metadata Fixer's tabs: each kind follows its own rules.</summary>
public enum MetadataKind
{
    Movies,
    Tv,
    Music,
    Books,
    Audiobooks,
    Comics
}

/// <summary>
/// One piece of metadata the fixer can set. Every value is held as a list
/// of strings (a title is a list of one), so comparing, choosing a source
/// and writing work the same way for every field.
/// </summary>
public sealed record MetadataField(
    string Key,
    string Label,
    bool IsList = false,
    bool IsArtwork = false);

public static class MetadataFields
{
    public const string Title = "title";
    public const string SortTitle = "sorttitle";
    public const string OriginalTitle = "originaltitle";
    public const string Year = "year";
    public const string Plot = "plot";
    public const string Tagline = "tagline";
    public const string Genres = "genres";
    public const string Studios = "studios";
    public const string ContentRating = "mpaa";
    public const string Rating = "rating";
    public const string Directors = "directors";
    public const string Writers = "writers";
    public const string Cast = "cast";
    public const string Ids = "ids";
    public const string Poster = "poster";
    public const string Backdrop = "fanart";
    public const string Aired = "aired";

    /// <summary>An episode's season and number, as "S03E11".</summary>
    public const string Number = "number";

    /// <summary>Not a field: what an undo record says when a film was moved to the Movies library.</summary>
    public const string Moved = "moved";

    /// <summary>Not a rule's field: an album's disc folders put into one folder.</summary>
    public const string DiscFolders = "discfolders";
    public const string Thumb = "thumb";

    /// <summary>A cast entry is "Name" or "Name|Role".</summary>
    public const char CastSeparator = '|';

    /// <summary>An id entry is "source:id", such as "tmdb:603".</summary>
    public const char IdSeparator = ':';

    public static readonly IReadOnlyList<MetadataField> Movie =
    [
        new(Title, "Title"),
        new(SortTitle, "Sort title"),
        new(OriginalTitle, "Original title"),
        new(Year, "Year"),
        new(Plot, "Plot"),
        new(Tagline, "Tagline"),
        new(Genres, "Genres", IsList: true),
        new(Studios, "Studios", IsList: true),
        new(ContentRating, "Age rating"),
        new(Rating, "Rating"),
        new(Directors, "Directors", IsList: true),
        new(Writers, "Writers", IsList: true),
        new(Cast, "Cast", IsList: true),
        new(Ids, "IDs", IsList: true),
        new(Poster, "Poster", IsArtwork: true),
        new(Backdrop, "Backdrop", IsArtwork: true)
    ];

    public static readonly IReadOnlyList<MetadataField> Series =
    [
        new(Title, "Title"),
        new(SortTitle, "Sort title"),
        new(OriginalTitle, "Original title"),
        new(Year, "Year"),
        new(Plot, "Plot"),
        new(Genres, "Genres", IsList: true),
        new(Studios, "Networks and studios", IsList: true),
        new(ContentRating, "Age rating"),
        new(Rating, "Rating"),
        new(Cast, "Cast", IsList: true),
        new(Ids, "IDs", IsList: true),
        new(Poster, "Poster", IsArtwork: true),
        new(Backdrop, "Backdrop", IsArtwork: true)
    ];

    public static readonly IReadOnlyList<MetadataField> Episode =
    [
        new(Number, "Season and episode"),
        new(Title, "Title"),
        new(Plot, "Plot"),
        new(Aired, "Aired"),
        new(Rating, "Rating"),
        new(Directors, "Directors", IsList: true),
        new(Writers, "Writers", IsList: true),
        new(Cast, "Guest stars", IsList: true),
        new(Ids, "IDs", IsList: true),
        new(Thumb, "Episode picture", IsArtwork: true)
    ];

    public const string AlbumArtist = "albumartist";
    public const string TrackTitles = "tracktitles";
    public const string TrackArtists = "trackartists";
    public const string TrackNumbers = "tracknumbers";

    /// <summary>An album: its own tags, and its tracks', all written into the tracks.</summary>
    public static readonly IReadOnlyList<MetadataField> Album =
    [
        new(Title, "Album"),
        new(AlbumArtist, "Album artist"),
        new(Year, "Year"),
        new(Genres, "Genres", IsList: true),
        new(TrackTitles, "Track titles", IsList: true),
        new(TrackArtists, "Track artists", IsList: true),
        new(TrackNumbers, "Track and disc numbers", IsList: true),
        new(Ids, "MusicBrainz IDs", IsList: true)
    ];

    public const string Authors = "authors";
    public const string Publisher = "publisher";

    /// <summary>A book's series and its place in it: "Name #2".</summary>
    public const string BookSeries = "series";

    /// <summary>A book: its details as Calibre (or the .opf beside it) keeps them.</summary>
    public static readonly IReadOnlyList<MetadataField> Book =
    [
        new(Title, "Title"),
        new(Authors, "Authors", IsList: true),
        new(Plot, "Description"),
        new(Genres, "Genres", IsList: true),
        new(Year, "Published"),
        new(Publisher, "Publisher"),
        new(BookSeries, "Series"),
        new(Ids, "ISBN and IDs", IsList: true),
        new(Poster, "Cover", IsArtwork: true)
    ];

    /// <summary>Every field a tab has, for its rules.</summary>
    public static IReadOnlyList<MetadataField> For(MetadataKind kind) =>
        kind switch
        {
            MetadataKind.Movies => Movie,
            MetadataKind.Tv => [.. Series, .. Episode.Where(field => Series.All(other => other.Key != field.Key))],
            MetadataKind.Music => Album,
            MetadataKind.Books => Book,
            _ => []
        };

    /// <summary>The fields one item has: a show's and an episode's differ.</summary>
    public static IReadOnlyList<MetadataField> For(MetadataKind kind, MetadataLevel level) =>
        (kind, level) switch
        {
            (MetadataKind.Tv, MetadataLevel.Episode) => Episode,
            (MetadataKind.Tv, _) => Series,
            _ => For(kind)
        };

    /// <summary>
    /// Fields that start off: a sort title is usually best left to the
    /// media server, which makes one from the title itself.
    /// </summary>
    public static readonly IReadOnlyList<string> OffByDefault = [SortTitle];
}

/// <summary>What an item is within its tab: a film, a show, one episode of a show.</summary>
public enum MetadataLevel
{
    Item,
    Series,
    Episode
}

/// <summary>How one tab's fields are filled.</summary>
public sealed class MetadataKindRules
{
    /// <summary>False: only empty fields are filled. True: values that differ are replaced.</summary>
    public bool Overwrite { get; set; }

    /// <summary>Fields this tab leaves alone.</summary>
    public List<string> Off { get; set; } = [.. MetadataFields.OffByDefault];

    /// <summary>
    /// For a field more than one source has, which source is asked first.
    /// Missing: the sources' own order.
    /// </summary>
    public Dictionary<string, List<string>> SourceOrder { get; set; } = [];

    public bool IsOn(string field) => !Off.Contains(field);

    /// <summary>
    /// Sources this tab doesn't ask (by name), such as Deezer or Apple for
    /// music: albums are then found and listened to with MusicBrainz alone.
    /// </summary>
    public List<string> SourcesOff { get; set; } = [];

    public bool IsUsed(string source) => !SourcesOff.Contains(source, StringComparer.OrdinalIgnoreCase);

    /// <summary>Checked every night at <see cref="MetadataRules.NightlyTime"/>.</summary>
    public bool CheckNightly { get; set; }
}

public sealed class MetadataRules
{
    public Dictionary<MetadataKind, MetadataKindRules> Kinds { get; set; } = [];

    /// <summary>Local time, "HH:mm", the tabs set to check every night are checked.</summary>
    public string NightlyTime { get; set; } = "03:00";

    /// <summary>After a nightly check, apply the exact matches by themselves; the rest wait to be looked at.</summary>
    public bool ApplyExactNightly { get; set; } = true;

    public MetadataKindRules For(MetadataKind kind)
    {
        if (!Kinds.TryGetValue(kind, out var rules))
        {
            rules = new MetadataKindRules();

            // Google Books has publishers' blurbs and an edition's ISBN;
            // Open Library has the large covers.
            if (kind == MetadataKind.Books)
            {
                rules.SourceOrder[MetadataFields.Poster] = ["Open Library"];
            }

            Kinds[kind] = rules;
        }

        return rules;
    }
}

/// <summary>A film, show, album or book as it is now.</summary>
public sealed class MetadataItem
{
    /// <summary>The media server's id for it.</summary>
    public required string Id { get; init; }

    public required MetadataKind Kind { get; init; }

    public required string Name { get; init; }

    public int? Year { get; init; }

    /// <summary>The file (or folder) it is.</summary>
    public required string Path { get; init; }

    public MetadataLevel Level { get; init; }

    /// <summary>An episode's show: the server's id for it and its name.</summary>
    public string SeriesId { get; init; } = string.Empty;

    public string SeriesName { get; init; } = string.Empty;

    public int? Season { get; init; }

    public int? Episode { get; init; }

    /// <summary>The last episode in the file, when one file holds several (S02E12E13).</summary>
    public int? EpisodeEnd { get; init; }

    /// <summary>
    /// Set once the fixer worked out which episode the file is, whatever the
    /// server has: <see cref="Season"/> and <see cref="Episode"/> are then that one's.
    /// </summary>
    public ListedNumber? Known { get; init; }

    /// <summary>A show's: the order the server lists its episodes in ("absolute", "dvd"); blank for the usual one.</summary>
    public string DisplayOrder { get; init; } = string.Empty;

    /// <summary>The same episode with the season and number it really has.</summary>
    /// <param name="end">The last episode in the file, when it holds several.</param>
    public MetadataItem As(int season, int episode, ListedNumber known, int? end = null) =>
        new()
        {
            Id = Id,
            Kind = Kind,
            Name = Name,
            Year = Year,
            Path = Path,
            Level = Level,
            SeriesId = SeriesId,
            SeriesName = SeriesName,
            Season = season,
            Episode = episode,
            EpisodeEnd = end,
            Known = known,
            SeriesIds = SeriesIds,
            Current = Current,
            LockedInServer = LockedInServer,
            LockedFields = LockedFields
        };

    public bool IsMultiEpisode => EpisodeEnd is { } end && Episode is { } first && end > first;

    /// <summary>
    /// An episode's show's ids ("tvdb:81189"...), filled in by the fixer
    /// before the episode is looked up: sources find episodes by their show.
    /// </summary>
    public List<string> SeriesIds { get; set; } = [];

    /// <summary>How to name it in lists and History: an episode with its show.</summary>
    public string DisplayName =>
        Level == MetadataLevel.Episode
            ? $"{SeriesName} {EpisodeCode} {Name}".Trim()
            : Name;

    /// <summary>"S01E03", for an episode.</summary>
    public string EpisodeCode =>
        Season is { } season && Episode is { } episode ? $"S{season:00}E{episode:00}" : string.Empty;

    /// <summary>"S01E03", or "S01E01-E02" for a file with several.</summary>
    public string EpisodeCodes => IsMultiEpisode ? $"{EpisodeCode}-E{EpisodeEnd:00}" : EpisodeCode;

    /// <summary>Field key -> its value(s) now. Missing or empty: blank.</summary>
    public Dictionary<string, List<string>> Current { get; init; } = [];

    /// <summary>Locked in the media server itself: never changed.</summary>
    public bool LockedInServer { get; init; }

    /// <summary>Fields the media server has locked on this item.</summary>
    public IReadOnlyCollection<string> LockedFields { get; init; } = [];

    public IReadOnlyList<string> Get(string field) =>
        Current.TryGetValue(field, out var values) ? values : [];

    /// <summary>The id it has from one source ("tmdb", "imdb"), or blank.</summary>
    public string IdFrom(string source) => MetadataIds.Get(Get(MetadataFields.Ids), source);
}

/// <summary>What an episode's list says of it, for finding it at a site that numbers it otherwise.</summary>
/// <param name="Aired">"yyyy-MM-dd", or blank.</param>
/// <param name="Replace">The details it has now are another episode's, so none of them is to go by.</param>
public sealed record ListedNumber(string TvdbId, string Aired, int? Absolute, bool Replace);

public static class MetadataIds
{
    public static string Get(IEnumerable<string> ids, string source)
    {
        var prefix = source + MetadataFields.IdSeparator;

        return ids.FirstOrDefault(id => id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) is { } found
            ? found[prefix.Length..]
            : string.Empty;
    }

    public static string Make(string source, string id) => $"{source}{MetadataFields.IdSeparator}{id}";

    /// <summary>
    /// What someone typed to say which title it is, as an id ("tvdb:12345",
    /// "tmdb:603", "imdb:tt0133093", "tvdbslug:the-show-2024"), or null when
    /// it isn't one. A bare number is <paramref name="bareSource"/>'s.
    /// </summary>
    public static string? Parse(string? typed, string bareSource)
    {
        var text = typed?.Trim() ?? string.Empty;

        if (System.Text.RegularExpressions.Regex.Match(text, @"\btt\d{5,}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } imdb)
        {
            return Make("imdb", imdb.Value.ToLowerInvariant());
        }

        if (System.Text.RegularExpressions.Regex.Match(text, @"themoviedb\.org/(?:tv|movie)/(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } tmdb)
        {
            return Make("tmdb", tmdb.Groups[1].Value);
        }

        if (System.Text.RegularExpressions.Regex.Match(text, @"thetvdb\.com/(?:dereferrer/)?series/([^/?#\s]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } tvdb)
        {
            var id = tvdb.Groups[1].Value;

            return id.All(char.IsAsciiDigit) ? Make("tvdb", id) : Make("tvdbslug", id.ToLowerInvariant());
        }

        if (System.Text.RegularExpressions.Regex.Match(text, @"^(tvdb|tmdb|imdb)\s*[:#]?\s*(\d+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } named)
        {
            return Make(named.Groups[1].Value.ToLowerInvariant(), named.Groups[2].Value);
        }

        return text.Length > 0 && text.All(char.IsAsciiDigit) ? Make(bareSource, text) : null;
    }
}

/// <summary>How sure the fixer is that it found the right title.</summary>
public enum MetadataMatch
{
    /// <summary>Found by an id the item already had, or one title with the same name and year.</summary>
    Exact,

    /// <summary>The best of several, or a name that's close but not the same.</summary>
    Unsure,

    /// <summary>Nothing found.</summary>
    None
}

/// <summary>What one source found for an item.</summary>
public sealed class MetadataFound
{
    public required string Source { get; init; }

    public MetadataMatch Match { get; init; } = MetadataMatch.Exact;

    /// <summary>What the source calls it, for showing beside the match.</summary>
    public string FoundAs { get; init; } = string.Empty;

    /// <summary>A page about it on the source's site.</summary>
    public string Link { get; init; } = string.Empty;

    public Dictionary<string, List<string>> Values { get; init; } = [];

    /// <summary>Found by an id someone picked by hand: its ids replace the ones there.</summary>
    public bool Chosen { get; set; }
}

/// <summary>One field the fixer would change.</summary>
public sealed record MetadataChange(
    string Field,
    IReadOnlyList<string> Now,
    IReadOnlyList<string> New,
    string Source);

/// <summary>An item, what was found for it, and what would change.</summary>
public sealed class MetadataReview
{
    public required MetadataItem Item { get; init; }

    public MetadataMatch Match { get; init; }

    public string FoundAs { get; init; } = string.Empty;

    public string Link { get; init; } = string.Empty;

    public string MatchSource { get; init; } = string.Empty;

    public List<MetadataChange> Changes { get; init; } = [];

    /// <summary>Why nothing could be looked up, or why the match needs checking.</summary>
    public string? Problem { get; init; }

    /// <summary>What each source found, for checks made after the plan.</summary>
    public IReadOnlyList<MetadataFound> Found { get; init; } = [];

    /// <summary>An "episode" that's really a film kept in a show's folder, and where it could go.</summary>
    public MetadataFilm? Film { get; init; }

    /// <summary>An album's tracks and the tags each would get.</summary>
    public MetadataAlbum? Album { get; init; }

    /// <summary>The id of what it was matched to on <see cref="MatchSource"/>.</summary>
    public string? MatchId { get; init; }

    /// <summary>
    /// Tracks lined up with the release by their number only, as their titles
    /// differ: each needs a yes or no before the album can be applied.
    /// </summary>
    public IReadOnlyList<MetadataTrackQuestion> Questions { get; init; } = [];

    /// <summary>
    /// Another site found it, but MusicBrainz didn't answer and its ids are
    /// what it lacks: not "not found", just not finished.
    /// </summary>
    public bool WaitingForMusicBrainz { get; set; }

    /// <summary>Tracks whose sound (AcoustID) says they're another song than their tags do.</summary>
    public IReadOnlyList<MetadataSoundMismatch> SoundMismatches { get; set; } = [];

    /// <summary>
    /// Only part of the folder is on the release it matched: its other
    /// tracks may belong to other releases (Split into releases).
    /// </summary>
    public bool Partial { get; init; }

    /// <summary>A book that isn't one: the folder beside the library it belongs in ("Recipes", "Sort").</summary>
    public string? MoveTo { get; init; }

    /// <summary>
    /// An album whose discs are in folders of their own ("… Disc 1",
    /// "… Disc 2"): where each of its files goes to put them in one folder,
    /// so the media server shows one album. Done with the Folder change.
    /// </summary>
    public IReadOnlyList<MusicMove> DiscMoves { get; init; } = [];
}

/// <summary>"Your track says it's this, but it sounds like that."</summary>
public sealed record MetadataSoundMismatch(string Path, string Tagged, string Heard);

/// <summary>"Is your track 3, this title, the release's track 3, that title?"</summary>
public sealed record MetadataTrackQuestion(string Path, int? Disc, int Number, string Yours, string Theirs);

/// <summary>What someone said about an album's track questions.</summary>
public sealed class MusicTrackAnswers
{
    /// <summary>Tracks that are the release's track at their number.</summary>
    public HashSet<string> Same { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Tracks that aren't on the release: left as they are.</summary>
    public HashSet<string> NotOnIt { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>The tracks of an album that would change.</summary>
public sealed record MetadataAlbum(IReadOnlyList<MetadataAlbumTrack> Tracks);

/// <summary>
/// One track: its tags now, the tags it would get, and which of the tab's
/// fields would change on it.
/// </summary>
public sealed record MetadataAlbumTrack(string Path, MusicTags Now, MusicTags New, IReadOnlyCollection<string> Fields);

/// <summary>
/// A film found among a show's episodes: the folder it would get in the
/// Movies library ("Title (Year)"), the full path it would move to, or why
/// it can't simply be moved.
/// </summary>
public sealed record MetadataFilm(string FolderName, string? Target, string? Problem)
{
}

/// <summary>What one apply did to one item, kept so it can be undone.</summary>
public sealed class MetadataUndo
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public DateTime AppliedUtc { get; set; } = DateTime.UtcNow;

    [JsonConverter(typeof(JsonStringEnumConverter<MetadataKind>))]
    public MetadataKind Kind { get; set; }

    public string ItemId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public List<string> Fields { get; set; } = [];

    /// <summary>Every file written: what it held before (null: it didn't exist).</summary>
    public List<MetadataUndoFile> Files { get; set; } = [];

    /// <summary>The media server's item before the change, as it sent it.</summary>
    public string? ServerItemJson { get; set; }

    /// <summary>Pictures given to the media server ("Primary", "Backdrop") where it had none.</summary>
    public List<string> ServerImages { get; set; } = [];

    /// <summary>Files moved (a film taken out of a show's folder), to move back.</summary>
    public List<MetadataUndoMove> Moves { get; set; } = [];

    /// <summary>Tracks whose tags were written, with the tags they had.</summary>
    public List<MetadataUndoTags> Tags { get; set; } = [];

    /// <summary>Earlier fixes written into the files, many at once: these don't push other changes off the undo list.</summary>
    public bool SavedFixes { get; set; }

    /// <summary>A Calibre book's library and id, and its fields as they were (by field key).</summary>
    public string? CalibreLibrary { get; set; }

    public int? CalibreId { get; set; }

    public Dictionary<string, List<string>> Old { get; set; } = [];

    /// <summary>A copy of the Calibre book's cover from before.</summary>
    public string? CoverBackup { get; set; }

    /// <summary>A book moved out of its Calibre library: its files now, to add back on undo (with Old's title and authors).</summary>
    public List<string> RemovedFromCalibre { get; set; } = [];
}

public sealed class MetadataUndoTags
{
    public string Path { get; set; } = string.Empty;

    /// <summary>The tags that were changed; only those are put back.</summary>
    public MusicTagParts Parts { get; set; }

    public MusicTags Old { get; set; } = new();
}

public sealed class MetadataUndoMove
{
    public string From { get; set; } = string.Empty;

    public string To { get; set; } = string.Empty;
}

public sealed class MetadataUndoFile
{
    public string Path { get; set; } = string.Empty;

    /// <summary>Text files: the old text. Null with no backup: the file was new.</summary>
    public string? OldText { get; set; }

    /// <summary>Pictures: where the old one was copied to, or null when there wasn't one.</summary>
    public string? Backup { get; set; }
}
