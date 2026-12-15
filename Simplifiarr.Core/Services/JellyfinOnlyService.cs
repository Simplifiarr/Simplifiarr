using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>A show in Jellyfin that Sonarr doesn't have.</summary>
public sealed record JellyfinOnlyShow(string Id, string Title, string Path);

/// <summary>A movie or show Radarr or Sonarr looks after, with or without a file.</summary>
public sealed record ArrKnownTitle(string Path, string TmdbId = "", string TvdbId = "", string ImdbId = "");

/// <summary>
/// Titles Jellyfin has and Sonarr or Radarr don't, for Rolling Shows and
/// Rolling Movies. Throws when Sonarr, Radarr or Jellyfin can't be asked:
/// not knowing must never read as "nobody looks after this".
/// </summary>
public interface IJellyfinOnlyService
{
    Task<IReadOnlyList<JellyfinOnlyShow>> GetShowsAsync();

    /// <summary>
    /// The show's episodes that are on disk. Throws when Jellyfin no longer
    /// has the show, or Sonarr now does.
    /// </summary>
    Task<IReadOnlyList<ShowEpisode>> GetEpisodesAsync(string showId);

    Task<IReadOnlyList<RollingMovie>> GetMoviesAsync();
}

public sealed class JellyfinOnlyService : IJellyfinOnlyService
{
    // A trailer or extra is smaller; another film isn't.
    private const long OtherFilmBytes = 300L * 1024 * 1024;

    private static readonly HashSet<string> VideoExtensions =
        new([".mkv", ".mp4", ".m4v", ".avi", ".ts", ".m2ts", ".mov", ".wmv", ".webm", ".mpg", ".mpeg", ".iso", ".vob"], StringComparer.OrdinalIgnoreCase);

    // What belongs to a film: anything else in its folder is someone else's.
    private static readonly HashSet<string> SidecarExtensions =
        new([".nfo", ".srt", ".sub", ".idx", ".ass", ".ssa", ".vtt", ".sup", ".smi", ".jpg", ".jpeg", ".png", ".webp", ".gif", ".tbn", ".bif", ".txt", ".xml", ".json", ".url", ".sfv", ".md5", ".edl", ".mp3", ".db", ".ini"], StringComparer.OrdinalIgnoreCase);

    private readonly IJellyfinClient _jellyfin;
    private readonly ISonarrShowClient _sonarr;
    private readonly IRadarrMovieClient _radarr;
    private readonly ISettingsService _settings;

    public JellyfinOnlyService(IJellyfinClient jellyfin, ISonarrShowClient sonarr, IRadarrMovieClient radarr, ISettingsService settings)
    {
        _jellyfin = jellyfin;
        _sonarr = sonarr;
        _radarr = radarr;
        _settings = settings;
    }

    public async Task<IReadOnlyList<JellyfinOnlyShow>> GetShowsAsync()
    {
        var known = await KnownShowsAsync();
        var downloads = await DownloadRootsAsync(_settings, includeDisabled: true);

        return (await _jellyfin.GetFileItemsAsync("Series"))
            .Where(show => Directory.Exists(show.Path))
            .Where(show => !downloads.Any(root => PathContainment.IsPathUnderRoot(show.Path, root)))
            .Where(show => !IsKnown(show, show.Path, known))
            .Select(show => new JellyfinOnlyShow(show.Id, show.Name, show.Path))
            .OrderBy(show => show.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(show => show.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<ShowEpisode>> GetEpisodesAsync(string showId)
    {
        var show =
            (await _jellyfin.GetFileItemsAsync("Series")).FirstOrDefault(entry => entry.Id == showId)
            ?? throw new InvalidOperationException("Jellyfin doesn't list it any more. If it moved, remove this rule and add the show again.");

        if (IsKnown(show, show.Path, await KnownShowsAsync()))
        {
            throw new InvalidOperationException("It's in Sonarr now. Remove this rule and add the show again, so Sonarr is told about each episode.");
        }

        var downloads = await DownloadRootsAsync(_settings, includeDisabled: true);

        return (await _jellyfin.GetFileItemsAsync("Episode", showId))
            .Where(episode => File.Exists(episode.Path))
            .Where(episode => !downloads.Any(root => PathContainment.IsPathUnderRoot(episode.Path, root)))
            .DistinctBy(episode => episode.Path, StringComparer.OrdinalIgnoreCase)
            // Without a season it counts as a special, which rules leave alone.
            .Select(episode => new ShowEpisode(0, 0, episode.Season ?? 0, episode.Number ?? 0, episode.Name, episode.PremieredUtc, episode.Path, SizeOf(episode.Path), false))
            .ToList();
    }

    public async Task<IReadOnlyList<RollingMovie>> GetMoviesAsync()
    {
        var known = await _radarr.GetKnownMoviesAsync();
        var downloads = await DownloadRootsAsync(_settings, includeDisabled: true);

        var movies =
            (await _jellyfin.GetFileItemsAsync("Movie"))
                .Where(movie => IsFilm(movie.Path))
                .Where(movie => !movie.Files.Append(movie.Path).Any(file => downloads.Any(root => PathContainment.IsPathUnderRoot(file, root))))
                .Where(movie => !IsKnown(movie, FolderOf(movie.Path), known))
                .ToList();

        if (movies.Count == 0)
        {
            return [];
        }

        var roots = (await _jellyfin.GetLibraryFoldersAsync()).Concat(downloads).ToList();
        var everything = (await _jellyfin.GetLibraryItemsAsync()).Where(item => item.Path.Length > 0).ToList();

        return movies
            .Select(movie => ToRolling(movie, roots, everything))
            .OrderBy(movie => movie.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<List<ArrKnownTitle>> KnownShowsAsync() =>
        (await _sonarr.GetShowsAsync())
            .Select(show => new ArrKnownTitle(show.Path, show.TmdbId, show.TvdbId, show.ImdbId))
            .ToList();

    private static RollingMovie ToRolling(JellyfinFileItem movie, IReadOnlyList<string> roots, IReadOnlyList<JellyfinItem> everything)
    {
        var files = movie.Files.Append(movie.Path).Distinct(StringComparer.OrdinalIgnoreCase).Where(Path.Exists).ToList();
        var folder = FolderOf(movie.Path);
        var own = HasOwnFolder(movie, folder, files, roots, everything);

        return new RollingMovie(
            0,
            movie.Name,
            movie.Year,
            own ? folder : movie.Path,
            own ? FilesIn(folder).Sum(SizeOf) : files.Sum(SizeOf),
            movie.AddedUtc,
            [])
        {
            JellyfinId = movie.Id,
            JellyfinPath = movie.Path,
            Files = own ? [] : files
        };
    }

    /// <summary>
    /// Whether the folder holds this movie and nothing else, so it can go
    /// whole. Never a library's or downloads folder, or one above it.
    /// </summary>
    private static bool HasOwnFolder(JellyfinFileItem movie, string folder, IReadOnlyList<string> files, IReadOnlyList<string> roots, IReadOnlyList<JellyfinItem> everything)
    {
        if (string.Equals(Path.GetPathRoot(folder), folder, StringComparison.OrdinalIgnoreCase) ||
            roots.Any(root => PathContainment.IsPathUnderRoot(root, folder)) ||
            everything.Any(item => item.Id != movie.Id && PathContainment.IsPathUnderRoot(item.Path, folder)))
        {
            return false;
        }

        // A disc's own files are all in its folder.
        if (Directory.Exists(movie.Path))
        {
            return true;
        }

        // Another film Jellyfin hasn't listed yet, or files that aren't a film's.
        return FilesIn(folder)
            .Where(file => !files.Contains(file, StringComparer.OrdinalIgnoreCase))
            .All(file =>
                VideoExtensions.Contains(Path.GetExtension(file))
                    ? SizeOf(file) < OtherFilmBytes
                    : SidecarExtensions.Contains(Path.GetExtension(file)));
    }

    // Jellyfin lists a game's disc image in a mixed library as a movie.
    private static bool IsFilm(string path) =>
        File.Exists(path)
            ? VideoExtensions.Contains(Path.GetExtension(path))
            : Directory.Exists(Path.Combine(path, "VIDEO_TS")) || Directory.Exists(Path.Combine(path, "BDMV"));

    /// <summary>
    /// The same title by id, by being in its folder, or by the folder's name
    /// (Sonarr and Radarr can see a drive by another name).
    /// </summary>
    public static bool IsKnown(JellyfinFileItem item, string folder, IEnumerable<ArrKnownTitle> known) =>
        known.Any(title =>
            Same(item.TmdbId, title.TmdbId) ||
            Same(item.TvdbId, title.TvdbId) ||
            Same(item.ImdbId, title.ImdbId) ||
            Same(NameOf(folder), NameOf(title.Path)) ||
            PathContainment.IsPathUnderRoot(item.Path, title.Path));

    /// <summary>Every downloads folder; disabled drives' too, when the question is what to keep away from.</summary>
    public static async Task<List<string>> DownloadRootsAsync(ISettingsService service, bool includeDisabled = false)
    {
        var settings = await service.GetSettingsAsync();

        return settings.ScanProfiles()
            .Where(profile => profile.Enabled || includeDisabled)
            .SelectMany(profile => profile.AllDownloadPaths().Append(profile.SeedOnlyPath))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool Same(string one, string other) =>
        one.Length > 0 && string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    private static string NameOf(string path) =>
        Path.GetFileName(path.Replace('/', '\\').TrimEnd('\\'));

    private static string FolderOf(string path) =>
        Directory.Exists(path)
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))
            : Path.GetDirectoryName(Path.GetFullPath(path)) ?? path;

    private static List<string> FilesIn(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static long SizeOf(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
