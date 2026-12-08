using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>One of the folders a split season is in.</summary>
public sealed record SeasonFolderInfo(
    string Name,
    string Path,
    int Episodes,
    int OtherFiles,
    DateTime CreatedUtc,
    bool Keep);

/// <summary>
/// A show with one season in two or more folders ("Season 06" and
/// "Season 6"), which Jellyfin shows as two seasons.
/// </summary>
public sealed record SplitSeason(
    string Show,
    string ShowFolder,
    int Season,
    string KeepName,
    IReadOnlyList<SeasonFolderInfo> Folders,
    string Why,
    ArrItem? SonarrShow,
    IReadOnlyList<string> Warnings)
{
    public string Key => $"{ShowFolder}|{Season}";

    public string SeasonLabel => Season == 0 ? "Specials" : $"Season {Season}";

    public IEnumerable<SeasonFolderInfo> Strays => Folders.Where(folder => !folder.Keep);
}

/// <summary>
/// One of the folders a show on more than one drive is in. Seeding: how many
/// of its media files have another name (a download a torrent seeds from),
/// which a merge leaves where they are.
/// </summary>
public sealed record TitleFolderInfo(
    string Path,
    string Drive,
    int MediaFiles,
    long SizeBytes,
    bool AppUses,
    int Seeding = 0)
{
    /// <summary>Media files a merge could move.</summary>
    public int Movable => MediaFiles - Seeding;
}

/// <summary>
/// One title with a folder on more than one drive's library ("M:\TV\Pier"
/// and "N:\TV\Pier"; an artist's, an author's, a film's): what's in it is
/// split between drives, and Sonarr, Radarr or Lidarr only knows one of
/// the folders.
/// </summary>
public sealed record SplitTitle(
    string Kind,
    string Name,
    IReadOnlyList<TitleFolderInfo> Folders,
    ArrItem? AppItem)
{
    public string Key => string.Join("|", Folders.Select(folder => folder.Path));

    /// <summary>Kept unless someone picks another: the one the app uses, or the one with the most in it.</summary>
    public TitleFolderInfo Suggested =>
        Folders.FirstOrDefault(folder => folder.AppUses) ?? Folders.OrderByDescending(folder => folder.MediaFiles).ThenByDescending(folder => folder.SizeBytes).First();

    /// <summary>
    /// Split only because of seeding: at most one folder has anything a merge
    /// could move, so whichever is kept, the seeding files stay in the other
    /// and the title is still on two drives afterwards.
    /// </summary>
    public bool HeldBySeeding =>
        Folders.Any(folder => folder.Seeding > 0) && Folders.Count(folder => folder.Movable > 0) <= 1;
}

/// <summary>
/// A title's folder with nothing to play or read in it, only pictures,
/// .nfo files and the like, which no app is waiting to fill.
/// </summary>
public sealed record LeftoverFolder(string Kind, string Path, int Files, long SizeBytes);

/// <summary>What Folder Fixer found across the libraries of every drive.</summary>
public sealed record AcrossDrives(IReadOnlyList<SplitTitle> Split, IReadOnlyList<LeftoverFolder> Leftovers);

/// <summary>How a merge went.</summary>
public sealed record SeasonMergeResult(
    bool Merged,
    int Moved,
    int Quarantined,
    IReadOnlyList<string> Skipped,
    string Message);

public interface ISeasonCleanupService
{
    /// <summary>Every show on the enabled drives (and in Sonarr) with a season in more than one folder.</summary>
    Task<List<SplitSeason>> FindAsync();

    /// <summary>
    /// Moves everything in the other folders into the one kept, then asks
    /// Sonarr and Jellyfin to look again. Nothing is deleted: a picture or
    /// .nfo the kept folder already has goes to Quarantine, and a file a
    /// torrent is seeding from, or a video with the same name, is left where
    /// it is.
    /// </summary>
    Task<SeasonMergeResult> MergeAsync(SplitSeason split);

    /// <summary>
    /// Every title (show, film, artist, author, comic series) with a folder
    /// on more than one drive's library, and title folders with nothing in
    /// them but pictures and .nfo files.
    /// </summary>
    Task<AcrossDrives> FindAcrossDrivesAsync();

    /// <summary>Sends a leftover folder's files to Quarantine and removes the folder. Null when done; otherwise why not.</summary>
    Task<string?> QuarantineFolderAsync(LeftoverFolder folder);
}

public class SeasonCleanupService : ISeasonCleanupService
{
    private static readonly HashSet<string> VideoExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".mkv", ".mp4", ".avi", ".m4v", ".mov", ".ts", ".m2ts", ".wmv", ".webm", ".mpg", ".mpeg" };

    private readonly ISettingsService _settings;
    private readonly IArrPathService _arrPaths;
    private readonly ISonarrClient _sonarr;
    private readonly ITorrentClient _torrents;
    private readonly IJellyfinClient _jellyfin;
    private readonly IQuarantineService _quarantine;
    private readonly IHistoryService _history;

    public SeasonCleanupService(
        ISettingsService settings,
        IArrPathService arrPaths,
        ISonarrClient sonarr,
        ITorrentClient torrents,
        IJellyfinClient jellyfin,
        IQuarantineService quarantine,
        IHistoryService history)
    {
        _settings = settings;
        _arrPaths = arrPaths;
        _sonarr = sonarr;
        _torrents = torrents;
        _jellyfin = jellyfin;
        _quarantine = quarantine;
        _history = history;
    }

    public async Task<List<SplitSeason>> FindAsync()
    {
        var shows =
            await _arrPaths.GetAllAsync(StorageKinds.Tv);

        var formats =
            shows.Count > 0 ? await _sonarr.GetFolderFormatsAsync() : null;

        var showFolders =
            new Dictionary<string, ArrItem?>(StringComparer.OrdinalIgnoreCase);

        foreach (var profile in (await _settings.GetSettingsAsync()).ProfilesFor(null))
        {
            if (!string.IsNullOrWhiteSpace(profile.TvLibraryPath) && Directory.Exists(profile.TvLibraryPath))
            {
                foreach (var folder in Directory.EnumerateDirectories(profile.TvLibraryPath))
                {
                    showFolders[Path.TrimEndingDirectorySeparator(folder)] = null;
                }
            }
        }

        foreach (var show in shows)
        {
            var folder = Path.TrimEndingDirectorySeparator(show.Path.Replace('/', '\\'));

            if (Directory.Exists(folder))
            {
                showFolders[folder] = show;
            }
        }

        var found = new List<SplitSeason>();

        foreach (var (folder, show) in showFolders.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            found.AddRange(Find(folder, show, formats));
        }

        return found;
    }

    /// <summary>The libraries looked across, the app that keeps each kind's folders, and what counts as its media.</summary>
    private static readonly (string Kind, Func<DriveProfile, string> Library)[] Libraries =
    [
        (StorageKinds.Movies, profile => profile.MovieLibraryPath),
        (StorageKinds.Tv, profile => profile.TvLibraryPath),
        (StorageKinds.Music, profile => profile.MusicLibraryPath),
        (StorageKinds.Books, profile => profile.BookLibraryPath),
        (StorageKinds.Audiobooks, profile => profile.AudiobookLibraryPath),
        (StorageKinds.Comics, profile => profile.ComicLibraryPath)
    ];

    private static readonly HashSet<string> ComicExtensions = new(StringComparer.OrdinalIgnoreCase) { ".cbz", ".cbr", ".cb7", ".cbt", ".pdf", ".epub" };

    /// <summary>What a folder left behind holds: pictures and info files, never anything else.</summary>
    private static readonly HashSet<string> MetadataExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".tbn", ".nfo", ".opf" };

    private static readonly HashSet<string> AudiobookExtensions = new(StringComparer.OrdinalIgnoreCase) { ".m4b", ".m4a", ".mp3", ".flac", ".ogg", ".opus", ".aac", ".wma" };

    /// <summary>A file that is what the library is for: a video, a track, a book, an issue.</summary>
    public static bool IsMedia(string kind, string extension) =>
        kind switch
        {
            StorageKinds.Movies or StorageKinds.Tv => VideoExtensions.Contains(extension),
            StorageKinds.Music => MusicFormats.IsAudio(extension),
            StorageKinds.Books => Metadata.BookShelf.Extensions.Contains(extension) || ComicExtensions.Contains(extension),
            StorageKinds.Audiobooks => AudiobookExtensions.Contains(extension),
            StorageKinds.Comics => ComicExtensions.Contains(extension),
            _ => false
        };

    public async Task<AcrossDrives> FindAcrossDrivesAsync()
    {
        var settings = await _settings.GetSettingsAsync();
        var split = new List<SplitTitle>();
        var leftovers = new List<LeftoverFolder>();

        foreach (var (kind, library) in Libraries)
        {
            // Only folders that are titles: a Calibre library keeps its own folders, which mustn't be moved by hand.
            var roots =
                settings.ProfilesFor(null)
                    .Select(library)
                    .Where(root => !string.IsNullOrWhiteSpace(root) && Directory.Exists(root) && !Metadata.Calibre.IsLibrary(root))
                    .Select(Path.TrimEndingDirectorySeparator)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

            var folders = new List<string>();

            foreach (var root in roots)
            {
                try
                {
                    folders.AddRange(Directory.EnumerateDirectories(root).Select(Path.TrimEndingDirectorySeparator));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    AppLog.Warn($"Couldn't read {root}: {exception.Message}");
                }
            }

            if (folders.Count == 0)
            {
                continue;
            }

            IReadOnlyList<ArrItem> items = [];

            try
            {
                items = await _arrPaths.GetAllAsync(kind);
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                AppLog.Warn($"Couldn't read the {kind} app's folders: {exception.Message}");
            }

            var appFolders =
                items.Where(item => !string.IsNullOrWhiteSpace(item.Path))
                    .GroupBy(item => Path.TrimEndingDirectorySeparator(item.Path.Replace('/', Path.DirectorySeparatorChar)), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

            var found = FindAcrossDrives(kind, folders, appFolders, folder => Describe(kind, folder));
            split.AddRange(found);

            // A folder with nothing to play or read, not part of a split title, which no app is waiting to fill.
            var inSplit = found.SelectMany(title => title.Folders).Select(folder => folder.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var folder in folders.Where(folder => !inSplit.Contains(folder) && !appFolders.ContainsKey(folder)))
            {
                // Only pictures and info files in it, and nothing else at all: anything else (a comic, a PDF, a file of another kind) means it isn't left over.
                if (OnlyMetadata(folder) is { } files)
                {
                    leftovers.Add(new LeftoverFolder(kind, folder, files.Count, files.Sum(file => file.Length)));
                }
            }
        }

        return new AcrossDrives(split, leftovers.OrderBy(folder => folder.Kind).ThenBy(folder => folder.Path, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>
    /// Title folders with the same name on more than one drive. "Pier" and
    /// "Pier (2019)" are one title; "Pier (2019)" and "Pier (1975)" aren't.
    /// </summary>
    public static List<SplitTitle> FindAcrossDrives(
        string kind,
        IReadOnlyList<string> folders,
        IReadOnlyDictionary<string, ArrItem> appFolders,
        Func<string, TitleFolderInfo> describe)
    {
        var found = new List<SplitTitle>();

        foreach (var group in folders.GroupBy(folder => MusicAnalyzer.Key(SeasonFolders.WithoutYear(Path.GetFileName(folder)))).Where(group => group.Key.Length > 0))
        {
            var years = group.Select(folder => SeasonFolders.YearOf(Path.GetFileName(folder))).OfType<int>().Distinct().ToList();

            if (years.Count > 1 || group.Select(StoragePlanner.RootOf).Distinct(StringComparer.OrdinalIgnoreCase).Count() < 2)
            {
                continue;
            }

            var infos =
                group.Select(folder => describe(folder) with { AppUses = appFolders.ContainsKey(folder) })
                    .OrderBy(info => info.Drive, StringComparer.OrdinalIgnoreCase)
                    .ToList();

            var item = group.Select(folder => appFolders.GetValueOrDefault(folder)).FirstOrDefault(entry => entry is not null);

            found.Add(new SplitTitle(kind, item?.Title is { Length: > 0 } title ? title : Path.GetFileName(group.First()), infos, item));
        }

        return found.OrderBy(title => title.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<string?> QuarantineFolderAsync(LeftoverFolder folder)
    {
        if (!Directory.Exists(folder.Path))
        {
            return null;
        }

        // Looked at again: something other than pictures and info files may have arrived since.
        if (OnlyMetadata(folder.Path)?.Select(file => file.FullName).ToList() is not { } files)
        {
            return "Something other than pictures and info files is in it now, so it was left.";
        }

        var failed = 0;

        foreach (var file in files)
        {
            if (await _quarantine.QuarantineFileAsync(file) is null)
            {
                failed++;
            }
        }

        try
        {
            foreach (var empty in Directory.EnumerateDirectories(folder.Path, "*", SearchOption.AllDirectories).OrderByDescending(path => path.Length).Append(folder.Path))
            {
                if (Directory.Exists(empty) && !Directory.EnumerateFileSystemEntries(empty).Any())
                {
                    Directory.Delete(empty);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"Its files went to Quarantine, but the folder couldn't be removed: {exception.Message}";
        }

        await _history.AddRecordAsync(
            new HistoryRecord
            {
                ActionType = HistoryActionType.JunkFileQuarantined,
                FileName = Path.GetFileName(folder.Path),
                LibraryPath = folder.Path,
                Success = failed == 0,
                Message = $"{Path.GetFileName(folder.Path)}: a folder with only pictures and .nfo files; {files.Count - failed} file(s) went to Quarantine."
            });

        return failed == 0 ? null : $"{failed} file(s) couldn't be put in Quarantine, so the folder stays.";
    }

    /// <summary>The folder's files when every one is a picture or an info file (and there's at least one); otherwise null.</summary>
    public static List<FileInfo>? OnlyMetadata(string folder)
    {
        try
        {
            var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(path => new FileInfo(path)).ToList();

            return files.Count > 0 && files.All(file => MetadataExtensions.Contains(file.Extension)) ? files : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static TitleFolderInfo Describe(string kind, string folder)
    {
        try
        {
            var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(path => new FileInfo(path)).ToList();
            var media = files.Where(file => IsMedia(kind, file.Extension) && !file.Name.Contains("sample", StringComparison.OrdinalIgnoreCase)).ToList();

            return new TitleFolderInfo(
                folder,
                StoragePlanner.RootOf(folder),
                media.Count,
                files.Sum(file => file.Length),
                false,
                // The same test a merge uses to leave a file where it is.
                media.Count(file => NativeHardlinks.GetIdentity(file.FullName) is { LinkCount: > 1 }));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new TitleFolderInfo(folder, StoragePlanner.RootOf(folder), 0, 0, false);
        }
    }

    /// <summary>The split seasons in one show's folder.</summary>
    public static List<SplitSeason> Find(
        string showFolder,
        ArrItem? sonarrShow,
        ArrFolderFormats? sonarrFormats)
    {
        List<string> folders;

        try
        {
            folders = Directory.GetDirectories(showFolder).ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var splits = new List<SplitSeason>();

        var bySeason =
            folders
                .Select(path => (Path: path, Number: SeasonFolders.NumberOf(Path.GetFileName(path))))
                .Where(entry => entry.Number is not null)
                .GroupBy(entry => entry.Number!.Value.Season)
                .Where(group => group.Count() > 1);

        foreach (var group in bySeason)
        {
            var season = group.Key;

            var infos =
                group
                    .Select(entry => Describe(entry.Path))
                    .ToList();

            // Sonarr's name when Sonarr has the show: it puts the next
            // episode there whatever else is on disk. Otherwise the folder
            // with the most episodes.
            var sonarrName =
                sonarrShow is not null && sonarrFormats is not null
                    ? ArrFolderNamer.Season(season == 0 ? sonarrFormats.SpecialsFolderFormat : sonarrFormats.SeasonFolderFormat, season)
                    : null;

            var keepName =
                sonarrName ??
                infos
                    .OrderByDescending(info => info.Episodes)
                    .ThenBy(info => info.CreatedUtc)
                    .First()
                    .Name;

            infos =
                infos
                    .Select(info => info with { Keep = string.Equals(info.Name, keepName, StringComparison.OrdinalIgnoreCase) })
                    .OrderByDescending(info => info.Keep)
                    .ThenBy(info => info.CreatedUtc)
                    .ToList();

            var warnings = new List<string>();

            var episodesInBoth =
                infos
                    .SelectMany(info => EpisodeCodes(info.Path).Select(code => (code, info.Name)))
                    .GroupBy(entry => entry.code)
                    .Where(entry => entry.Select(item => item.Name).Distinct().Count() > 1)
                    .Select(entry => entry.Key)
                    .OrderBy(code => code)
                    .ToList();

            if (episodesInBoth.Count > 0)
            {
                warnings.Add(
                    $"{string.Join(", ", episodesInBoth.Take(5))}{(episodesInBoth.Count > 5 ? "..." : "")} " +
                    "are in more than one of these folders. After merging, Duplicates can pick which copy to keep.");
            }

            splits.Add(
                new SplitSeason(
                    sonarrShow?.Title ?? Path.GetFileName(showFolder),
                    showFolder,
                    season,
                    keepName,
                    infos,
                    Explain(infos, keepName, sonarrShow, sonarrFormats, season),
                    sonarrShow,
                    warnings));
        }

        return splits;
    }

    public async Task<SeasonMergeResult> MergeAsync(SplitSeason split)
    {
        var keepFolder = Path.Combine(split.ShowFolder, split.KeepName);
        var seeding = await SeedingPathsAsync();

        Directory.CreateDirectory(keepFolder);

        var moved = 0;
        var quarantined = 0;
        var skipped = new List<string>();

        foreach (var stray in split.Strays)
        {
            if (!Directory.Exists(stray.Path))
            {
                continue;
            }

            foreach (var entry in Directory.EnumerateFileSystemEntries(stray.Path).ToList())
            {
                var name = Path.GetFileName(entry);
                var target = Path.Combine(keepFolder, name);
                var isFolder = Directory.Exists(entry);

                if (seeding.Any(path => PathContainment.IsPathUnderRoot(entry, path) || PathContainment.IsPathUnderRoot(path, entry) || string.Equals(path, entry, StringComparison.OrdinalIgnoreCase)))
                {
                    skipped.Add($"{name}: a torrent is seeding from it");
                    continue;
                }

                try
                {
                    if (File.Exists(target) || Directory.Exists(target))
                    {
                        // The kept folder's own picture or .nfo wins; this
                        // copy goes where it can be put back from.
                        if (!isFolder && !VideoExtensions.Contains(Path.GetExtension(name)) &&
                            await _quarantine.QuarantineFileAsync(entry) is not null)
                        {
                            quarantined++;
                        }
                        else
                        {
                            skipped.Add($"{name}: {split.KeepName} already has one");
                        }

                        continue;
                    }

                    if (isFolder)
                    {
                        Directory.Move(entry, target);
                    }
                    else
                    {
                        File.Move(entry, target);
                    }

                    moved++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    skipped.Add($"{name}: {exception.Message}");
                }
            }

            try
            {
                if (!Directory.EnumerateFileSystemEntries(stray.Path).Any())
                {
                    Directory.Delete(stray.Path);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                skipped.Add($"{stray.Name}: couldn't remove the empty folder ({exception.Message})");
            }
        }

        if (split.SonarrShow is not null)
        {
            await _arrPaths.RescanAsync(StorageKinds.Tv, split.SonarrShow);
        }

        try
        {
            await _jellyfin.FoldersChangedAsync([split.ShowFolder]);
        }
        catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException)
        {
            // Jellyfin not set up or not running: its next library scan finds it.
        }

        var strayNames = string.Join(" and ", split.Strays.Select(stray => $"\"{stray.Name}\""));
        var merged = skipped.Count == 0;

        var message =
            $"Moved {moved} item(s) from {strayNames} into \"{split.KeepName}\"" +
            (quarantined > 0 ? $"; {quarantined} picture(s) or .nfo file(s) it already had went to Quarantine" : string.Empty) +
            (merged ? "." : $". Left where they were: {string.Join("; ", skipped.Take(5))}{(skipped.Count > 5 ? "..." : "")}");

        await _history.AddRecordAsync(
            new HistoryRecord
            {
                ActionType = HistoryActionType.SeasonMerged,
                FileName = $"{split.Show} {split.SeasonLabel}",
                LibraryPath = keepFolder,
                Success = merged,
                Message = message
            });

        return new SeasonMergeResult(merged, moved, quarantined, skipped, message);
    }

    private async Task<List<string>> SeedingPathsAsync()
    {
        try
        {
            return (await _torrents.TryGetTorrentsAsync() ?? [])
                .Select(torrent => torrent.ContentPath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => Path.TrimEndingDirectorySeparator(path.Replace('/', '\\')))
                .ToList();
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            return [];
        }
    }

    private static SeasonFolderInfo Describe(string path)
    {
        var files =
            Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).ToList();

        var episodes =
            files.Count(file => VideoExtensions.Contains(Path.GetExtension(file)) && !file.Contains("sample", StringComparison.OrdinalIgnoreCase));

        return new SeasonFolderInfo(
            Path.GetFileName(path),
            path,
            episodes,
            files.Count - episodes,
            Directory.GetCreationTimeUtc(path),
            false);
    }

    private static IEnumerable<string> EpisodeCodes(string folder) =>
        Directory.EnumerateFiles(folder)
            .Where(file => VideoExtensions.Contains(Path.GetExtension(file)))
            .Select(file => System.Text.RegularExpressions.Regex.Match(Path.GetFileName(file), @"S(\d{1,3})E(\d{1,3})", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            .Where(match => match.Success)
            .Select(match => $"S{int.Parse(match.Groups[1].Value):00}E{int.Parse(match.Groups[2].Value):00}")
            .Distinct();

    /// <summary>Why there are two folders, as far as can be told, and which is kept.</summary>
    private static string Explain(
        IReadOnlyList<SeasonFolderInfo> folders,
        string keepName,
        ArrItem? sonarrShow,
        ArrFolderFormats? sonarrFormats,
        int season)
    {
        var keep = folders.FirstOrDefault(folder => folder.Keep);
        var strays = folders.Where(folder => !folder.Keep).ToList();

        if (sonarrShow is null || sonarrFormats is null)
        {
            return $"Sonarr doesn't have this show, so the folder with the most episodes, \"{keepName}\", is kept.";
        }

        var format = season == 0 ? sonarrFormats.SpecialsFolderFormat : sonarrFormats.SeasonFolderFormat;
        var text = $"Sonarr's season folder format is \"{format}\", so it puts new episodes in \"{keepName}\".";

        if (keep is null)
        {
            return text + $" There's no \"{keepName}\" folder yet; it is made and everything moved into it.";
        }

        foreach (var stray in strays)
        {
            text +=
                stray.CreatedUtc < keep.CreatedUtc
                    ? $" \"{stray.Name}\" was made earlier ({stray.CreatedUtc.ToLocalTime():MMM d, yyyy}), before Sonarr's folder: most likely imported by hand or by another tool, or Sonarr's format has changed since."
                    : $" \"{stray.Name}\" was made later ({stray.CreatedUtc.ToLocalTime():MMM d, yyyy}), so not by Sonarr: by hand or by another tool.";
        }

        return text;
    }
}
