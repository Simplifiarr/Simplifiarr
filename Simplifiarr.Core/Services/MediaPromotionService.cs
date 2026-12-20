using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Finds downloaded books, audiobooks, music and comics that aren't in their
/// library yet. One implementation for every type; what differs between
/// types lives in its <see cref="MediaTypeDefinition"/>.
/// </summary>
public interface IMediaPromotionService
{
    /// <summary>
    /// Looks again, for one drive or (when <paramref name="driveName"/> is
    /// blank) every enabled drive, and remembers what it found.
    /// </summary>
    Task<List<MediaPromotionCandidate>> ScanAsync(
        MediaType mediaType,
        string? driveName = null);

    /// <summary>
    /// What the last scan found for a drive. Does not touch the disk.
    /// </summary>
    IReadOnlyList<MediaPromotionCandidate> GetCandidates(
        MediaType mediaType,
        string driveName);

    DateTime? GetLastScanUtc(
        MediaType mediaType,
        string driveName);

    /// <summary>
    /// Forgets a candidate, after it has been promoted or ignored.
    /// </summary>
    void RemoveCandidate(
        MediaType mediaType,
        string sourcePath);
}

public class MediaPromotionService
    : IMediaPromotionService
{
    private readonly ISettingsService _settingsService;
    private readonly IFileInventoryService _fileInventory;
    private readonly IMediaCatalogService _catalogService;
    private readonly IMediaCatalogPopulationService _catalogPopulationService;
    private readonly IIgnoredItemsService _ignoredItemsService;
    private readonly ITorrentClient? _torrentClient;

    private readonly Dictionary<MediaType, DriveCandidateCache<MediaPromotionCandidate>> _caches;

    // Reading tags means opening the file. A download that hasn't changed
    // since the last scan has the same tags it had then, so they're
    // remembered, on disk too: a restart (every nightly update) doesn't
    // read every track again.
    private Dictionary<string, RememberedMetadata>? _metadataMemory;
    private bool _memoryChanged;
    private bool _memoryPruned;

    private readonly object _memorySync = new();

    private static string MemoryFile => AppPaths.DataFile("download-tags.json");

    private Dictionary<string, RememberedMetadata> Memory =>
        _metadataMemory ??=
            new Dictionary<string, RememberedMetadata>(
                JsonFileStore.Load<Dictionary<string, RememberedMetadata>>(MemoryFile) ?? [],
                StringComparer.OrdinalIgnoreCase);

    // Saves what was read since last time; files gone since are dropped once per run.
    private void SaveMemory()
    {
        lock (_memorySync)
        {
            if (!_memoryChanged || _metadataMemory is null)
            {
                return;
            }

            if (!_memoryPruned)
            {
                foreach (var key in _metadataMemory.Keys.Where(key => !File.Exists(key[(key.IndexOf('|') + 1)..])).ToList())
                {
                    _metadataMemory.Remove(key);
                }

                _memoryPruned = true;
            }

            try
            {
                JsonFileStore.Save(MemoryFile, _metadataMemory);
                _memoryChanged = false;
            }
            catch (IOException exception)
            {
                AppLog.Warn("Couldn't save the remembered download tags; they'll be read again next time.", exception);
            }
        }
    }

    public MediaPromotionService(
        ISettingsService settingsService,
        IFileInventoryService fileInventory,
        IMediaCatalogService catalogService,
        IMediaCatalogPopulationService catalogPopulationService,
        IIgnoredItemsService ignoredItemsService,
        ITorrentClient? torrentClient = null)
    {
        _settingsService = settingsService;
        _fileInventory = fileInventory;
        _catalogService = catalogService;
        _catalogPopulationService = catalogPopulationService;
        _ignoredItemsService = ignoredItemsService;
        _torrentClient = torrentClient;

        _caches =
            MediaTypeDefinitions.All.ToDictionary(
                definition => definition.MediaType,
                definition =>
                    new DriveCandidateCache<MediaPromotionCandidate>(
                        definition.CacheFileName,
                        candidate => candidate.SourcePath,
                        candidate =>
                            !string.IsNullOrWhiteSpace(candidate.SourcePath) &&
                            File.Exists(candidate.SourcePath)));
    }

    public IReadOnlyList<MediaPromotionCandidate> GetCandidates(
        MediaType mediaType,
        string driveName) =>
        _caches[mediaType].GetCandidates(driveName);

    public DateTime? GetLastScanUtc(
        MediaType mediaType,
        string driveName) =>
        _caches[mediaType].GetLastScanUtc(driveName);

    public void RemoveCandidate(
        MediaType mediaType,
        string sourcePath) =>
        _caches[mediaType].RemoveCandidate(sourcePath);

    public async Task<List<MediaPromotionCandidate>> ScanAsync(
        MediaType mediaType,
        string? driveName = null)
    {
        var definition = MediaTypeDefinitions.Get(mediaType);

        var settings =
            await _settingsService.GetSettingsAsync();

        var profiles =
            settings.ProfilesFor(driveName);

        if (definition.UsesCatalog)
        {
            await RefreshLibrariesInCatalogAsync(definition, profiles);
        }

        var results =
            new List<MediaPromotionCandidate>();

        var downloadPaths =
            profiles
                .Select(definition.GetDownloadPath)
                .Where(path =>
                    !string.IsNullOrWhiteSpace(path) &&
                    Directory.Exists(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        var processedPaths =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Torrents still downloading are left for the *arr app that grabbed
        // them; they're offered once they finish.
        var unfinished =
            _torrentClient is null
                ? UnfinishedDownloads.None
                : await UnfinishedDownloads.FromAsync(await _torrentClient.TryGetTorrentsAsync(), _torrentClient);

        foreach (var downloadPath in downloadPaths)
        {
            var files =
                await _fileInventory.GetInventoryAsync(
                    downloadPath,
                    forceRefresh: true);

            foreach (var file in files.Where(file =>
                         file.FileType == definition.FileType &&
                         !unfinished.Contains(file.FullPath)))
            {
                var candidate =
                    TryCreateCandidate(
                        definition,
                        file,
                        profiles,
                        processedPaths);

                if (candidate is not null)
                {
                    results.Add(candidate);
                }
            }
        }

        if (definition is MusicDefinition)
        {
            results = KeepAlbumsTogether(results, profiles);
        }

        var sortedResults =
            results
                .OrderBy(candidate => candidate.Title)
                .ToList();

        foreach (var profile in profiles)
        {
            _caches[mediaType].SetCandidates(
                profile.Name,
                sortedResults
                    .Where(candidate =>
                        string.Equals(
                            candidate.DriveProfileName,
                            profile.Name,
                            StringComparison.OrdinalIgnoreCase))
                    .ToList());
        }

        SaveMemory();

        return sortedResults;
    }

    /// <summary>
    /// Brings the catalog up to date with what is in each library folder
    /// right now, so "is this already in the library?" is answered against
    /// the present, not the last scan.
    /// </summary>
    private async Task RefreshLibrariesInCatalogAsync(
        MediaTypeDefinition definition,
        List<DriveProfile> profiles)
    {
        foreach (var profile in profiles)
        {
            var libraryPath = definition.GetLibraryPath(profile);

            if (string.IsNullOrWhiteSpace(libraryPath) ||
                !Directory.Exists(libraryPath))
            {
                continue;
            }

            var files =
                await _fileInventory.GetInventoryAsync(
                    libraryPath,
                    forceRefresh: true);

            var libraryFiles =
                files
                    .Where(file => file.FileType == definition.FileType)
                    .ToList();

            await _catalogPopulationService.PopulateAsync(
                libraryFiles,
                definition.CatalogTypeOverride);

            _catalogService.RemoveAssetsUnderPathExcept(
                libraryPath,
                libraryFiles.Select(file => file.FullPath).ToList());
        }
    }

    private MediaPromotionCandidate? TryCreateCandidate(
        MediaTypeDefinition definition,
        FileRecord file,
        List<DriveProfile> profiles,
        HashSet<string> processedPaths)
    {
        if (!File.Exists(file.FullPath) ||
            !processedPaths.Add(file.FullPath))
        {
            return null;
        }

        if (_ignoredItemsService.IsIgnored(file.FullPath))
        {
            return null;
        }

        var profile =
            profiles.FirstOrDefault(profile =>
                PathContainment.IsPathUnderRoot(
                    file.FullPath,
                    definition.GetDownloadPath(profile)));

        if (profile is null)
        {
            return null;
        }

        var libraryPath = definition.GetLibraryPath(profile);

        if (string.IsNullOrWhiteSpace(libraryPath))
        {
            return null;
        }

        // Seed-only downloads are kept purely for seeding and never belong
        // in a library.
        if (!string.IsNullOrWhiteSpace(profile.SeedOnlyPath) &&
            PathContainment.IsPathUnderRoot(file.FullPath, profile.SeedOnlyPath))
        {
            return null;
        }

        var metadata = ReadMetadata(definition, file);

        // Music keeps the folders it came in, below the downloads folder.
        if (definition is MusicDefinition)
        {
            var downloads = definition.GetDownloadPath(profile);

            metadata.SourceFolder = FolderBelow(downloads, file.FullPath);

            // Already linked into this library, wherever tidying moved it.
            if (MoviePromotionCandidateService.FindLibraryLink(file.FullPath, [libraryPath], [downloads]) is not null)
            {
                return null;
            }
        }

        // A plain video keeps the folder it came in, below the downloads folder.
        if (definition is VideoDefinition)
        {
            var downloads = definition.GetDownloadPath(profile);

            metadata.Album = FolderBelow(downloads, file.FullPath);

            // Already hardlinked into this library, whatever it's called there.
            if (MoviePromotionCandidateService.FindLibraryLink(file.FullPath, [libraryPath], [downloads]) is not null)
            {
                return null;
            }
        }

        var format =
            Path.GetExtension(file.FullPath)
                .TrimStart('.');

        var existingAsset =
            definition.FindInCatalog(_catalogService, metadata, format);

        if (existingAsset is not null &&
            File.Exists(existingAsset.CanonicalPath))
        {
            return null;
        }

        var target =
            definition.ResolveTarget(
                metadata,
                format,
                libraryPath,
                Path.GetFileName(file.FullPath),
                profile.PreserveOriginalFileName);

        if (string.IsNullOrWhiteSpace(target.TargetFilePath))
        {
            return null;
        }

        // Where this would go is already occupied, so the library has it -
        // even if the catalog match above missed. That happens with files
        // that have no tags: the download is "Author - Title.epub" but the
        // library copy is just "Title.epub", so the two read as different
        // authors. Offering it again would only fail with "a file already
        // exists" when promoted.
        if (target.FileExists)
        {
            return null;
        }

        // Linking needs a drive that can hold hardlinks (not exFAT or FAT32).
        var noLinks = Utilities.NativeHardlinks.WhyNoHardlinks(target.TargetFilePath);
        var canLink = noLinks is null;
        var reason = noLinks is null ? definition.DescribeNewItem(metadata) : $"{noLinks}, so it can't be linked into the library there.";

        return new MediaPromotionCandidate
        {
            MediaType = definition.MediaType,
            SourcePath = file.FullPath,
            Title = metadata.Title,
            Author = metadata.Author,
            Narrator = metadata.Narrator,
            Album = metadata.Album,
            AlbumArtist = metadata.AlbumArtist,
            TrackNumber = metadata.TrackNumber,
            Year = metadata.Year,
            Format = format,
            DiscoveredUtc = DateTime.UtcNow,
            DriveProfileName = SimplifiarrSettings.DriveOf(profile),
            Plan = new PromotionPlan
            {
                SourcePath = file.FullPath,
                TargetDirectory = target.TargetDirectory,
                TargetFilePath = target.TargetFilePath,
                CanPromote = canLink,
                Reason = reason
            },
            CanPromote = canLink,
            Reason = reason
        };
    }

    /// <summary>
    /// Gives each album one folder in the library. A loose file is placed by
    /// its own artist, and some downloaders make a folder per track artist,
    /// so a compilation would land in a folder for each artist on it.
    /// </summary>
    private static List<MediaPromotionCandidate> KeepAlbumsTogether(List<MediaPromotionCandidate> candidates, List<DriveProfile> profiles)
    {
        if (candidates.Count == 0)
        {
            return candidates;
        }

        var tags = MusicTagCache.Read(
            AppPaths.DataFile("download-music-tags.json"),
            candidates.Select(candidate => new FileInfo(candidate.SourcePath)).Where(file => file.Exists).ToList());

        var kept = candidates.ToList();

        foreach (var library in candidates.GroupBy(candidate => candidate.DriveProfileName, StringComparer.OrdinalIgnoreCase))
        {
            if (profiles.FirstOrDefault(profile => SimplifiarrSettings.DriveOf(profile) == library.Key) is not { MusicLibraryPath: { Length: > 0 } root } profile)
            {
                continue;
            }

            // As they'd lie in the library.
            var byTarget = new Dictionary<string, MediaPromotionCandidate>(StringComparer.OrdinalIgnoreCase);
            var tracks = new List<MusicTrack>();
            var loose = new HashSet<MusicTrack>();

            foreach (var candidate in library)
            {
                var target = candidate.Plan!.TargetFilePath;

                if (!tags.TryGetValue(Path.GetFullPath(candidate.SourcePath), out var read) || read.Album is null || !byTarget.TryAdd(target, candidate))
                {
                    continue;
                }

                var track = new MusicTrack
                {
                    Path = target,
                    Folder = Path.GetDirectoryName(target)!,
                    Extension = Path.GetExtension(target),
                    LibraryRoot = root,
                    Tags = read
                };

                tracks.Add(track);

                if (FolderBelow(profile.MusicDownloadPath, candidate.SourcePath) is null)
                {
                    loose.Add(track);
                }
            }

            foreach (var (from, to) in MusicAnalyzer.AlbumsTogether(root, tracks, loose))
            {
                var candidate = byTarget[from];

                // The library has it there already.
                if (File.Exists(to))
                {
                    kept.Remove(candidate);
                    continue;
                }

                candidate.Plan!.TargetFilePath = to;
                candidate.Plan.TargetDirectory = Path.GetDirectoryName(to)!;
            }
        }

        return kept;
    }

    /// <summary>
    /// The folder a file is in below the downloads folder ("Artist\Album\CD 1"),
    /// or null when it sits straight in the downloads folder.
    /// </summary>
    public static string? FolderBelow(string downloads, string filePath)
    {
        var folder = Path.GetDirectoryName(filePath) ?? string.Empty;

        return PathContainment.IsPathUnderRoot(folder, downloads) && !string.Equals(folder.TrimEnd('\\', '/'), downloads.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
            ? Path.GetRelativePath(downloads, folder)
            : null;
    }

    private MediaFileMetadata ReadMetadata(
        MediaTypeDefinition definition,
        FileRecord file)
    {
        // Audiobooks and music can be the very same file read two ways, so
        // the type is part of what is remembered.
        var key = $"{definition.MediaType}|{file.FullPath}";

        lock (_memorySync)
        {
            if (Memory.TryGetValue(key, out var remembered) &&
                remembered.SizeBytes == file.SizeBytes &&
                remembered.LastModifiedUtc == file.LastModifiedUtc)
            {
                return remembered.Metadata;
            }
        }

        var metadata = definition.ReadMetadata(file.FullPath);

        lock (_memorySync)
        {
            Memory[key] =
                new RememberedMetadata(
                    file.SizeBytes,
                    file.LastModifiedUtc,
                    metadata);

            _memoryChanged = true;
        }

        return metadata;
    }

    private sealed record RememberedMetadata(
        long SizeBytes,
        DateTime LastModifiedUtc,
        MediaFileMetadata Metadata);
}
