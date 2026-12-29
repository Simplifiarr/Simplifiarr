using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Lost titles: movies and shows Radarr or Sonarr say have files, but whose
/// folder is gone or empty, while the finished downloads are still on a
/// drive. Sonarr and Radarr don't notice when the whole library folder was
/// emptied (they skip an empty one), and neither does Jellyfin.
///
/// A repair gives each download a second name in the library on its own
/// drive, points the app at the new folder and checks it has every file.
/// Nothing is ever downloaded, and no file's data is ever deleted: an undo
/// only takes away names that are still another name for the download.
/// </summary>
public interface ILostTitlesService
{
    /// <summary>What the last look found; null before the first.</summary>
    LostTitlesResult? Last { get; }

    /// <summary>Looks again. Changes nothing.</summary>
    Task<LostTitlesResult> FindAsync();

    /// <summary>
    /// Looks each of these up again and repairs those that still can be,
    /// then finishes the library folders that were left empty.
    /// </summary>
    Task<IReadOnlyList<LostTitleOutcome>> FixAsync(IReadOnlyCollection<LostTitle> titles);

    /// <summary>
    /// The folders Jellyfin's libraries read that are empty or gone while it
    /// still lists titles in them. Changes nothing.
    /// </summary>
    Task<IReadOnlyList<EmptiedLibrary>> FindEmptiedAsync();

    /// <summary>
    /// Clears what Jellyfin still lists in those of them that can be: a
    /// .keep file goes in (and the folder is made again if it's gone), then
    /// Jellyfin scans. Never while that would make an app download again.
    /// </summary>
    /// <param name="which">Which ones; null for all.</param>
    Task<IReadOnlyList<LostTitleOutcome>> FinishEmptiedAsync(Func<EmptiedLibrary, bool>? which = null);

    /// <summary>After a scan: looks, and repairs what is certain when that is switched on.</summary>
    Task RunAfterScanAsync();

    /// <summary>Undoes the repair with this History record.</summary>
    Task<LostTitleOutcome> UndoAsync(Guid recordId);
}

public sealed class LostTitlesService : ILostTitlesService
{
    /// <summary>
    /// Jellyfin leaves out names that start with a dot, but no longer takes
    /// the folder for one whose drive is off.
    /// </summary>
    public const string KeepFileName = ".keep";

    private static readonly string[] Kinds = [StorageKinds.Movies, StorageKinds.Tv];

    private readonly ISettingsService _settings;
    private readonly IArrPathService _arr;
    private readonly IFileInventoryService _inventory;
    private readonly ITorrentClient _client;
    private readonly IReleaseParser _parser;
    private readonly IArrNamingService _naming;
    private readonly IHardlinkService _hardlinks;
    private readonly IHistoryService _history;
    private readonly IJellyfinClient _jellyfin;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _cachePath = AppPaths.DataFile("lost-titles.json");

    public LostTitlesService(
        ISettingsService settings,
        IArrPathService arr,
        IFileInventoryService inventory,
        ITorrentClient client,
        IReleaseParser parser,
        IArrNamingService naming,
        IHardlinkService hardlinks,
        IHistoryService history,
        IJellyfinClient jellyfin)
    {
        _settings = settings;
        _arr = arr;
        _inventory = inventory;
        _client = client;
        _parser = parser;
        _naming = naming;
        _hardlinks = hardlinks;
        _history = history;
        _jellyfin = jellyfin;

        Last = JsonFileStore.Load<LostTitlesResult>(_cachePath);
    }

    public LostTitlesResult? Last { get; private set; }

    /// <summary>How old a folder's saved listing may be before it is read again.</summary>
    public TimeSpan ListingMaxAge { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Which drive a path is on. A hardlink can't leave it.</summary>
    public Func<string, string> DriveOf { get; set; } =
        path => (Path.GetPathRoot(Path.GetFullPath(path)) ?? path).ToUpperInvariant();

    /// <summary>Whether the drive a path is on is there.</summary>
    public Func<string, bool> IsConnected { get; set; } = TitleFolderState.DriveIsConnected;

    /// <summary>Why the drive a path is on can't hold hardlinks; null when it can.</summary>
    public Func<string, string?> WhyNoHardlinks { get; set; } = NativeHardlinks.WhyNoHardlinks;

    // ---------------------------------------------------------------- find

    public async Task<LostTitlesResult> FindAsync()
    {
        await _gate.WaitAsync();

        try
        {
            return await FindAndKeepAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<LostTitlesResult> FindAndKeepAsync()
    {
        var result = await LookAsync(null);

        result.Emptied = [.. await EmptiedAsync()];

        Last = result;

        try
        {
            JsonFileStore.Save(_cachePath, result);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("Couldn't save the lost titles found; the next scan looks again.", exception);
        }

        return result;
    }

    /// <param name="only">Just these (kind and id); null for all.</param>
    private async Task<LostTitlesResult> LookAsync(IReadOnlySet<(string Kind, int Id)>? only)
    {
        var result = new LostTitlesResult();
        var settings = await _settings.GetSettingsAsync();
        var profiles = settings.ScanProfiles().Where(profile => profile.Enabled).ToList();
        var off = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var lost = new List<(string Kind, ArrItem Item, string Library)>();
        var items = new Dictionary<string, IReadOnlyList<ArrItem>>();
        var libraries = new Dictionary<string, List<string>>();

        foreach (var kind in Kinds)
        {
            try
            {
                items[kind] = await _arr.GetAllAsync(kind);

                libraries[kind] =
                    (await _arr.GetRootFoldersAsync(kind))
                        .Concat(profiles.Select(profile => LibraryOf(profile, kind)))
                        .Where(path => !string.IsNullOrWhiteSpace(path))
                        .Select(Clean)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
            }
            catch (Exception exception) when (IsConnectionProblem(exception))
            {
                result.Problems.Add($"Couldn't ask {AppOf(kind)}: {exception.Message}");
                items[kind] = [];

                continue;
            }

            foreach (var item in items[kind].Where(item => item.FilesOnRecord > 0 && Path.IsPathFullyQualified(Clean(item.Path))))
            {
                if (only is not null && !only.Contains((kind, item.Id)))
                {
                    continue;
                }

                // A drive that is off says nothing about what is on it.
                if (!IsConnected(item.Path))
                {
                    var drive = DriveOf(Clean(item.Path));
                    off[drive] = off.GetValueOrDefault(drive) + 1;

                    continue;
                }

                if (TitleFolderState.IsGoneOrEmpty(item.Path))
                {
                    lost.Add((kind, item, LibraryFolderOf(item.Path, libraries[kind])));
                }
            }
        }

        result.DrivesOff = off.Select(entry => $"{entry.Key} ({entry.Value} title(s))").Order().ToList();

        if (lost.Count == 0)
        {
            return result;
        }

        // Asked only now: with nothing lost there is nothing to match.
        var recorded = new Dictionary<(string, int), IReadOnlyList<ArrRecordedFile>>();

        foreach (var (kind, item, _) in lost)
        {
            try
            {
                recorded[(kind, item.Id)] = await _arr.GetRecordedFilesAsync(kind, item);
            }
            catch (Exception exception) when (IsConnectionProblem(exception))
            {
                result.Problems.Add($"Couldn't ask {item.Source} for the files of {item.Title}: {exception.Message}");
            }
        }

        var downloads = await ReadDownloadsAsync(settings, profiles, recorded.Values.SelectMany(files => files).Select(file => file.SizeBytes).ToHashSet());
        var history = await _history.GetHistoryAsync();

        foreach (var (kind, item, library) in lost)
        {
            result.Titles.Add(
                await PlanAsync(
                    kind,
                    item,
                    library,
                    recorded.GetValueOrDefault((kind, item.Id)) ?? [],
                    items[kind],
                    libraries[kind],
                    profiles,
                    downloads,
                    history));
        }

        result.Titles =
            result.Titles
                .OrderByDescending(title => title.CanFix)
                .ThenBy(title => title.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();

        return result;
    }

    private sealed record Download(FileRecord File, string Root, bool SeedOnly);

    private sealed record Downloads(ILookup<long, Download> BySize, bool ClientReachable, UnfinishedDownloads Unfinished, List<string> DrivesOff);

    /// <summary>Every video in a downloads folder with one of these sizes.</summary>
    private async Task<Downloads> ReadDownloadsAsync(SimplifiarrSettings settings, List<DriveProfile> profiles, HashSet<long> sizes)
    {
        // Every drive's, turned off or not: what is only for seeding stays that way.
        var seedOnly =
            settings.ScanProfiles()
                .Select(profile => profile.SeedOnlyPath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(Clean)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        var roots =
            profiles.SelectMany(profile => profile.AllDownloadPaths())
                .Select(Clean)
                .Concat(seedOnly)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path.Length)
                .ToList();

        var libraries =
            profiles.SelectMany(profile => new[] { profile.MovieLibraryPath, profile.TvLibraryPath, profile.VideoLibraryPath })
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(Clean)
                .ToList();

        var found = new Dictionary<string, Download>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots.Where(Directory.Exists))
        {
            var stale = _inventory.GetLastScanUtc(root) is not { } read || DateTime.UtcNow - read > ListingMaxAge;

            foreach (var file in await _inventory.GetInventoryAsync(root, forceRefresh: stale))
            {
                if (file.FileType != FileType.Video || !sizes.Contains(file.SizeBytes) || file.SizeBytes <= 0 || SampleFileDetector.IsSample(file) ||
                    // A library inside the downloads folder isn't downloads.
                    libraries.Any(library => library.Length > root.Length && PathContainment.IsPathUnderRoot(library, root) && PathContainment.IsPathUnderRoot(file.FullPath, library)))
                {
                    continue;
                }

                found.TryAdd(file.FullPath, new Download(file, root, seedOnly.Any(folder => PathContainment.IsPathUnderRoot(file.FullPath, folder))));
            }
        }

        var torrents = await _client.TryGetTorrentsAsync();

        return new Downloads(
            found.Values.ToLookup(download => download.File.SizeBytes),
            torrents is not null,
            torrents is null ? UnfinishedDownloads.None : await UnfinishedDownloads.FromAsync(torrents, _client),
            profiles.SelectMany(profile => profile.AllDownloadPaths())
                .Where(path => !IsConnected(path))
                .Select(path => DriveOf(Clean(path)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order()
                .ToList());
    }

    private async Task<LostTitle> PlanAsync(
        string kind,
        ArrItem item,
        string library,
        IReadOnlyList<ArrRecordedFile> recorded,
        IReadOnlyList<ArrItem> items,
        List<string> libraries,
        List<DriveProfile> profiles,
        Downloads downloads,
        IReadOnlyList<HistoryRecord> history)
    {
        var name = TitleFolderState.NameOf(item.Path);

        var title =
            new LostTitle
            {
                Kind = kind,
                Source = item.Source,
                ItemId = item.Id,
                Title = item.Title,
                Year = item.Year,
                OldFolder = Clean(item.Path),
                OldLibrary = library,
                FolderIsEmpty = Directory.Exists(Clean(item.Path)),
                FilesOnRecord = item.FilesOnRecord
            };

        // Another disk can take a drive's letter, so without the library
        // folder there's no telling a lost title from a drive that is off -
        // unless what was next to it is still there.
        var libraryDeleted = WasDeleted(library, libraries);

        if (!libraryDeleted && !TitleFolderState.IsReadable(library))
        {
            return title with { Reason = $"Its library folder {library} isn't there either, so its drive may be off or have another letter. If you deleted that folder, make an empty one there and check again." };
        }

        if (libraries.Select(root => Path.Combine(root, name)).FirstOrDefault(folder => !TitleFolderState.Same(folder, item.Path) && Directory.Exists(folder)) is { } elsewhere)
        {
            return title with { Reason = $"There is already a folder of this name at {elsewhere}. If that is it, \"Check folders\" below can point {item.Source} there." };
        }

        if (recorded.Count == 0)
        {
            return title with { Reason = $"{item.Source} didn't say which files it had." };
        }

        var matched = new List<(ArrRecordedFile File, Download Download)>();
        var none = new List<string>();
        var several = new List<string>();
        var seedOnly = new List<string>();

        foreach (var file in recorded)
        {
            var found = new List<Download>();

            foreach (var download in downloads.BySize[file.SizeBytes])
            {
                if (await IsMatchAsync(kind, item, file, download, items))
                {
                    found.Add(download);
                }
            }

            // Two names of one file (another tracker's torrent of it) are one match.
            var distinct =
                found
                    .Where(download => !download.SeedOnly)
                    .DistinctBy(download => NativeHardlinks.GetIdentity(download.File.FullPath) is { } identity
                        ? $"{identity.VolumeSerialNumber}:{identity.FileIndex}"
                        : download.File.FullPath, StringComparer.OrdinalIgnoreCase)
                    .ToList();

            switch (distinct.Count)
            {
                case 1:
                    matched.Add((file, distinct[0]));
                    break;
                case > 1:
                    several.Add(file.Label);
                    break;
                default:
                    (found.Count > 0 ? seedOnly : none).Add(file.Label);
                    break;
            }
        }

        title = title with
        {
            Files = matched.Select(match => new LostFile(match.Download.File.FullPath, Relative(match.File.RelativePath), match.File.SizeBytes)).ToList()
        };

        if (none.Count > 0)
        {
            return title with
            {
                Reason =
                    "No finished download of the same size was found for " +
                    (none.Count == recorded.Count ? "any of its files." : $"{none.Count} of its {recorded.Count} files: {Few(none)}.") +
                    (downloads.DrivesOff.Count == 0 ? string.Empty : $" {string.Join(" and ", downloads.DrivesOff)} couldn't be looked in: turn the drive on and check again.")
            };
        }

        if (seedOnly.Count > 0)
        {
            return title with { Reason = $"The only download of {Few(seedOnly)} is in a seed-only folder, which is never used for the library." };
        }

        if (several.Count > 0)
        {
            return title with { Reason = $"More than one download could be {Few(several)}, so which to use is up to you." };
        }

        if (!downloads.ClientReachable)
        {
            return title with { Reason = $"{_client.Name} can't be reached, so there's no telling whether the downloads are complete." };
        }

        if (matched.Where(match => downloads.Unfinished.Contains(match.Download.File.FullPath)).Select(match => match.File.Label).ToList() is { Count: > 0 } unfinished)
        {
            return title with { Reason = $"Still downloading, or being checked or moved: {Few(unfinished)}." };
        }

        var drives = matched.Select(match => DriveOf(match.Download.File.FullPath)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (drives.Count > 1)
        {
            return title with { Reason = $"Its downloads are on more than one drive ({string.Join(", ", drives.Order())}), and one folder can't be hardlinked from both." };
        }

        var targets = matched.Select(match => TargetLibrary(kind, match.Download.File.FullPath, profiles)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (targets is not [{ } target])
        {
            return title with { Reason = $"{drives[0]} has {(targets.All(entry => entry is null) ? "no" : "more than one possible")} {(kind == StorageKinds.Tv ? "TV" : "movie")} library folder for it in Settings." };
        }

        title = title with { NewLibrary = target, NewFolder = Path.Combine(target, name) };

        if (Path.Exists(title.NewFolder))
        {
            return title with { Reason = $"{title.NewFolder} is there already{(TitleFolderState.HasFiles(title.NewFolder) ? string.Empty : ", though empty: delete that folder and check again")}." };
        }

        if (WhyNoHardlinks(target) is { } noLinks)
        {
            return title with { Reason = $"{noLinks}." };
        }

        // Its place in the folder is the one the app has on record, so the
        // app knows every file again as soon as it has the new folder.
        var paths = title.Files.Select(file => Path.GetFullPath(Path.Combine(title.NewFolder, file.RelativePath))).ToList();

        if (title.Files.Any(file => file.RelativePath.Length == 0 || Path.IsPathRooted(file.RelativePath)) ||
            paths.Any(path => !PathContainment.IsPathUnderRoot(path, title.NewFolder) || TitleFolderState.Same(path, title.NewFolder)) ||
            paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Count ||
            title.Files.DistinctBy(file => file.DownloadPath, StringComparer.OrdinalIgnoreCase).Count() != paths.Count)
        {
            return title with { Reason = $"The file names {item.Source} has on record can't be used." };
        }

        var roots = profiles.SelectMany(profile => new[] { profile.MovieLibraryPath, profile.TvLibraryPath }).Where(path => !string.IsNullOrWhiteSpace(path)).ToList();
        var downloadRoots = profiles.SelectMany(profile => profile.AllDownloadPaths()).ToList();

        if (title.Files.Select(file => MoviePromotionCandidateService.FindLibraryLink(file.DownloadPath, roots, downloadRoots)).FirstOrDefault(link => link is not null) is { } linked)
        {
            return title with { Reason = $"Its download is already in your library, as {linked}." };
        }

        return title with { OnlyByHand = libraryDeleted ? $"Its library folder {library} was deleted, so this isn't fixed by itself." : OnlyByHand(title, downloads, history) };
    }

    private static string? OnlyByHand(LostTitle title, Downloads downloads, IReadOnlyList<HistoryRecord> history)
    {
        var about =
            history
                .Where(record => record.Success)
                .Where(record =>
                    record.ActionType is HistoryActionType.TitleDeleted or HistoryActionType.MovieRolledOff or HistoryActionType.EpisodeRolledOff
                        ? !string.IsNullOrWhiteSpace(record.LibraryPath) && PathContainment.IsPathUnderRoot(record.LibraryPath, title.OldFolder)
                        : record.ActionType == HistoryActionType.LostTitleUndone && record.LostTitle is { } undone && undone.Kind == title.Kind && undone.ItemId == title.ItemId)
                .MaxBy(record => record.TimestampUtc);

        return about switch
        {
            { ActionType: HistoryActionType.LostTitleUndone } => "You undid this fix before, so it isn't repeated by itself.",
            not null => $"Simplifiarr removed files of it on {about.TimestampUtc.ToLocalTime():MMM d, yyyy}, so it isn't brought back by itself.",
            _ when downloads.DrivesOff.Count > 0 => $"{string.Join(" and ", downloads.DrivesOff)} couldn't be looked in, so another copy can't be ruled out.",
            _ => null
        };
    }

    /// <summary>The same size already; now, is it this movie or this episode of this show?</summary>
    private async Task<bool> IsMatchAsync(string kind, ArrItem item, ArrRecordedFile file, Download download, IReadOnlyList<ArrItem> items)
    {
        var release = _parser.Parse(Path.GetFileNameWithoutExtension(download.File.FileName));
        var tv = kind == StorageKinds.Tv;

        if (tv && !(release.Season == file.Season && release.Episode is { } episode && file.Episodes.Contains(episode)) &&
            !(release.AirDate is { } aired && file.AirDates.Contains(aired)))
        {
            return false;
        }

        if (!tv && release.IsTv)
        {
            return false;
        }

        // Sonarr's or Radarr's own reading of the name is the surest: it
        // tells a remake from the original.
        var known = (await _naming.IdentifyAsync(release)).KnownFolder;

        if (!string.IsNullOrWhiteSpace(known))
        {
            if (TitleFolderState.Same(known, item.Path))
            {
                return true;
            }

            if (items.Any(other => other.Id != item.Id && TitleFolderState.Same(other.Path, known)))
            {
                return false;
            }
        }

        // The file's name, or a folder it's in: "Show.S01.1080p\e01.mkv".
        if (IsTitle(release, item, tv))
        {
            return true;
        }

        for (var folder = Path.GetDirectoryName(download.File.FullPath);
             folder is not null && !TitleFolderState.Same(folder, download.Root) && PathContainment.IsPathUnderRoot(folder, download.Root);
             folder = Path.GetDirectoryName(folder))
        {
            if (IsTitle(_parser.Parse(Path.GetFileName(folder)), item, tv))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTitle(ParsedRelease release, ArrItem item, bool tv)
    {
        var name = DuplicateAssetAnalysisService.NormalizeTitle(release.NormalizedTitle);

        if (name.Length == 0)
        {
            return false;
        }

        var plain = DuplicateAssetAnalysisService.NormalizeTitle(item.Title);
        var dated = item.Year is { } year ? DuplicateAssetAnalysisService.NormalizeTitle($"{item.Title} {year}") : plain;

        return (name == plain || name == dated) && (tv || release.Year is null || item.Year is null || release.Year == item.Year);
    }

    /// <summary>The library on a download's own drive: its drive entry's, else the only one there.</summary>
    private string? TargetLibrary(string kind, string downloadPath, List<DriveProfile> profiles)
    {
        var drive = DriveOf(downloadPath);

        bool Fits(string path) =>
            !string.IsNullOrWhiteSpace(path) && Directory.Exists(path) && string.Equals(DriveOf(path), drive, StringComparison.OrdinalIgnoreCase);

        if (MoviePromotionCandidateService.OwningProfile(profiles, downloadPath) is { } owner && Fits(LibraryOf(owner, kind)))
        {
            return Clean(LibraryOf(owner, kind));
        }

        var others =
            profiles
                .Where(profile => !profile.IsCustomLibrary)
                .Select(profile => LibraryOf(profile, kind))
                .Where(Fits)
                .Select(Clean)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        return others.Count == 1 ? others[0] : null;
    }

    // ----------------------------------------------------------------- fix

    public async Task<IReadOnlyList<LostTitleOutcome>> FixAsync(IReadOnlyCollection<LostTitle> titles)
    {
        await _gate.WaitAsync();

        try
        {
            var outcomes = await FixThenFinishAsync(titles, byItself: false);

            await FindAndKeepAsync();

            return outcomes;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RunAfterScanAsync()
    {
        await _gate.WaitAsync();

        try
        {
            var result = await FindAndKeepAsync();

            if (!(await _settings.GetSettingsAsync()).FixLostTitles)
            {
                return;
            }

            var certain = result.Titles.Where(title => title.CanFixByItself).ToList();

            if (certain.Count == 0 && !result.Emptied.Any(library => library.ByItself))
            {
                return;
            }

            await FixThenFinishAsync(certain, byItself: true);
            await FindAndKeepAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<LostTitleOutcome>> FixThenFinishAsync(IReadOnlyCollection<LostTitle> titles, bool byItself)
    {
        var outcomes = new List<LostTitleOutcome>();

        if (titles.Count > 0)
        {
            // What was on the page may be hours old.
            var now = await LookAsync(titles.Select(title => (title.Kind, title.ItemId)).ToHashSet());

            foreach (var asked in titles)
            {
                var title = now.Titles.FirstOrDefault(found => found.Kind == asked.Kind && found.ItemId == asked.ItemId);

                outcomes.Add(
                    title is null
                        ? new LostTitleOutcome(asked.Title, false, now.Problems.FirstOrDefault() ?? "It isn't lost any more, or its drive is off. Nothing was changed.")
                    : !title.CanFix || (byItself && !title.CanFixByItself)
                        ? new LostTitleOutcome(asked.Title, false, title.Reason ?? title.OnlyByHand ?? "It can't be fixed.")
                    : await RepairAsync(title));
            }
        }

        outcomes.AddRange(await FinishAsync(library => library.ByItself));

        return outcomes;
    }

    private async Task<LostTitleOutcome> RepairAsync(LostTitle title)
    {
        var folder = title.NewFolder!;

        // An earlier repair in this batch takes a while; look once more.
        if (!IsConnected(title.OldFolder) || !TitleFolderState.IsGoneOrEmpty(title.OldFolder) || Path.Exists(folder) ||
            // By hand only, after the check above it was deleted.
            (!TitleFolderState.IsReadable(title.OldLibrary) && Path.Exists(title.OldLibrary)))
        {
            return new LostTitleOutcome(title.Title, false, "Its folders changed since the check, so nothing was done.");
        }

        if (await LinkAllAsync(title, folder) is { } problem)
        {
            return await FailAsync(title, $"{problem} Nothing was changed.");
        }

        var item = new ArrItem(title.Source, title.ItemId, title.Title, title.OldFolder, title.Year);
        var refusal = await PointAtAsync(title.Kind, item, folder, title.NewLibrary!);

        if (refusal is { Changed: false })
        {
            await UnlinkAsync(title.Files, folder);

            return await FailAsync(title, $"{refusal.Problem} The new folder was taken away again.");
        }

        var missing = await ConfirmAsync(title, item with { Path = folder });
        var confirmed = missing is null;

        await TellJellyfinAsync([folder]);

        var message =
            $"Linked {title.Files.Count} file(s) of {title.Title} from its downloads into {folder} and pointed {title.Source} there (it was at {title.OldFolder}). " +
            (confirmed ? $"{title.Source} has every file." : $"Not confirmed: {missing}");

        await _history.AddRecordAsync(
            new HistoryRecord
            {
                ActionType = HistoryActionType.LostTitleFixed,
                FileName = title.Title,
                LibraryPath = folder,
                SizeBytes = title.Files.Sum(file => file.SizeBytes),
                Success = confirmed,
                Message = message,
                LostTitle = new LostTitleRepair(title.Kind, title.ItemId, title.Source, title.Title, title.OldFolder, title.OldLibrary, folder, title.NewLibrary!, title.Files)
            });

        return new LostTitleOutcome(title.Title, confirmed, message);
    }

    // Null when every file is in the new folder; otherwise why not, with nothing left behind.
    private async Task<string?> LinkAllAsync(LostTitle title, string folder)
    {
        var made = new List<LostFile>();
        string? problem = null;

        foreach (var file in title.Files)
        {
            var target = Path.Combine(folder, file.RelativePath);

            if (SizeOf(file.DownloadPath) != file.SizeBytes)
            {
                problem = $"{file.DownloadPath} changed since the check.";
                break;
            }

            // Another program made the folder meanwhile: never add to it.
            if (File.Exists(target))
            {
                problem = $"{target} appeared since the check.";
                break;
            }

            var linked = await _hardlinks.CreateHardlinkAsync(file.DownloadPath, target);

            if (!linked.Success)
            {
                problem = $"Couldn't link {Path.GetFileName(file.DownloadPath)}: {linked.ErrorMessage}";
                break;
            }

            made.Add(file);
        }

        problem ??= title.Files.FirstOrDefault(file => SizeOf(Path.Combine(folder, file.RelativePath)) != file.SizeBytes) is { } wrong
            ? $"{wrong.RelativePath} isn't in the new folder after linking it."
            : null;

        if (problem is not null)
        {
            await UnlinkAsync(made, folder);
        }

        return problem;
    }

    private sealed record Refusal(string Problem, bool Changed);

    /// <summary>
    /// Points the app at a folder. Null when it did. When the answer got
    /// lost, the app is asked where it points; if that can't be had either,
    /// it counts as changed, so no file it may now use is taken away.
    /// </summary>
    private async Task<Refusal?> PointAtAsync(string kind, ArrItem item, string folder, string library)
    {
        try
        {
            return await _arr.SetFolderAsync(kind, item, folder, library) is { } refused ? new Refusal(refused, Changed: false) : null;
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            try
            {
                var now = (await _arr.GetAllAsync(kind)).FirstOrDefault(entry => entry.Id == item.Id);

                return now is not null && TitleFolderState.Same(now.Path, folder)
                    ? null
                    : new Refusal($"{item.Source} didn't take the new folder: {exception.Message}", Changed: false);
            }
            catch (Exception again) when (IsConnectionProblem(again))
            {
                return new Refusal($"{item.Source} stopped answering: {exception.Message}", Changed: true);
            }
        }
    }

    /// <summary>Null when the app, having looked at the disk, has every file at the new folder.</summary>
    private async Task<string?> ConfirmAsync(LostTitle title, ArrItem item)
    {
        try
        {
            if (!await _arr.RescanAndWaitAsync(title.Kind, item))
            {
                return $"{title.Source} didn't finish looking at the new folder. Check there that it shows all {title.Files.Count} file(s).";
            }

            return await MissingFromAppAsync(title.Kind, item, title.Files);
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            return $"{title.Source} couldn't be asked: {exception.Message}";
        }
    }

    private async Task<string?> MissingFromAppAsync(string kind, ArrItem item, IReadOnlyList<LostFile> files)
    {
        var now = (await _arr.GetAllAsync(kind)).FirstOrDefault(entry => entry.Id == item.Id);

        if (now is null || !TitleFolderState.Same(now.Path, item.Path))
        {
            return $"{item.Source} doesn't point at {item.Path}.";
        }

        var has = (await _arr.GetRecordedFilesAsync(kind, now)).Select(file => Relative(file.RelativePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = files.Where(file => !has.Contains(file.RelativePath) || SizeOf(Path.Combine(item.Path, file.RelativePath)) != file.SizeBytes).ToList();

        return missing.Count == 0
            ? null
            : $"{item.Source} is missing {missing.Count} of {files.Count} file(s): {Few(missing.Select(file => Path.GetFileName(file.RelativePath)).ToList())}.";
    }

    private async Task<LostTitleOutcome> FailAsync(LostTitle title, string message)
    {
        await _history.AddRecordAsync(
            new HistoryRecord
            {
                ActionType = HistoryActionType.LostTitleFixed,
                FileName = title.Title,
                LibraryPath = title.NewFolder ?? string.Empty,
                Success = false,
                Message = message
            });

        return new LostTitleOutcome(title.Title, false, message);
    }

    /// <summary>
    /// Takes away the library names a repair made, and the folders left
    /// empty by that. Only a name that is still another name for its
    /// download goes, so the file itself always stays.
    /// </summary>
    private async Task<int> UnlinkAsync(IReadOnlyList<LostFile> files, string folder)
    {
        var left = 0;

        foreach (var file in files)
        {
            var target = Path.Combine(folder, file.RelativePath);

            if (!File.Exists(target))
            {
                continue;
            }

            try
            {
                if (!await _hardlinks.AreHardlinkedAsync(file.DownloadPath, target))
                {
                    left++;
                    continue;
                }

                File.Delete(target);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"Couldn't take away '{target}'.", exception);
                left++;
            }
        }

        try
        {
            if (Directory.Exists(folder))
            {
                foreach (var inner in Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories).OrderByDescending(path => path.Length).Append(folder).ToList())
                {
                    if (TitleFolderState.IsEmptyLibrary(inner))
                    {
                        Directory.Delete(inner);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"Couldn't take away the empty folder '{folder}'.", exception);
        }

        return left;
    }

    // ------------------------------------------------- the emptied library

    public async Task<IReadOnlyList<LostTitleOutcome>> FinishEmptiedAsync(Func<EmptiedLibrary, bool>? which = null)
    {
        await _gate.WaitAsync();

        try
        {
            var outcomes = await FinishAsync(which ?? (_ => true));

            await FindAndKeepAsync();

            return outcomes;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Repairs in History that weren't undone since.</summary>
    private static List<HistoryRecord> StandingRepairs(IReadOnlyList<HistoryRecord> history)
    {
        var undone = history.Where(record => record is { Success: true, UndoOf: not null }).Select(record => record.UndoOf!.Value).ToHashSet();

        return history.Where(record => record is { ActionType: HistoryActionType.LostTitleFixed, LostTitle: not null } && !undone.Contains(record.Id)).ToList();
    }

    public Task<IReadOnlyList<EmptiedLibrary>> FindEmptiedAsync() =>
        EmptiedAsync();

    /// <summary>
    /// The folders Jellyfin reads that are empty or gone while it still lists
    /// titles in them, whoever emptied them. The order matters: Sonarr and
    /// Radarr skip a title whose library folder is empty or gone, so while
    /// one with files on record still points there, anything put in the
    /// folder makes them mark its files missing and download them again.
    /// </summary>
    private async Task<IReadOnlyList<EmptiedLibrary>> EmptiedAsync()
    {
        var settings = await _settings.GetSettingsAsync();

        if (string.IsNullOrWhiteSpace(settings.JellyfinUrl) || string.IsNullOrWhiteSpace(settings.JellyfinApiKey))
        {
            return [];
        }

        var repairs = StandingRepairs(await _history.GetHistoryAsync());
        var found = new List<(string Folder, JellyfinLibrary Library, bool Missing)>();
        var here = new List<string>();
        var listed = new List<(string Name, string Path, bool IsTitle)>();
        var pointing = new List<(string Kind, ArrItem Item)>();

        bool FromRepair(string folder) =>
            repairs.Any(record => TitleFolderState.Same(record.LostTitle!.OldLibrary, folder));

        try
        {
            foreach (var library in await _jellyfin.GetLibrariesAsync())
            {
                // A network address may need a sign-in only Jellyfin has.
                foreach (var folder in library.Folders.Where(folder => !folder.StartsWith(@"\\", StringComparison.Ordinal) && !folder.StartsWith("//", StringComparison.Ordinal)).Select(Clean))
                {
                    if (Directory.Exists(folder))
                    {
                        here.Add(folder);
                    }

                    // On a drive that is off nothing can be told.
                    if (!found.Any(entry => TitleFolderState.Same(entry.Folder, folder)) && IsConnected(folder) && (TitleFolderState.IsEmptyLibrary(folder) || !Path.Exists(folder)))
                    {
                        found.Add((folder, library, !Path.Exists(folder)));
                    }
                }
            }

            // None of its folders are here: it runs elsewhere, with its own names for them.
            if (found.Count == 0 || here.Count == 0)
            {
                return [];
            }

            listed.AddRange((await _jellyfin.GetFileItemsAsync("Series")).Select(show => (show.Name, show.Path, true)));
            listed.AddRange((await _jellyfin.GetLibraryItemsAsync()).Select(item => (item.Name, item.Path, item.Type == "Movie")));

            foreach (var kind in Kinds.Append(StorageKinds.Music))
            {
                pointing.AddRange((await _arr.GetAllAsync(kind)).Select(item => (kind, item)));
            }
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            return
                found
                    .Where(entry => FromRepair(entry.Folder) || listed.Any(item => PathContainment.IsPathUnderRoot(item.Path, entry.Folder)))
                    .Select(entry => new EmptiedLibrary(entry.Folder, $"Sonarr, Radarr, Lidarr or Jellyfin couldn't be asked: {exception.Message}") { Library = entry.Library.Name, Missing = entry.Missing })
                    .ToList();
        }

        var result = new List<EmptiedLibrary>();

        // What still plays, for telling whether a title is only listed in a dead folder.
        var alive =
            new Lazy<HashSet<string>>(() =>
                listed
                    .Where(item => item.IsTitle && !found.Any(entry => PathContainment.IsPathUnderRoot(item.Path, entry.Folder)) && Path.Exists(item.Path))
                    .Select(item => item.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase));

        foreach (var (folder, library, missing) in found)
        {
            var inside = listed.Where(item => PathContainment.IsPathUnderRoot(item.Path, folder)).ToList();
            var fromRepair = FromRepair(folder);

            if (inside.Count == 0 && !fromRepair)
            {
                // Empty with nothing listed in it is how a new library starts.
                continue;
            }

            var there = pointing.Where(entry => PathContainment.IsPathUnderRoot(Clean(entry.Item.Path), folder)).ToList();

            // How many files Lidarr has isn't known here, so any artist counts.
            var holding = there.Where(entry => entry.Item.Monitored && (entry.Item.FilesOnRecord > 0 || entry.Kind == StorageKinds.Music)).ToList();
            string? waiting = null;
            string? note = null;

            if (IsLink(folder))
            {
                waiting = "It's a link or a mounted drive, so what belongs there may only be off.";
            }
            else if (missing && !WasDeleted(folder, here))
            {
                waiting = "Nothing else on that drive shows it's the right one, so it may be off with another disk under its letter. If the folder is gone for good, take it out of the library in Jellyfin.";
            }
            else if (holding.Count > 0)
            {
                waiting =
                    $"{Apps(holding)} still points {holding.Count} title(s) there and would download them again: {Few(holding.Select(entry => entry.Item.Title).ToList())}. " +
                    "Fix them under Lost titles first, or stop monitoring them if they're gone for good.";
            }
            else
            {
                if (there.Count > 0)
                {
                    note = $"{Apps(there)} points {there.Count} title(s) there that are unmonitored or have no files, so nothing is downloaded again for them.";
                }

                // One that wasn't confirmed at the time may be fine by now.
                foreach (var record in repairs.Where(record => !record.Success && TitleFolderState.Same(record.LostTitle!.OldLibrary, folder)))
                {
                    var repair = record.LostTitle!;
                    var item = pointing.FirstOrDefault(entry => entry.Kind == repair.Kind && entry.Item.Id == repair.ItemId).Item;

                    // Gone from the app or moved on since: nothing left to wait for.
                    if (item is null || !TitleFolderState.Same(item.Path, repair.NewFolder))
                    {
                        continue;
                    }

                    try
                    {
                        waiting ??= await MissingFromAppAsync(repair.Kind, item, repair.Files);
                    }
                    catch (Exception exception) when (IsConnectionProblem(exception))
                    {
                        waiting ??= $"{repair.Source} couldn't be asked: {exception.Message}";
                    }
                }
            }

            result.Add(
                new EmptiedLibrary(folder, waiting)
                {
                    Library = library.Name,
                    Missing = missing,
                    WholeLibrary = library.Folders.All(path => !Directory.Exists(path)),
                    Listed =
                        inside
                            .Select(item => TitleFolderState.Same(item.Path, folder) ? item.Name : Path.GetRelativePath(folder, Clean(item.Path)).Split(Path.DirectorySeparatorChar)[0])
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .Order(StringComparer.OrdinalIgnoreCase)
                            .ToList(),
                    OnlyHere =
                        inside
                            .Where(item => item.IsTitle && !alive.Value.Contains(item.Name))
                            .Select(item => item.Name)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .Order(StringComparer.OrdinalIgnoreCase)
                            .ToList(),
                    Note = note,
                    ByItself = fromRepair && !missing && waiting is null && there.Count == 0
                });
        }

        return result;
    }

    private static string Apps(IEnumerable<(string Kind, ArrItem Item)> entries) =>
        string.Join(" and ", entries.Select(entry => entry.Item.Source).Distinct().Order());

    /// <summary>A link or a mount point: its files are on another drive, which may be off.</summary>
    private static bool IsLink(string folder)
    {
        try
        {
            return File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Whether a library folder that isn't there was deleted, rather than on
    /// a disk that is off while another has its letter: something that was
    /// next to it is still there.
    /// </summary>
    /// <param name="known">Other library folders that are there.</param>
    private bool WasDeleted(string folder, IEnumerable<string> known)
    {
        if (Path.Exists(folder) || IsLink(folder) || !IsConnected(folder) || Path.GetDirectoryName(folder) is not { } above || !TitleFolderState.IsReadable(above))
        {
            return false;
        }

        return known.Any(other => Directory.Exists(other) && string.Equals(DriveOf(other), DriveOf(folder), StringComparison.OrdinalIgnoreCase)) ||
               (!TitleFolderState.Same(above, Path.GetPathRoot(above) ?? above) && !TitleFolderState.IsEmptyLibrary(above));
    }

    private async Task<List<LostTitleOutcome>> FinishAsync(Func<EmptiedLibrary, bool> which)
    {
        var outcomes = new List<(EmptiedLibrary Library, bool Done, string Message)>();

        foreach (var library in (await EmptiedAsync()).Where(library => library.Waiting is null).Where(which))
        {
            var made = false;

            try
            {
                if (library.Missing)
                {
                    Directory.CreateDirectory(library.Path);
                    made = true;
                }

                using (new FileStream(Path.Combine(library.Path, KeepFileName), FileMode.CreateNew))
                {
                }

                outcomes.Add((library, true, $"{(made ? $"Made {library.Path} again with {KeepFileName} in it" : $"Put {KeepFileName} in {library.Path}")}, so Jellyfin no longer skips it."));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (made && TitleFolderState.IsEmptyLibrary(library.Path))
                {
                    Directory.Delete(library.Path);
                }

                outcomes.Add((library, false, $"Couldn't put {KeepFileName} in {library.Path}: {exception.Message}"));
            }
        }

        var scan = string.Empty;

        if (outcomes.Any(outcome => outcome.Done))
        {
            try
            {
                await _jellyfin.ScanLibrariesAsync();
                scan = " Jellyfin is scanning, which clears what it still listed there.";
            }
            catch (Exception exception) when (IsConnectionProblem(exception))
            {
                scan = $" Jellyfin couldn't be asked to scan ({exception.Message}); its next scan clears what it still lists there.";
            }
        }

        var results = new List<LostTitleOutcome>();

        foreach (var (library, done, text) in outcomes)
        {
            var message = done ? text + scan : text;

            await _history.AddRecordAsync(
                new HistoryRecord
                {
                    ActionType = HistoryActionType.EmptyLibraryKept,
                    FileName = KeepFileName,
                    LibraryPath = library.Path,
                    Success = done,
                    Message = message
                });

            results.Add(new LostTitleOutcome(library.Path, done, message));
        }

        return results;
    }

    // ---------------------------------------------------------------- undo

    /// <summary>Whether History offers an undo for this record.</summary>
    public static bool CanUndo(HistoryRecord record, IReadOnlyList<HistoryRecord> history) =>
        StandingRepairs(history).Any(repair => repair.Id == record.Id);

    public async Task<LostTitleOutcome> UndoAsync(Guid recordId)
    {
        await _gate.WaitAsync();

        try
        {
            var history = await _history.GetHistoryAsync();

            if (StandingRepairs(history).FirstOrDefault(record => record.Id == recordId)?.LostTitle is not { } repair)
            {
                return new LostTitleOutcome(string.Empty, false, "It was undone already, or isn't in History any more.");
            }

            var outcome = await UndoAsync(recordId, repair, history);

            if (outcome.Succeeded)
            {
                await FindAndKeepAsync();
            }

            return outcome;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<LostTitleOutcome> UndoAsync(Guid recordId, LostTitleRepair repair, IReadOnlyList<HistoryRecord> history)
    {
        LostTitleOutcome Refused(string why) => new(repair.Title, false, $"{why} Nothing was changed.");

        ArrItem? item;

        try
        {
            item = (await _arr.GetAllAsync(repair.Kind)).FirstOrDefault(entry => entry.Id == repair.ItemId);
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            return Refused($"{repair.Source} couldn't be asked: {exception.Message}");
        }

        if (item is null || !TitleFolderState.Same(item.Path, repair.NewFolder))
        {
            return Refused(item is null ? $"{repair.Source} no longer has it." : $"{repair.Source} points at {item.Path} now, not at the folder this fix made.");
        }

        if (!IsConnected(repair.NewFolder) || !IsConnected(repair.OldLibrary))
        {
            return Refused("One of its drives is off.");
        }

        var ours = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in repair.Files)
        {
            var target = Path.GetFullPath(Path.Combine(repair.NewFolder, file.RelativePath));

            ours.Add(target);

            if (File.Exists(target) && !await _hardlinks.AreHardlinkedAsync(file.DownloadPath, target))
            {
                return Refused($"{file.RelativePath} is no longer the same file as its download, so the library's may be the only copy.");
            }
        }

        var keep = Path.Combine(repair.OldLibrary, KeepFileName);
        bool keepIsOurs;

        try
        {
            if (Directory.Exists(repair.NewFolder) &&
                Directory.EnumerateFiles(repair.NewFolder, "*", SearchOption.AllDirectories)
                    .FirstOrDefault(path => !ours.Contains(Path.GetFullPath(path)) && FileScannerService.FileTypeOf(Path.GetExtension(path)) == FileType.Video) is { } added)
            {
                return Refused($"{Path.GetFileName(added)} was added to the folder since, and {repair.Source} would lose track of it.");
            }

            keepIsOurs =
                File.Exists(keep) && new FileInfo(keep).Length == 0 &&
                history.Any(record => record is { ActionType: HistoryActionType.EmptyLibraryKept, Success: true } && TitleFolderState.Same(record.LibraryPath, repair.OldLibrary));

            // Sonarr and Radarr leave a title alone only while its library
            // folder is empty. With anything in it they'd mark every file
            // missing, and download the monitored ones again.
            if (Directory.Exists(repair.OldLibrary) &&
                Directory.EnumerateFileSystemEntries(repair.OldLibrary).Any(path => !(keepIsOurs && TitleFolderState.Same(path, keep))))
            {
                return Refused($"{repair.OldLibrary} has other things in it now, so {repair.Source} would mark every file missing there and could download them all again.");
            }

            if (keepIsOurs)
            {
                File.Delete(keep);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Refused(exception.Message);
        }

        var refusal = await PointAtAsync(repair.Kind, item, repair.OldFolder, repair.OldLibrary);

        if (refusal is { Changed: false })
        {
            if (keepIsOurs)
            {
                try
                {
                    File.WriteAllBytes(keep, []);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    AppLog.Warn($"Couldn't put '{keep}' back.", exception);
                }
            }

            return Refused(refusal.Problem);
        }

        if (refusal is not null)
        {
            return new LostTitleOutcome(repair.Title, false, $"{refusal.Problem} Its library files were left where they are. Try again once it answers.");
        }

        var left = await UnlinkAsync(repair.Files, repair.NewFolder);

        await TellJellyfinAsync([repair.NewFolder]);

        var message =
            $"{repair.Source} points {repair.Title} at {repair.OldFolder} again, and its files were taken out of {repair.NewFolder}. The downloads weren't touched." +
            (left > 0 ? $" {left} file(s) couldn't be taken out." : string.Empty) +
            (keepIsOurs ? $" {KeepFileName} was taken out of {repair.OldLibrary}." : string.Empty);

        await _history.AddRecordAsync(
            new HistoryRecord
            {
                ActionType = HistoryActionType.LostTitleUndone,
                FileName = repair.Title,
                LibraryPath = repair.NewFolder,
                Success = true,
                Message = message,
                LostTitle = repair,
                UndoOf = recordId
            });

        return new LostTitleOutcome(repair.Title, true, message);
    }

    // -------------------------------------------------------------- helpers

    private async Task TellJellyfinAsync(IReadOnlyList<string> folders)
    {
        var settings = await _settings.GetSettingsAsync();

        if (string.IsNullOrWhiteSpace(settings.JellyfinUrl) || string.IsNullOrWhiteSpace(settings.JellyfinApiKey))
        {
            return;
        }

        try
        {
            await _jellyfin.FoldersChangedAsync(folders);
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            AppLog.Warn("Couldn't tell Jellyfin about a lost title's folder; its next scan finds it.", exception);
        }
    }

    private static bool IsConnectionProblem(Exception exception) =>
        exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException;

    private static string AppOf(string kind) =>
        kind == StorageKinds.Tv ? "Sonarr" : "Radarr";

    private static string LibraryOf(DriveProfile profile, string kind) =>
        kind == StorageKinds.Tv ? profile.TvLibraryPath : profile.MovieLibraryPath;

    /// <summary>The library folder a title's folder is in: the closest one known, else the folder above it.</summary>
    private static string LibraryFolderOf(string path, IEnumerable<string> libraries) =>
        libraries
            .Where(library => PathContainment.IsPathUnderRoot(Clean(path), library) && !TitleFolderState.Same(path, library))
            .MaxBy(library => library.Length)
        ?? Path.GetDirectoryName(Clean(path)) ?? Clean(path);

    private static string Clean(string path) =>
        Path.TrimEndingDirectorySeparator(path.Trim().Replace('/', Path.DirectorySeparatorChar));

    private static string Relative(string path) =>
        path.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);

    private static string Few(IReadOnlyList<string> names) =>
        string.Join(", ", names.Take(5)) + (names.Count > 5 ? $" and {names.Count - 5} more" : string.Empty);

    private static long SizeOf(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : -1;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }
}
