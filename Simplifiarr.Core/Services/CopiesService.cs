using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

public sealed class CopiesService : ICopiesService
{
    private const string CacheFileName = "copies.json";
    private const string ApartFileName = "kept-apart.json";
    private const string DeferredFileName = "copies-deferred.json";
    private const string IgnoredVersionsFileName = "copies-ignored.json";

    private static readonly TimeSpan ModifiedTolerance = TimeSpan.FromSeconds(2);

    // Jellyfin's names for a movie's extras, as folders and as name endings.
    private static readonly HashSet<string> ExtraFolders =
        new(["extras", "extra", "featurettes", "behind the scenes", "deleted scenes", "interviews", "scenes", "samples", "sample",
             "shorts", "trailers", "clips", "other", "bonus", "bonus features"],
            StringComparer.OrdinalIgnoreCase);

    private static readonly Regex ExtraEnding =
        new(@"[-_. ](trailer|sample|scene|clip|interview|behindthescenes|deleted|deletedscene|featurette|short|other|extra)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // "CD1", "Part 2", "Disc 1": a movie split across files.
    private static readonly Regex PartNumber =
        new(@"(?:^|[ ._\-\[(])(?:cd|dis[ck]|part|pt)[ ._\-]?(\d{1,2})(?=$|[ ._\-\])])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TrailingYear =
        new(@"(19|20)\d\d$", RegexOptions.Compiled);

    // "1-03 Song" or "03 Song": a track's place on its album.
    private static readonly Regex TrackPlace =
        new(@"^(?:(\d{1,2})[-.])?(\d{1,3})(?=[ ._\-])", RegexOptions.Compiled);

    // "CD1", "Disc 2": one disc of an album, inside the album's folder.
    private static readonly Regex DiscFolder =
        new(@"^(?:cd|dis[ck])[ ._\-]?(\d{1,2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // "Show (2017)" as a folder name.
    private static readonly Regex FolderYear =
        new(@"[\(\[]((?:19|20)\d\d)[\)\]]\s*$", RegexOptions.Compiled);

    // A daily show's episode: "Show.2026.11.16.Guest.720p".
    private static readonly Regex AirDate =
        new(@"(?<![0-9])((?:19|20)\d\d)[ ._\-](0[1-9]|1[0-2])[ ._\-](0[1-9]|[12]\d|3[01])(?![0-9])", RegexOptions.Compiled);

    /// <summary>What a library folder holds, for telling an episode from a movie.</summary>
    public enum LibraryKind
    {
        Unknown,
        Movies,
        Tv
    }

    private readonly ISettingsService _settings;
    private readonly IFileInventoryService _inventory;
    private readonly ITorrentClient _client;
    private readonly IReleaseParser _parser;
    private readonly IDownloadCleanupService _downloads;
    private readonly IHardlinkConversionPlanner? _planner;
    private readonly IHardlinkRemediationService? _remediation;
    private readonly IQuarantineService? _quarantine;
    private readonly IHistoryService _history;
    private readonly IMediaCatalogService? _catalog;
    private readonly IDuplicateAssetAnalysisService? _duplicates;
    private readonly IIgnoredItemsService? _ignored;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _cachePath;
    private readonly string _apartPath;
    private readonly string _deferredPath;
    private readonly string _ignoredVersionsPath;

    private CopiesScanResult? _last;
    private List<KeptApart> _apart;
    private List<DeferredTitle> _deferred;
    private List<IgnoredVersions> _ignoredVersions;

    public CopiesService(
        ISettingsService settings,
        IFileInventoryService inventory,
        ITorrentClient client,
        IReleaseParser parser,
        IDownloadCleanupService downloads,
        IHistoryService history,
        IHardlinkConversionPlanner? planner = null,
        IHardlinkRemediationService? remediation = null,
        IQuarantineService? quarantine = null,
        IMediaCatalogService? catalog = null,
        IDuplicateAssetAnalysisService? duplicates = null,
        IIgnoredItemsService? ignored = null)
    {
        _settings = settings;
        _inventory = inventory;
        _client = client;
        _parser = parser;
        _downloads = downloads;
        _history = history;
        _planner = planner;
        _remediation = remediation;
        _quarantine = quarantine;
        _catalog = catalog;
        _duplicates = duplicates;
        _ignored = ignored;

        _cachePath = AppPaths.DataFile(CacheFileName);
        _last = JsonFileStore.Load<CopiesScanResult>(_cachePath);

        _apartPath = AppPaths.DataFile(ApartFileName);
        _apart = JsonFileStore.Load<List<KeptApart>>(_apartPath) ?? [];

        _deferredPath = AppPaths.DataFile(DeferredFileName);
        _deferred = JsonFileStore.Load<List<DeferredTitle>>(_deferredPath) ?? [];

        _ignoredVersionsPath = AppPaths.DataFile(IgnoredVersionsFileName);
        _ignoredVersions = JsonFileStore.Load<List<IgnoredVersions>>(_ignoredVersionsPath) ?? [];
    }

    /// <summary>Smaller videos are extras and samples, never a version of a title.</summary>
    public long VersionMinimumBytes { get; set; } = 100L * 1024 * 1024;

    /// <summary>How old a folder's saved listing may be before it is read again.</summary>
    public TimeSpan ListingMaxAge { get; set; } = TimeSpan.FromMinutes(30);

    public CopiesScanResult? Last => _last;

    // ---------------------------------------------------------------- scan

    private sealed record Root(string Path, bool IsLibrary, string DriveName, LibraryKind Kind = LibraryKind.Unknown, bool SeedOnly = false);

    private sealed class Seen
    {
        public required FileRecord File { get; init; }

        public required Root Root { get; init; }
    }

    public async Task<CopiesScanResult> ScanAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);

        try
        {
            var result = await BuildAsync(cancellationToken);

            EndWaiting(result);
            LeaveOutIgnored(result);

            _last = result;
            Save();

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<CopiesScanResult> BuildAsync(CancellationToken cancellationToken)
    {
        var settings = await _settings.GetSettingsAsync();
        var profiles = settings.ScanProfiles().Where(profile => profile.Enabled).ToList();
        var torrents = await _client.TryGetTorrentsAsync();
        var lookup = new TorrentLookup(torrents ?? []);

        var result =
            new CopiesScanResult
            {
                ScannedUtc = DateTime.UtcNow,
                ClientReachable = torrents is not null,
                ClientName = _client.Name
            };

        // Every drive's, turned off or not: torrents still seed from there.
        var seedOnly =
            settings.ScanProfiles()
                .Select(profile => profile.SeedOnlyPath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim())))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        var roots = Roots(profiles, torrents ?? [], seedOnly);

        // A torrent's folder is the one just inside wherever torrents are saved.
        var containers =
            profiles
                .SelectMany(profile => profile.AllDownloadPaths())
                .Concat(seedOnly)
                .Concat((torrents ?? []).Select(torrent => torrent.SavePath))
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => Path.TrimEndingDirectorySeparator(path.Trim()))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        var files = await ReadAsync(roots, cancellationToken);
        var library = files.Where(seen => seen.Root.IsLibrary).ToList();
        var downloads = files.Where(seen => !seen.Root.IsLibrary).ToList();

        // ---- one CopyFile per file on disk, hardlinked names together
        var media =
            files
                .Where(seen => seen.File.SizeBytes > 0 && IsMedia(seen.File))
                .ToList();

        var physical = new List<CopyFile>();
        var byName = new Dictionary<string, CopyFile>(StringComparer.OrdinalIgnoreCase);
        var linkCounts = new Dictionary<CopyFile, int>();
        var types = new Dictionary<CopyFile, FileType>();
        var kinds = new Dictionary<CopyFile, LibraryKind>();

        foreach (var bucket in media.GroupBy(seen => seen.File.SizeBytes))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var entries = bucket.ToList();

            // Two names can only be one file when they are the same size, so
            // a size nothing else has needs no question to Windows.
            List<List<Seen>> groups =
                entries.Count == 1
                    ? [[entries[0]]]
                    : entries
                        .GroupBy(seen => NativeHardlinks.GetIdentity(seen.File.FullPath) is { } identity
                            ? $"{identity.VolumeSerialNumber}:{identity.FileIndex}"
                            : seen.File.FullPath, StringComparer.OrdinalIgnoreCase)
                        .Select(group => group.ToList())
                        .ToList();

            foreach (var names in groups)
            {
                // What is kept only for seeding is never matched to the
                // library. A library file's own name there still counts, so
                // the library file is known to be seeding.
                var group =
                    names.Any(seen => seen.Root.IsLibrary)
                        ? names
                        : names.Where(seen => !seen.Root.SeedOnly).ToList();

                if (group.Count == 0)
                {
                    continue;
                }

                var first = group[0];

                var file =
                    new CopyFile
                    {
                        SizeBytes = first.File.SizeBytes,
                        ModifiedUtc = first.File.LastModifiedUtc,
                        LibraryNames = group.Where(seen => seen.Root.IsLibrary).Select(seen => seen.File.FullPath).ToList(),
                        DownloadNames = group.Where(seen => !seen.Root.IsLibrary).Select(seen => seen.File.FullPath).ToList(),
                        DriveName = (group.FirstOrDefault(seen => seen.Root.IsLibrary) ?? first).Root.DriveName,
                        Quality = Quality(first.File.FileName)
                    };

                file.Torrent = file.Names.Select(lookup.Find).FirstOrDefault(name => name is not null) ?? string.Empty;
                file.SeedingUnknown = torrents is null && (file.InDownloads || group.Count > 1);

                physical.Add(file);
                types[file] = first.File.FileType;
                kinds[file] = (group.FirstOrDefault(seen => seen.Root.IsLibrary) ?? first).Root.Kind;

                foreach (var seen in group)
                {
                    byName[seen.File.FullPath] = file;
                }

                if (entries.Count > 1 && NativeHardlinks.GetIdentity(first.File.FullPath) is { } known)
                {
                    linkCounts[file] = known.LinkCount;
                }
            }
        }

        // ---- downloads with the same bytes as a library file
        var fingerprints = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        async Task<string?> Fingerprint(string path)
        {
            if (!fingerprints.TryGetValue(path, out var value))
            {
                value = await FingerprintAsync(path, 3, cancellationToken);
                fingerprints[path] = value;
            }

            return value;
        }

        // Download names that can go because the library has them: the
        // same file under another name, or the same bytes.
        var removable = new Dictionary<string, (string LibraryPath, DownloadMatchKind Kind, DateTime LibraryModified)>(StringComparer.OrdinalIgnoreCase);
        var sameAsLibrary = new HashSet<CopyFile>();

        foreach (var file in physical.Where(file => file.InLibrary && file.InDownloads))
        {
            result.MatchedDownloads.AddRange(file.DownloadNames);
            sameAsLibrary.Add(file);

            result.AlreadyLinkedCount++;
            result.LinkedByDrive[file.DriveName] = result.LinkedByDrive.GetValueOrDefault(file.DriveName) + 1;

            if (file.Seeding)
            {
                continue;
            }

            foreach (var name in file.DownloadNames)
            {
                removable[name] = (file.LibraryNames[0], DownloadMatchKind.Hardlink, file.ModifiedUtc);
            }
        }

        foreach (var bucket in physical.GroupBy(file => file.SizeBytes).Where(bucket => bucket.Count() > 1))
        {
            var libraryFiles = bucket.Where(file => file.InLibrary).ToList();

            if (libraryFiles.Count == 0)
            {
                continue;
            }

            foreach (var download in bucket.Where(file => !file.InLibrary))
            {
                var print = await Fingerprint(download.DownloadNames[0]);

                if (print is null)
                {
                    continue;
                }

                var downloadRoot = Path.GetPathRoot(download.DownloadNames[0]);

                CopyFile? match = null;

                foreach (var candidate in libraryFiles.OrderByDescending(file => string.Equals(Path.GetPathRoot(file.LibraryNames[0]), downloadRoot, StringComparison.OrdinalIgnoreCase)))
                {
                    if (await Fingerprint(candidate.LibraryNames[0]) == print)
                    {
                        match = candidate;
                        break;
                    }
                }

                if (match is null)
                {
                    continue;
                }

                sameAsLibrary.Add(download);
                result.MatchedDownloads.AddRange(download.DownloadNames);

                var sameDrive = string.Equals(Path.GetPathRoot(match.LibraryNames[0]), downloadRoot, StringComparison.OrdinalIgnoreCase);

                if (download.Seeding)
                {
                    // Seeding from another drive can't be linked: Move Seeds
                    // moves the torrent next to the library copy instead.
                    if (sameDrive)
                    {
                        // Linking frees a file only when its one name goes:
                        // the library copy if nothing else uses it, else the
                        // download's copy.
                        bool Shared(CopyFile file) =>
                            file.Names.Count() > 1 ||
                            (linkCounts.TryGetValue(file, out var count) && count > file.Names.Count());

                        var libraryShared = Shared(match);

                        result.ToLink.Add(
                            new CopyToLink
                            {
                                Library = match,
                                Download = download,
                                ReplaceDownload = libraryShared,
                                LibraryHasOtherNames = libraryShared && Shared(download)
                            });
                    }

                    continue;
                }

                foreach (var name in download.DownloadNames)
                {
                    removable[name] = (match.LibraryNames[0], DownloadMatchKind.IdenticalCopy, match.ModifiedUtc);
                }
            }
        }

        result.ToLink.RemoveAll(link => link.LibraryHasOtherNames);

        // ---- torrent folders: what a whole download folder holds
        var folders =
            downloads
                .GroupBy(seen => DownloadCleanupService.GroupOf(seen.File.FullPath, containers), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);

        if (torrents is not null)
        {
            foreach (var (folder, entries) in folders)
            {
                if (entries.Any(seen => seen.Root.SeedOnly))
                {
                    continue;
                }

                if (ToDelete(folder, entries, removable, lookup) is { } leftover)
                {
                    result.ToDelete.Add(leftover);
                }
            }
        }

        // ---- versions: the same title as different files
        var bigVideosPerFolder =
            physical
                .Where(file => types[file] == FileType.Video && file.SizeBytes >= VersionMinimumBytes)
                .SelectMany(file => file.Names)
                .GroupBy(name => Path.GetDirectoryName(name) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

        var assets =
            (_catalog?.GetAssets() ?? [])
                .Where(asset => !string.IsNullOrWhiteSpace(asset.CanonicalPath))
                .GroupBy(asset => asset.CanonicalPath, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        var byIdentity = new Dictionary<string, List<CopyFile>>(StringComparer.Ordinal);

        foreach (var file in physical)
        {
            if (types[file] != FileType.Video ||
                file.SizeBytes < VersionMinimumBytes ||
                (!file.InLibrary && sameAsLibrary.Contains(file)) ||
                file.Names.Any(name => _ignored?.IsIgnored(name) == true))
            {
                continue;
            }

            var name = file.Path;
            var alone = bigVideosPerFolder.GetValueOrDefault(Path.GetDirectoryName(name) ?? string.Empty) <= 1;

            if (VideoIdentity(_parser, name, alone, kinds[file]) is not { } identity)
            {
                continue;
            }

            if (!byIdentity.TryGetValue(identity, out var list))
            {
                list = [];
                byIdentity[identity] = list;
            }

            list.Add(file);
        }

        foreach (var (identity, versions) in byIdentity)
        {
            if (versions.Count < 2 || !versions.Any(version => version.InLibrary))
            {
                continue;
            }

            // Two shows with the same name (a remake and the original) are
            // one identity until their years or your say-so tell them apart.
            var shows = identity.StartsWith("tv|", StringComparison.Ordinal) ? SplitApart(versions) : [versions];

            foreach (var show in shows)
            {
                if (show.Count < 2 || !show.Any(version => version.InLibrary))
                {
                    continue;
                }

                foreach (var version in show.Where(version => !version.InLibrary))
                {
                    DescribeTorrentFolder(version, folders, containers, lookup, VersionMinimumBytes);
                    result.MatchedDownloads.AddRange(version.DownloadNames);
                }

                var group = Group(identity, show, assets);

                if (shows.Count > 1)
                {
                    group.Identity += "|" + ShowFolderOf(show.First(version => version.InLibrary).Path).ToLowerInvariant();
                }

                result.Versions.Add(group);
            }
        }

        result.Versions.AddRange(await OtherMediaVersionsAsync(profiles));

        if (torrents is not null)
        {
            var fileLists = new Dictionary<string, HashSet<string>?>(StringComparer.OrdinalIgnoreCase);

            foreach (var version in result.Versions.SelectMany(group => group.Versions))
            {
                var seeding = await SeedingTorrentRecordAsync(version.Names, lookup, fileLists);

                version.Torrent = seeding?.Name ?? string.Empty;

                if (seeding is { Record: var torrent })
                {
                    version.TorrentState = torrent.Status;
                    version.SeedingLeft = torrent.SeedingLeft;
                    version.SeedRatio = torrent.Ratio;
                    version.SeedRatioLimit = torrent.SeedRatioLimit;
                }
            }
        }

        result.Versions =
            result.Versions
                .OrderByDescending(group => group.ReclaimableBytes)
                .ThenBy(group => group.DisplayTitle, StringComparer.OrdinalIgnoreCase)
                .ToList();

        result.ToDelete =
            result.ToDelete
                .OrderBy(leftover => leftover.FreedBytes == 0)
                .ThenBy(leftover => leftover.Kind)
                .ThenByDescending(leftover => leftover.FreedBytes)
                .ToList();

        result.ToLink = result.ToLink.OrderByDescending(link => link.FreedBytes).ToList();

        result.MatchedDownloads =
            result.MatchedDownloads.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        AppLog.Info(
            $"Copies: {files.Count:N0} files on {roots.Count} folder(s); {result.ToDelete.Count} download(s) to delete, " +
            $"{result.ToLink.Count} to link, {result.Versions.Count} title(s) with more than one version" +
            (torrents is null ? $"; {_client.Name} couldn't be reached." : "."));

        return result;
    }

    // Library folders and download folders, each once. A folder inside
    // another is left out: reading the outer one lists it already.
    private static List<Root> Roots(List<DriveProfile> profiles, List<TorrentRecord> torrents, List<string> seedOnly)
    {
        var library =
            profiles.SelectMany(profile =>
                new[]
                {
                    new Root(profile.MovieLibraryPath, true, profile.Name, LibraryKind.Movies),
                    new Root(profile.TvLibraryPath, true, profile.Name, LibraryKind.Tv),
                    new Root(profile.BookLibraryPath, true, profile.Name),
                    new Root(profile.AudiobookLibraryPath, true, profile.Name),
                    new Root(profile.MusicLibraryPath, true, profile.Name),
                    new Root(profile.ComicLibraryPath, true, profile.Name)
                });

        var download =
            profiles.SelectMany(profile =>
                profile.AllDownloadPaths()
                    .Append(profile.SeedOnlyPath)
                    .Select(path => new Root(path, false, profile.Name)));

        var all =
            library.Concat(download)
                .Where(root => !string.IsNullOrWhiteSpace(root.Path))
                .Select(root => root with { Path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.Path.Trim())) })
                .Where(root => Directory.Exists(root.Path))
                .DistinctBy(root => root.Path, StringComparer.OrdinalIgnoreCase)
                .Select(root => root with { SeedOnly = !root.IsLibrary && seedOnly.Contains(root.Path, StringComparer.OrdinalIgnoreCase) })
                .ToList();

        // Torrents saved somewhere no drive entry lists are downloads too,
        // unless that is a whole drive or holds a library.
        foreach (var savePath in torrents.Select(torrent => torrent.SavePath).Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string full;

            try
            {
                full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(savePath.Trim()));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (!Directory.Exists(full) ||
                string.Equals(Path.GetPathRoot(full)?.TrimEnd('\\'), full.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
                all.Any(root => PathContainment.IsPathUnderRoot(full, root.Path)) ||
                all.Any(root => root.IsLibrary && PathContainment.IsPathUnderRoot(root.Path, full)))
            {
                continue;
            }

            var drive =
                profiles.FirstOrDefault(profile =>
                    string.Equals(Path.GetPathRoot(profile.DriveRoot), Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase))?.Name ?? string.Empty;

            all.Add(new Root(full, false, drive, SeedOnly: seedOnly.Any(path => PathContainment.IsPathUnderRoot(full, path))));
        }

        return all;
    }

    private async Task<List<Seen>> ReadAsync(List<Root> roots, CancellationToken cancellationToken)
    {
        var deepestFirst = roots.OrderByDescending(root => root.Path.Length).ToList();

        var outer =
            roots.Where(root => !roots.Any(other => !ReferenceEquals(other, root) && PathContainment.IsPathUnderRoot(root.Path, other.Path) &&
                                                     !string.Equals(other.Path, root.Path, StringComparison.OrdinalIgnoreCase)))
                .ToList();

        var seen = new Dictionary<string, Seen>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in outer)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var stale = _inventory.GetLastScanUtc(root.Path) is not { } listed || DateTime.UtcNow - listed > ListingMaxAge;
            var files = await _inventory.GetInventoryAsync(root.Path, forceRefresh: stale);

            foreach (var file in files)
            {
                if (seen.ContainsKey(file.FullPath))
                {
                    continue;
                }

                // The folder closest to the file says what it is: a downloads
                // folder inside a library folder holds downloads.
                var owner = deepestFirst.FirstOrDefault(candidate => PathContainment.IsPathUnderRoot(file.FullPath, candidate.Path));

                if (owner is not null)
                {
                    seen[file.FullPath] = new Seen { File = file, Root = owner };
                }
            }
        }

        return seen.Values.ToList();
    }

    private static bool IsMedia(FileRecord file) =>
        (file.FileType is FileType.Video or FileType.Audio or FileType.Book or FileType.Comic) &&
        DownloadCleanupService.RoleOf(file) == DownloadCleanupService.FileRole.Media;

    // A torrent folder nothing uses, holding files the library has.
    private DownloadLeftover? ToDelete(
        string folder,
        List<Seen> entries,
        Dictionary<string, (string LibraryPath, DownloadMatchKind Kind, DateTime LibraryModified)> removable,
        TorrentLookup lookup)
    {
        if (entries.Any(seen => lookup.Find(seen.File.FullPath) is not null))
        {
            return null;
        }

        // The listing can be a saved one: what's been deleted since isn't offered again.
        if (!Directory.Exists(folder) && !File.Exists(folder))
        {
            return null;
        }

        // An unfinished part written to lately is still downloading, even
        // if no torrent seems to own it (one added since, say).
        if (entries.Any(seen =>
                seen.File.FullPath.EndsWith(PartSuffix, StringComparison.OrdinalIgnoreCase) &&
                DateTime.UtcNow - seen.File.LastModifiedUtc < TimeSpan.FromDays(1)))
        {
            return null;
        }

        var media = new List<DownloadCleanupCandidate>();
        var junk = new List<FileRecord>();
        var unmatched = new List<FileRecord>();
        var other = new List<FileRecord>();

        foreach (var seen in entries)
        {
            var file = seen.File;

            if (removable.TryGetValue(file.FullPath, out var match))
            {
                media.Add(
                    new DownloadCleanupCandidate
                    {
                        DownloadPath = file.FullPath,
                        FileName = file.FileName,
                        SizeBytes = file.SizeBytes,
                        LibraryPath = match.LibraryPath,
                        LibrarySizeBytes = file.SizeBytes,
                        MatchKind = match.Kind,
                        DriveProfileName = seen.Root.DriveName,
                        DownloadModifiedUtc = file.LastModifiedUtc,
                        LibraryModifiedUtc = match.LibraryModified
                    });

                continue;
            }

            var role = file.SizeBytes <= 0 ? DownloadCleanupService.FileRole.Junk : DownloadCleanupService.RoleOf(file);

            // A short clip the library doesn't have is a sample or an extra.
            if (role == DownloadCleanupService.FileRole.Media && file.FileType == FileType.Video && file.SizeBytes < VersionMinimumBytes)
            {
                role = DownloadCleanupService.FileRole.Junk;
            }

            (role switch
            {
                DownloadCleanupService.FileRole.Junk => junk,
                DownloadCleanupService.FileRole.Media => unmatched,
                _ => other
            }).Add(file);
        }

        var onlyLeftovers = media.Count == 0 && unmatched.Count == 0 && other.Count == 0 && junk.Count > 0;

        if (media.Count == 0 && !onlyLeftovers)
        {
            return null;
        }

        // Subtitles and pictures may belong to a file that stays, so they go
        // only when no media is left behind.
        var junkGoes = unmatched.Count == 0 ? junk : [];
        var kept = unmatched.Concat(other).Concat(junk.Except(junkGoes)).Select(file => file.FullPath).ToList();
        var junkBytes = junkGoes.Sum(file => file.SizeBytes);
        var isFolder = !string.Equals(folder, entries[0].File.FullPath, StringComparison.OrdinalIgnoreCase);

        // A file whose other names stay (the library's copy, say) frees nothing.
        var (freed, shared) =
            NativeHardlinks.MeasureRemoval(
                junkGoes.Select(file => (file.FullPath, file.SizeBytes))
                    .Concat(media.Where(candidate => candidate.MatchKind == DownloadMatchKind.IdenticalCopy)
                        .Select(candidate => (candidate.DownloadPath, candidate.SizeBytes))),
                folder);

        return new DownloadLeftover
        {
            Path = folder,
            IsFolder = isFolder,
            DriveProfileName = entries[0].Root.DriveName,
            Kind =
                media.Count == 0 ? DownloadLeftoverKind.LeftoversOnly
                : media.Any(candidate => candidate.MatchKind == DownloadMatchKind.IdenticalCopy) ? DownloadLeftoverKind.IdenticalCopy
                : DownloadLeftoverKind.SameFile,
            Media = media,
            Junk = junkGoes.Select(file => file.FullPath).ToList(),
            JunkBytes = junkBytes,
            Kept = kept,
            SizeBytes = entries.Sum(seen => seen.File.SizeBytes),
            FreedBytes = freed,
            SharedBytes = shared
        };
    }

    // A version in downloads that is alone in its torrent folder takes the
    // folder and its leftovers with it.
    private static void DescribeTorrentFolder(CopyFile version, Dictionary<string, List<Seen>> folders, List<string> containers, TorrentLookup lookup, long minimumBytes)
    {
        if (version.DownloadNames.Count != 1)
        {
            return;
        }

        var name = version.DownloadNames[0];
        var folder = DownloadCleanupService.GroupOf(name, containers);

        if (!folders.TryGetValue(folder, out var entries) || entries.Any(seen => lookup.Find(seen.File.FullPath) is not null))
        {
            return;
        }

        var others = entries.Where(seen => !string.Equals(seen.File.FullPath, name, StringComparison.OrdinalIgnoreCase)).ToList();

        if (others.Any(seen => DownloadCleanupService.RoleOf(seen.File) != DownloadCleanupService.FileRole.Junk &&
                               !(seen.File.FileType == FileType.Video && seen.File.SizeBytes < minimumBytes)))
        {
            return;
        }

        version.TorrentFolder = folder;
        version.TorrentFolderIsFolder = !string.Equals(folder, name, StringComparison.OrdinalIgnoreCase);
        version.TorrentFolderJunk = others.Select(seen => seen.File.FullPath).ToList();
    }

    private CopyVersionGroup Group(string identity, List<CopyFile> versions, Dictionary<string, MediaAsset> assets)
    {
        var ordered = versions.OrderByDescending(version => version.SizeBytes).ToList();
        var parts = identity.Split('|');
        var isTv = parts[0] == "tv";
        var airDate = isTv && parts.Length > 3 && parts[2] == "d" ? parts[3] : null;

        // Sonarr's and Radarr's name for it when the scan has one.
        var asset =
            ordered.SelectMany(version => version.LibraryNames)
                .Select(name => assets.GetValueOrDefault(name))
                .FirstOrDefault(found => found is not null && !string.IsNullOrWhiteSpace(found.Title));

        var parsed = _parser.Parse(Path.GetFileNameWithoutExtension(ordered.First(version => version.InLibrary).Path));

        string title;

        if (asset is not null)
        {
            title = asset.Title;
        }
        else if (isTv)
        {
            title = ShowFolder(ordered.First(version => version.InLibrary).Path) ?? Titled(parsed.NormalizedTitle);
        }
        else
        {
            var folder = Path.GetFileName(Path.GetDirectoryName(ordered.First(version => version.InLibrary).Path)) ?? string.Empty;
            var folderParsed = _parser.Parse(folder);

            title = folderParsed.Year is not null && folderParsed.NormalizedTitle.Length > 0
                ? Titled(folderParsed.NormalizedTitle)
                : Titled(parsed.NormalizedTitle);
        }

        return new CopyVersionGroup
        {
            MediaType = isTv ? MediaType.TvEpisode : MediaType.Movie,
            Identity = identity,
            Title = airDate is null ? title : $"{title} - {airDate}",
            Year = isTv ? null : int.TryParse(parts[2], out var year) ? year : null,
            Season = isTv && airDate is null && int.TryParse(parts[2], out var season) ? season : null,
            Episode = isTv && airDate is null && int.TryParse(parts[3], out var episode) ? episode : null,
            Versions = ordered
        };
    }

    private static string Titled(string text) =>
        string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.Length > 1 && word.All(char.IsLower) ? char.ToUpperInvariant(word[0]) + word[1..] : word));

    // "Show (2017)" from "...\Show (2017)\Season 01\episode.mkv".
    private static string? ShowFolder(string path)
    {
        var folder = Path.GetDirectoryName(path);
        var name = Path.GetFileName(folder) ?? string.Empty;

        if (name.StartsWith("season", StringComparison.OrdinalIgnoreCase) || name.StartsWith("specials", StringComparison.OrdinalIgnoreCase))
        {
            name = Path.GetFileName(Path.GetDirectoryName(folder)) ?? string.Empty;
        }

        name = Regex.Replace(name, @"\s*[\(\[]\d{4}[\)\]]\s*$", string.Empty).Trim();

        return name.Length > 0 ? name : null;
    }

    // Books, audiobooks, music and comics in the libraries, the way
    // Duplicates has always worked them out from the scan's catalog.
    private async Task<List<CopyVersionGroup>> OtherMediaVersionsAsync(List<DriveProfile> profiles)
    {
        if (_catalog is null || _duplicates is null)
        {
            return [];
        }

        var assets =
            _catalog.GetAssets()
                .Where(asset => asset.MediaType is MediaType.Book or MediaType.Audiobook or MediaType.Music or MediaType.Comic)
                .ToList();

        var groups = await _duplicates.FindDuplicatesAsync(assets, profiles);

        if (_ignored is not null)
        {
            groups = DuplicateAssetAnalysisService.RemoveIgnored(groups, _ignored);
        }

        var found = groups
            .Select(group =>
                new CopyVersionGroup
                {
                    MediaType = group.MediaType,
                    Identity = $"{group.MediaType}|{group.Title}|{group.Author}|{group.Year}",
                    Title = group.Title,
                    Year = group.Year,
                    Author = group.Author,
                    Versions =
                        group.Entries
                            .Select(entry =>
                                new CopyFile
                                {
                                    LibraryNames = [entry.CanonicalPath],
                                    SizeBytes = entry.SizeBytes,
                                    ModifiedUtc = File.Exists(entry.CanonicalPath) ? File.GetLastWriteTimeUtc(entry.CanonicalPath) : default,
                                    DriveName = entry.DriveProfileName,
                                    Quality = entry.Resolution is { Length: > 0 } resolution && !resolution.Equals("unknown", StringComparison.OrdinalIgnoreCase) ? resolution : string.Empty
                                })
                            .ToList()
                })
            .ToList();

        // A song twice on one album (a bonus disc, a live disc) is meant to
        // be there; a single and its album can be kept apart by you.
        return found
            .SelectMany(group => group.MediaType == MediaType.Music ? Resplit(group) : [group])
            .ToList();
    }

    /// <summary>
    /// Which movie or episode a video is: "movie|title|year[|pN]" or
    /// "tv|show|season|episode". Null when the name doesn't say clearly
    /// enough, or it is an extra (a trailer, a featurette, a sample).
    /// <paramref name="onlyBigVideoInFolder"/>: whether a name that says
    /// nothing may take its folder's name ("abc123.mkv" in "Film (2021)").
    /// </summary>
    public static string? VideoIdentity(IReleaseParser parser, string path, bool onlyBigVideoInFolder, LibraryKind kind = LibraryKind.Unknown)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var folder = Path.GetDirectoryName(path) ?? string.Empty;

        if (ExtraEnding.IsMatch(name) ||
            name.Contains("sample", StringComparison.OrdinalIgnoreCase) ||
            ExtraFolders.Contains(Path.GetFileName(folder)))
        {
            return null;
        }

        // A date in the name is a daily show's episode, never a movie's year.
        if (AirDate.Match(name) is { Success: true } date)
        {
            if (kind == LibraryKind.Movies)
            {
                return null;
            }

            var show = ShowKey(parser.Parse(name[..date.Index]).NormalizedTitle is { Length: > 0 } before ? before : name[..date.Index]);

            if (show.Length < 2 && ShowFolder(path) is { } fromFolder)
            {
                show = ShowKey(fromFolder);
            }

            return show.Length >= 2
                ? $"tv|{show}|d|{date.Groups[1].Value}-{date.Groups[2].Value}-{date.Groups[3].Value}"
                : null;
        }

        var parsed = parser.Parse(name);

        // Whatever the name says, a TV library holds episodes and a movie library movies.
        if ((kind == LibraryKind.Tv && !parsed.IsTv) || (kind == LibraryKind.Movies && parsed.IsTv))
        {
            return null;
        }

        if (parsed.IsTv)
        {
            var show = ShowKey(parsed.NormalizedTitle);

            if (show.Length == 0 && ShowFolder(path) is { } fromFolder)
            {
                show = ShowKey(parser.Parse(fromFolder).NormalizedTitle is { Length: > 0 } parsedFolder ? parsedFolder : fromFolder);
            }

            return show.Length == 0
                ? null
                : parsed.Season is { } season && parsed.Episode is { } episode
                    ? $"tv|{show}|{season}|{episode}"
                    : parsed.AirDate is { } aired
                        ? $"tv|{show}|{aired:yyyy-MM-dd}"
                        : null;
        }

        var title = MusicAnalyzer.Key(parsed.NormalizedTitle);
        var year = parsed.Year;

        if (year is null)
        {
            var folderParsed = parser.Parse(Path.GetFileName(folder));
            var folderTitle = MusicAnalyzer.Key(folderParsed.NormalizedTitle);

            if (folderParsed.IsTv || folderParsed.Year is null || folderTitle.Length < 2 ||
                !(title == folderTitle || (onlyBigVideoInFolder && !PartNumber.IsMatch(name))))
            {
                return null;
            }

            title = folderTitle;
            year = folderParsed.Year;
        }

        if (title.Length < 2)
        {
            return null;
        }

        var part = PartNumber.Match(name);

        return part.Success ? $"movie|{title}|{year}|p{int.Parse(part.Groups[1].Value)}" : $"movie|{title}|{year}";
    }

    /// <summary>
    /// The show's own folder: "...\Show (2017)" for an episode in
    /// "...\Show (2017)\Season 01", or the episode's folder when it isn't
    /// in a season folder.
    /// </summary>
    public static string ShowFolderOf(string path)
    {
        var folder = Path.GetDirectoryName(path) ?? string.Empty;
        var name = Path.GetFileName(folder) ?? string.Empty;

        return name.StartsWith("season", StringComparison.OrdinalIgnoreCase) || name.StartsWith("specials", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(folder) ?? folder
            : folder;
    }

    // The year a show's name or folder gives it, if any.
    private int? ShowYear(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);

        if (!AirDate.IsMatch(name))
        {
            var key = MusicAnalyzer.Key(_parser.Parse(name).NormalizedTitle);

            if (key.Length > 5 && TrailingYear.Match(key) is { Success: true } year)
            {
                return int.Parse(year.Value);
            }
        }

        var folder = FolderYear.Match(Path.GetFileName(ShowFolderOf(path)));

        return folder.Success ? int.Parse(folder.Groups[1].Value) : null;
    }

    /// <summary>
    /// The album's own folder: "...\Album" for a song in "...\Album\CD2",
    /// otherwise the song's folder.
    /// </summary>
    public static string AlbumFolderOf(string path)
    {
        var folder = Path.GetDirectoryName(path) ?? string.Empty;

        return DiscFolder.IsMatch(Path.GetFileName(folder) ?? string.Empty)
            ? Path.GetDirectoryName(folder) ?? folder
            : folder;
    }

    // Disc and track: "2-05 Song" or "CD2\05 Song" is (2, 5); "05 Song" is (1, 5).
    private static (int Disc, int Track)? TrackPlaceOf(string path)
    {
        var place = TrackPlace.Match(Path.GetFileNameWithoutExtension(path));

        if (!place.Success)
        {
            return null;
        }

        var disc =
            place.Groups[1].Success ? int.Parse(place.Groups[1].Value)
            : DiscFolder.Match(Path.GetFileName(Path.GetDirectoryName(path)) ?? string.Empty) is { Success: true } folder ? int.Parse(folder.Groups[1].Value)
            : 1;

        return (disc, int.Parse(place.Groups[2].Value));
    }

    // Not versions of each other: different shows (their years differ),
    // two places on one album, or folders you said to keep apart.
    private bool NotTheSame(CopyFile one, CopyFile other, MediaType type)
    {
        string oneFolder, otherFolder;

        if (type == MediaType.Music)
        {
            oneFolder = AlbumFolderOf(one.Path);
            otherFolder = AlbumFolderOf(other.Path);

            if (string.Equals(oneFolder, otherFolder, StringComparison.OrdinalIgnoreCase) &&
                TrackPlaceOf(one.Path) is { } first && TrackPlaceOf(other.Path) is { } second && first != second)
            {
                return true;
            }
        }
        else
        {
            if (ShowYear(one.Path) is { } first && ShowYear(other.Path) is { } second && first != second)
            {
                return true;
            }

            oneFolder = ShowFolderOf(one.Path);
            otherFolder = ShowFolderOf(other.Path);
        }

        return !string.Equals(oneFolder, otherFolder, StringComparison.OrdinalIgnoreCase) &&
               _apart.Any(entry =>
                   entry.Folders.Contains(oneFolder, StringComparer.OrdinalIgnoreCase) &&
                   entry.Folders.Contains(otherFolder, StringComparer.OrdinalIgnoreCase));
    }

    // One title's versions, split into lists that really are the same.
    // Library files go first, so a download joins the show it fits.
    private List<List<CopyFile>> SplitApart(List<CopyFile> versions, MediaType type = MediaType.TvEpisode)
    {
        var shows = new List<List<CopyFile>>();

        foreach (var version in versions.OrderByDescending(version => version.InLibrary))
        {
            if (shows.FirstOrDefault(show => show.All(other => !NotTheSame(version, other, type))) is { } home)
            {
                home.Add(version);
            }
            else
            {
                shows.Add([version]);
            }
        }

        return shows;
    }

    public IReadOnlyList<KeptApart> KeptApart => _apart;

    public void KeepApart(string title, IReadOnlyCollection<string> folders)
    {
        var distinct = folders.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (distinct.Count < 2)
        {
            return;
        }

        _apart.Add(new KeptApart { Title = title, Folders = distinct, MarkedUtc = DateTime.UtcNow });
        JsonFileStore.Save(_apartPath, _apart);

        AppLog.Info($"Copies: keeping {distinct.Count} folders apart ({title}).");

        Forget(last =>
        {
            last.Versions =
                last.Versions
                    .SelectMany(group => group.MediaType is MediaType.TvEpisode or MediaType.Music ? Resplit(group) : [group])
                    .ToList();
        });

        Save();
    }

    public void UndoKeptApart(KeptApart entry)
    {
        if (_apart.Remove(entry))
        {
            JsonFileStore.Save(_apartPath, _apart);
        }
    }

    public IReadOnlyList<IgnoredVersions> IgnoredVersions => _ignoredVersions;

    public void IgnoreAll(string title, IReadOnlyCollection<CopyVersionGroup> groups)
    {
        if (groups.Count == 0)
        {
            return;
        }

        var type = groups.First().MediaType;

        // Episodes that turn up later join the show's entry, so undoing is one press.
        var earlier =
            _ignoredVersions
                .Where(entry => entry.MediaType == type && string.Equals(entry.Title, title, StringComparison.OrdinalIgnoreCase))
                .ToList();

        var ignored =
            new IgnoredVersions
            {
                Title = title,
                MediaType = type,
                Identities =
                    earlier.SelectMany(entry => entry.Identities)
                        .Concat(groups.Select(group => group.Identity))
                        .Distinct(StringComparer.Ordinal)
                        .ToList(),
                IgnoredUtc = DateTime.UtcNow
            };

        // A new list: a check that is running may be reading the old one.
        _ignoredVersions = [.. _ignoredVersions.Except(earlier), ignored];
        JsonFileStore.Save(_ignoredVersionsPath, _ignoredVersions);

        AppLog.Info($"Copies: ignoring {groups.Count} title(s) with more than one version ({title}).");

        Forget(LeaveOutIgnored);
        Save();
    }

    public void UndoIgnoreAll(IgnoredVersions entry)
    {
        if (_ignoredVersions.Contains(entry))
        {
            _ignoredVersions = [.. _ignoredVersions.Where(other => !ReferenceEquals(other, entry))];
            JsonFileStore.Save(_ignoredVersionsPath, _ignoredVersions);
        }
    }

    // Their downloads stay in MatchedDownloads: the library has the title,
    // so they don't belong under "Not in your library" either.
    private void LeaveOutIgnored(CopiesScanResult result)
    {
        var identities = _ignoredVersions.SelectMany(entry => entry.Identities).ToHashSet(StringComparer.Ordinal);

        result.Versions.RemoveAll(group => identities.Contains(group.Identity));
    }

    public IReadOnlyList<DeferredTitle> Deferred => _deferred;

    public bool IsDeferred(CopyVersionGroup group) =>
        _deferred.Any(entry => string.Equals(entry.Identity, group.Identity, StringComparison.Ordinal));

    public void Defer(CopyVersionGroup group)
    {
        if (!group.StillSeeding || IsDeferred(group))
        {
            return;
        }

        _deferred.Add(new DeferredTitle { Identity = group.Identity, Title = group.DisplayTitle, DeferredUtc = DateTime.UtcNow });
        JsonFileStore.Save(_deferredPath, _deferred);

        AppLog.Info($"Copies: \"{group.DisplayTitle}\" waits until it's done seeding.");
    }

    public void UndoDefer(DeferredTitle entry)
    {
        if (_deferred.Remove(entry))
        {
            JsonFileStore.Save(_deferredPath, _deferred);
        }
    }

    /// <summary>
    /// Titles stop waiting once nothing seeds them, or once they aren't
    /// here more than once any more. Only when the torrent client
    /// answered: otherwise nobody knows.
    /// </summary>
    private void EndWaiting(CopiesScanResult result)
    {
        if (!result.ClientReachable || _deferred.Count == 0)
        {
            return;
        }

        var groups = result.Versions.ToLookup(group => group.Identity, StringComparer.Ordinal);
        var done = _deferred.Where(entry => !groups[entry.Identity].Any(group => group.StillSeeding)).ToList();

        if (done.Count == 0)
        {
            return;
        }

        result.DoneWaiting = done.Where(entry => groups.Contains(entry.Identity)).Select(entry => entry.Title).ToList();
        _deferred.RemoveAll(done.Contains);
        JsonFileStore.Save(_deferredPath, _deferred);

        AppLog.Info($"Copies: {done.Count} title(s) done waiting for seeding.");
    }

    private IEnumerable<CopyVersionGroup> Resplit(CopyVersionGroup group)
    {
        var shows = SplitApart(group.Versions, group.MediaType);

        if (shows.Count == 1)
        {
            return [group];
        }

        Func<string, string> folderOf = group.MediaType == MediaType.Music ? AlbumFolderOf : ShowFolderOf;

        return shows
            .Where(show => show.Count >= 2 && show.Any(version => version.InLibrary))
            .Select(show =>
                new CopyVersionGroup
                {
                    MediaType = group.MediaType,
                    Identity = group.Identity + "|" + folderOf(show.First(version => version.InLibrary).Path).ToLowerInvariant() + "|" + show[0].Path.ToLowerInvariant(),
                    Title = group.Title,
                    Year = group.Year,
                    Season = group.Season,
                    Episode = group.Episode,
                    Author = group.Author,
                    Versions = show.OrderByDescending(version => version.SizeBytes).ToList()
                });
    }

    // Shows are often named with their year in one place and not another.
    private static string ShowKey(string title)
    {
        var key = MusicAnalyzer.Key(title);
        var withoutYear = TrailingYear.Replace(key, string.Empty);

        return withoutYear.Length >= 2 ? withoutYear : key;
    }

    private string Quality(string fileName) =>
        _parser.Parse(fileName).Resolution is { Length: > 1 } resolution
            ? resolution.EndsWith('P') ? resolution[..^1] + "p" : resolution
            : string.Empty;

    // --------------------------------------------------------------- link

    public async Task<CopiesActionResult> LinkAsync(IReadOnlyCollection<CopyToLink> links)
    {
        var result = new CopiesActionResult();

        if (_planner is null || _remediation is null)
        {
            result.Error = "Linking isn't available.";
            return result;
        }

        await _gate.WaitAsync();

        try
        {
            // The library copies something else also uses: their downloads
            // become the link instead, a torrent at a time.
            var swaps = new List<CopyToLink>();

            foreach (var link in links)
            {
                var library = link.Library.LibraryNames.FirstOrDefault() ?? string.Empty;
                var download = link.Download.DownloadNames.FirstOrDefault() ?? string.Empty;
                var name = Path.GetFileName(library);

                if (await LinkProblemAsync(link, library, download) is { } problem)
                {
                    Skip(result, $"{name}: {problem}");
                    continue;
                }

                if (NativeHardlinks.GetIdentity(library) is { LinkCount: > 1 })
                {
                    if (NativeHardlinks.GetIdentity(download) is { LinkCount: > 1 })
                    {
                        Skip(result, $"{name}: both files have other names too, so linking would free nothing.");
                    }
                    else
                    {
                        swaps.Add(link);
                    }

                    continue;
                }

                var plan =
                    await _planner.CreatePlanAsync(
                        new DuplicateCandidate
                        {
                            LibraryPath = library,
                            DownloadPath = download,
                            LibraryFileName = name,
                            DownloadFileName = Path.GetFileName(download),
                            SizeBytes = link.Library.SizeBytes,
                            LibraryHardlinkCount = 1
                        });

                if (plan is null || !plan.CanConvert)
                {
                    Skip(result, $"{name}: {plan?.Reason ?? "it can't be linked."}");
                    continue;
                }

                if (await _remediation.ExecuteAsync(plan))
                {
                    result.Done++;
                    result.FreedBytes += link.Library.SizeBytes;
                    Forget(last => last.ToLink.RemoveAll(row => string.Equals(row.Library.Path, library, StringComparison.OrdinalIgnoreCase)));
                }
                else
                {
                    Skip(result, $"{name}: linking failed (see History).");
                }
            }

            if (swaps.Count > 0)
            {
                await SwapDownloadsAsync(swaps, result);
            }

            Save();

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>How long a stopped torrent may take to let go of its files.</summary>
    public TimeSpan ReleaseWait { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Makes each download a name for its library file, which something else
    /// also uses: the download's own copy goes to Quarantine. Its torrent is
    /// stopped while that is done and started again afterwards, and every
    /// byte is compared first, since the torrent goes on seeding the library's.
    /// </summary>
    private async Task SwapDownloadsAsync(List<CopyToLink> swaps, CopiesActionResult result)
    {
        var torrents = await _client.TryGetTorrentsAsync();

        if (torrents is null)
        {
            foreach (var link in swaps)
            {
                Skip(result, $"{link.Library.FileName}: the torrent client couldn't be asked which torrent uses the download.");
            }

            return;
        }

        var lookup = new TorrentLookup(torrents);
        var fileLists = new Dictionary<string, HashSet<string>?>(StringComparer.OrdinalIgnoreCase);
        var byTorrent = new Dictionary<string, (TorrentRecord Record, List<CopyToLink> Links)>(StringComparer.OrdinalIgnoreCase);

        foreach (var link in swaps)
        {
            var found = await SeedingTorrentRecordAsync(link.Download.DownloadNames, lookup, fileLists);

            if (found?.Record is not { TorrentHash.Length: > 0 } record)
            {
                Skip(result, $"{link.Library.FileName}: no torrent could be found for the download - check again first.");
                continue;
            }

            if (!byTorrent.TryGetValue(record.TorrentHash, out var group))
            {
                group = (record, []);
                byTorrent[record.TorrentHash] = group;
            }

            group.Links.Add(link);
        }

        foreach (var (hash, (record, group)) in byTorrent)
        {
            var running = record.Status is not (TorrentStatus.Stopped or TorrentStatus.Error);

            if (running && await _client.StopTorrentAsync(hash) is { } stopProblem)
            {
                foreach (var link in group)
                {
                    Skip(result, $"{link.Library.FileName}: \"{record.Name}\" couldn't be stopped ({stopProblem}).");
                }

                continue;
            }

            try
            {
                foreach (var link in group)
                {
                    var library = link.Library.LibraryNames[0];
                    var download = link.Download.DownloadNames[0];
                    var name = link.Library.FileName;

                    if (!await LetGoAsync(download))
                    {
                        Skip(result, $"{name}: \"{record.Name}\" still had the download open.");
                        continue;
                    }

                    if (!await FileContentComparer.AreIdenticalAsync(library, download))
                    {
                        Skip(result, $"{name}: the two files aren't the same inside.");
                        continue;
                    }

                    // The download is the one moved aside, and the library
                    // file linked in its place.
                    var plan =
                        await _planner!.CreatePlanAsync(
                            new DuplicateCandidate
                            {
                                LibraryPath = download,
                                DownloadPath = library,
                                LibraryFileName = Path.GetFileName(download),
                                DownloadFileName = name,
                                SizeBytes = link.Download.SizeBytes,
                                LibraryHardlinkCount = 1
                            });

                    if (plan is null || !plan.CanConvert)
                    {
                        Skip(result, $"{name}: {plan?.Reason ?? "it can't be linked."}");
                        continue;
                    }

                    if (await _remediation!.ExecuteAsync(plan))
                    {
                        result.Done++;
                        result.FreedBytes += link.Download.SizeBytes;
                        Forget(last => last.ToLink.RemoveAll(row => string.Equals(row.Library.Path, library, StringComparison.OrdinalIgnoreCase)));
                    }
                    else
                    {
                        Skip(result, $"{name}: linking failed (see History).");
                    }
                }
            }
            finally
            {
                if (running && await _client.StartTorrentAsync(hash) is { } startProblem)
                {
                    Skip(result, $"\"{record.Name}\" couldn't be started again ({startProblem}) - start it in the torrent client.");
                }
            }
        }
    }

    // A stopped torrent lets go of its files a moment later.
    private async Task<bool> LetGoAsync(string path)
    {
        var until = DateTime.UtcNow + ReleaseWait;

        while (true)
        {
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    return true;
                }
            }
            catch (IOException) when (DateTime.UtcNow < until)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    private static async Task<string?> LinkProblemAsync(CopyToLink link, string library, string download)
    {
        var libraryInfo = new FileInfo(library);
        var downloadInfo = new FileInfo(download);

        if (!libraryInfo.Exists || !downloadInfo.Exists)
        {
            return "one of the two files is gone - check again first.";
        }

        if (libraryInfo.Length != link.Library.SizeBytes || downloadInfo.Length != link.Download.SizeBytes ||
            !SameTime(libraryInfo.LastWriteTimeUtc, link.Library.ModifiedUtc) || !SameTime(downloadInfo.LastWriteTimeUtc, link.Download.ModifiedUtc))
        {
            return "it changed since the check - check again first.";
        }

        // The library copy goes to Quarantine, so this is a close look
        // rather than reading every byte: many parts of both files.
        var libraryPrint = await FingerprintAsync(library, 16, CancellationToken.None);

        return libraryPrint is null || libraryPrint != await FingerprintAsync(download, 16, CancellationToken.None)
            ? "the two files aren't the same inside."
            : null;
    }

    // ------------------------------------------------------------- delete

    public async Task<CopiesActionResult> DeleteAsync(IReadOnlyCollection<DownloadLeftover> downloads)
    {
        var result = new CopiesActionResult();

        await _gate.WaitAsync();

        try
        {
            foreach (var leftover in downloads)
            {
                string? problem = null;

                foreach (var media in leftover.Media.Where(media => media.MatchKind == DownloadMatchKind.IdenticalCopy))
                {
                    if (!await FileContentComparer.AreIdenticalAsync(media.DownloadPath, media.LibraryPath))
                    {
                        problem = $"{media.FileName} isn't byte for byte the same as the library file, so the folder was left alone.";
                        break;
                    }
                }

                if (problem is not null)
                {
                    Skip(result, $"{leftover.Name}: {problem}");
                    continue;
                }

                var removed = await _downloads.RemoveLeftoversAsync([leftover]);

                if (removed.Error is { } error)
                {
                    result.Error = error;
                    break;
                }

                removed.SkipReasons.ForEach(reason => Skip(result, reason));

                if (removed.Removed > 0)
                {
                    result.Done++;
                    result.FreedBytes += leftover.FreedBytes;
                    _inventory.Forget([leftover.Path]);
                    Forget(last => last.ToDelete.RemoveAll(row => string.Equals(row.Path, leftover.Path, StringComparison.OrdinalIgnoreCase)));
                }
            }

            Save();

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------------------------------------ versions

    public async Task<CopiesActionResult> RemoveVersionAsync(CopyVersionGroup group, CopyFile version)
    {
        var result = new CopiesActionResult();

        await _gate.WaitAsync();

        try
        {
            if (await VersionProblemAsync(group, version) is { } problem)
            {
                Skip(result, $"{version.FileName}: {problem}");
                return result;
            }

            var keeper =
                group.Versions
                    .Where(other => !ReferenceEquals(other, version) && other.Names.Any(File.Exists))
                    .OrderByDescending(other => other.InLibrary)
                    .First();

            var inRecycleBin = NativeHardlinks.OtherNamesOnlyInRecycleBin(version.Path, version.Names) ?? [];

            if (!version.InLibrary && version.TorrentFolder.Length > 0)
            {
                // Alone in its torrent folder: the folder and its leftovers go too.
                var removed =
                    await _downloads.RemoveLeftoversAsync(
                    [
                        new DownloadLeftover
                        {
                            Path = version.TorrentFolder,
                            IsFolder = version.TorrentFolderIsFolder,
                            DriveProfileName = version.DriveName,
                            Kind = DownloadLeftoverKind.OtherRelease,
                            Media =
                            [
                                new DownloadCleanupCandidate
                                {
                                    DownloadPath = version.DownloadNames[0],
                                    FileName = version.FileName,
                                    SizeBytes = version.SizeBytes,
                                    LibraryPath = keeper.Path,
                                    LibrarySizeBytes = keeper.SizeBytes,
                                    MatchKind = DownloadMatchKind.OtherRelease,
                                    DriveProfileName = version.DriveName,
                                    DownloadModifiedUtc = version.ModifiedUtc,
                                    LibraryModifiedUtc = File.GetLastWriteTimeUtc(keeper.Path),
                                    DownloadQuality = version.Quality,
                                    LibraryQuality = keeper.Quality
                                }
                            ],
                            Junk = version.TorrentFolderJunk,
                            SizeBytes = version.SizeBytes
                        }
                    ]);

                if (removed.Error is not null || removed.Removed == 0)
                {
                    result.Error = removed.Error;
                    removed.SkipReasons.ForEach(reason => Skip(result, reason));
                    return result;
                }
            }
            else if (await QuarantineVersionAsync(group, version) is { } failed)
            {
                Skip(result, $"{version.FileName}: {failed}");
                return result;
            }

            result.Done = 1;
            result.FreedBytes = version.SizeBytes;

            if (inRecycleBin.Count > 0)
            {
                result.Note =
                    "It also has a name in the Recycle Bin (left by an earlier swap or delete), so the space comes back once both Quarantine and the Recycle Bin are emptied.";
            }

            Forget(last =>
            {
                var stored = last.Versions.FirstOrDefault(candidate => candidate.Identity == group.Identity);

                stored?.Versions.RemoveAll(candidate => string.Equals(candidate.Path, version.Path, StringComparison.OrdinalIgnoreCase));
                last.Versions.RemoveAll(candidate => candidate.Versions.Count < 2 || !candidate.Versions.Any(other => other.InLibrary));
            });

            group.Versions.Remove(version);
            Save();

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string?> VersionProblemAsync(CopyVersionGroup group, CopyFile version)
    {
        if (_quarantine is null)
        {
            return "Quarantine isn't available.";
        }

        if (!group.Versions.Any(other => !ReferenceEquals(other, version) && other.Names.Any(File.Exists)))
        {
            return "it's the only version left, so it stays.";
        }

        var path = version.Path;
        var info = new FileInfo(path);

        if (!info.Exists)
        {
            return "it's already gone.";
        }

        if (info.Length != version.SizeBytes || (version.ModifiedUtc != default && !SameTime(info.LastWriteTimeUtc, version.ModifiedUtc)))
        {
            return "it changed since the check - check again first.";
        }

        var torrents = await _client.TryGetTorrentsAsync();
        var lookup = new TorrentLookup(torrents ?? []);
        var names = version.Names.Where(File.Exists).ToList();

        if (await SeedingTorrentAsync(names, lookup, []) is { } torrent)
        {
            return $"{_client.Name} is seeding it (\"{torrent}\"). Remove the torrent there first.";
        }

        if (NativeHardlinks.GetIdentity(path) is { LinkCount: > 1 } identity && identity.LinkCount > names.Count)
        {
            if (torrents is null)
            {
                return $"it has another name somewhere and {_client.Name} couldn't be asked whether it's seeding.";
            }

            var check = SeedingCheck.From(torrents.Select(record => (record.ContentPath, record.Name))).Check(path);

            if (check.State == SeedState.Seeding)
            {
                return $"{_client.Name} is seeding it (\"{check.Torrent}\"). Remove the torrent there first.";
            }

            // A name left in the Recycle Bin (by a swap or a delete) uses
            // nothing; it only holds the space until the bin is emptied.
            if (NativeHardlinks.OtherNamesOnlyInRecycleBin(path, names) is null)
            {
                var elsewhere = check.OtherNames.FirstOrDefault(name => !names.Contains(name, StringComparer.OrdinalIgnoreCase) && !NativeHardlinks.IsInRecycleBin(name));

                return $"it has another name ({elsewhere ?? "one Windows won't list"}), so removing this one would free nothing.";
            }
        }

        if (version.InDownloads && torrents is null)
        {
            return $"{_client.Name} couldn't be asked whether it's seeding.";
        }

        return null;
    }

    // The first name goes to Quarantine; any other names of the same file
    // (a hardlink in downloads) are deleted, since Quarantine has the bytes.
    private async Task<string?> QuarantineVersionAsync(CopyVersionGroup group, CopyFile version)
    {
        var names = version.Names.Where(File.Exists).ToList();
        var primary = names[0];
        var identity = NativeHardlinks.GetIdentity(primary);
        var others = names.Skip(1).Where(name => NativeHardlinks.GetIdentity(name) is { } other && identity is { } first &&
                                                 other.VolumeSerialNumber == first.VolumeSerialNumber && other.FileIndex == first.FileIndex).ToList();

        var quarantined = await _quarantine!.QuarantineFileAsync(primary);

        await _history.AddRecordAsync(
            new HistoryRecord
            {
                ActionType = version.InLibrary ? HistoryActionType.DuplicateQuarantined : HistoryActionType.DownloadCopyRemoved,
                FileName = Path.GetFileName(primary),
                LibraryPath = version.InLibrary ? primary : string.Empty,
                DownloadPath = version.InLibrary ? string.Empty : primary,
                QuarantinePath = quarantined ?? string.Empty,
                SizeBytes = version.SizeBytes,
                Success = quarantined is not null,
                Message =
                    quarantined is not null
                        ? $"Another version of {group.DisplayTitle} moved to Quarantine" + (version.Quality.Length > 0 ? $" ({version.Quality})." : ".")
                        : "Couldn't move this version to Quarantine."
            });

        if (quarantined is null)
        {
            return "it couldn't be moved to Quarantine (open in another program?).";
        }

        _inventory.Forget(names);

        foreach (var name in others)
        {
            try
            {
                File.SetAttributes(name, File.GetAttributes(name) & ~FileAttributes.ReadOnly);
                File.Delete(name);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"Copies: couldn't delete the other name {name}: {exception.Message}");
            }
        }

        return null;
    }

    public void Ignore(CopyVersionGroup group, CopyFile version)
    {
        _ignored?.Add(
            new IgnoredItem
            {
                SourcePath = version.Path,
                Title = group.Title,
                Category =
                    group.MediaType switch
                    {
                        MediaType.TvEpisode or MediaType.TvSeason => IgnoredCategory.Tv,
                        MediaType.Book => IgnoredCategory.Book,
                        MediaType.Audiobook => IgnoredCategory.Audiobook,
                        MediaType.Music => IgnoredCategory.Music,
                        MediaType.Comic => IgnoredCategory.Comic,
                        _ => IgnoredCategory.Movie
                    },
                Author = group.Author,
                Year = group.Year,
                Season = group.Season,
                Episode = group.Episode,
                DriveProfileName = version.DriveName,
                IgnoredUtc = DateTime.UtcNow,
                Reason = "Marked not another version"
            });

        group.Versions.Remove(version);

        Forget(last =>
        {
            var stored = last.Versions.FirstOrDefault(candidate => candidate.Identity == group.Identity);

            stored?.Versions.RemoveAll(candidate => string.Equals(candidate.Path, version.Path, StringComparison.OrdinalIgnoreCase));
            last.Versions.RemoveAll(candidate => candidate.Versions.Count < 2 || !candidate.Versions.Any(other => other.InLibrary));
        });

        Save();
    }

    // -------------------------------------------------------------- helpers

    private static void Skip(CopiesActionResult result, string reason)
    {
        result.Skipped.Add(reason);

        AppLog.Info($"Copies: left alone - {reason}");
    }

    private void Forget(Action<CopiesScanResult> change)
    {
        if (_last is not null)
        {
            change(_last);
        }
    }

    private void Save()
    {
        if (_last is not null)
        {
            JsonFileStore.Save(_cachePath, _last);
        }
    }

    private static bool SameTime(DateTime actual, DateTime recorded) =>
        (actual - recorded).Duration() <= ModifiedTolerance;

    /// <summary>
    /// A quick look inside a file: <paramref name="samples"/> pieces spread
    /// from start to end, hashed. Two files of the same size with the same
    /// fingerprint are almost certainly the same; deleting still reads every byte.
    /// </summary>
    internal static async Task<string?> FingerprintAsync(string path, int samples, CancellationToken cancellationToken)
    {
        const int SampleSize = 64 * 1024;

        try
        {
            await using var stream =
                new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, SampleSize, FileOptions.Asynchronous);

            var length = stream.Length;
            var buffer = new byte[SampleSize];

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            for (var index = 0; index < samples; index++)
            {
                var offset = samples == 1 || length <= SampleSize ? 0 : (length - SampleSize) * index / (samples - 1);

                stream.Position = offset;

                var read = await stream.ReadAtLeastAsync(buffer, Math.Min(SampleSize, (int)Math.Min(length, SampleSize)), throwOnEndOfStream: false, cancellationToken);

                hash.AppendData(buffer, 0, read);
            }

            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The torrent using a path, whatever state it's in.</summary>
    /// <summary>
    /// The torrent seeding one of these names, or null. A torrent seeding a
    /// whole folder holds only the files it came with, not every file put
    /// in that folder since: its file list says which.
    /// </summary>
    private async Task<string?> SeedingTorrentAsync(
        IEnumerable<string> names,
        TorrentLookup lookup,
        Dictionary<string, HashSet<string>?> fileLists) =>
        (await SeedingTorrentRecordAsync(names, lookup, fileLists))?.Name;

    private async Task<(string Name, TorrentRecord Record)?> SeedingTorrentRecordAsync(
        IEnumerable<string> names,
        TorrentLookup lookup,
        Dictionary<string, HashSet<string>?> fileLists)
    {
        foreach (var name in names)
        {
            if (lookup.FindTorrent(name) is not { } found)
            {
                continue;
            }

            var hash = found.Record.TorrentHash;

            if (string.Equals(found.Root, Path.TrimEndingDirectorySeparator(name), StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(hash) ||
                string.IsNullOrWhiteSpace(found.Record.SavePath))
            {
                return (found.Name, found.Record);
            }

            if (!fileLists.TryGetValue(hash, out var files))
            {
                var listed = await _client.GetTorrentFilesAsync(hash);

                // No list: it can't be told, so it counts as seeding.
                files =
                    listed is { Count: > 0 }
                        ? listed
                            .Select(file => Path.GetFullPath(Path.Combine(found.Record.SavePath, file.RelativePath)))
                            .ToHashSet(StringComparer.OrdinalIgnoreCase)
                        : null;

                fileLists[hash] = files;
            }

            if (files is null || files.Contains(Path.GetFullPath(WithoutPartSuffix(name))))
            {
                return (found.Name, found.Record);
            }
        }

        return null;
    }

    // qBittorrent's name for a file it is still downloading, when "Append
    // .!qB extension to incomplete files" is on: "Film.mkv.!qB" is its
    // "Film.mkv".
    private const string PartSuffix = ".!qB";

    private static string WithoutPartSuffix(string path) =>
        path.EndsWith(PartSuffix, StringComparison.OrdinalIgnoreCase) ? path[..^PartSuffix.Length] : path;

    private sealed class TorrentLookup
    {
        private readonly Dictionary<string, (string Name, TorrentRecord Record)> _roots = new(StringComparer.OrdinalIgnoreCase);

        public TorrentLookup(IEnumerable<TorrentRecord> torrents)
        {
            foreach (var torrent in torrents)
            {
                var path =
                    !string.IsNullOrWhiteSpace(torrent.ContentPath) ? torrent.ContentPath
                    : !string.IsNullOrWhiteSpace(torrent.SavePath) && !string.IsNullOrWhiteSpace(torrent.Name) ? Path.Combine(torrent.SavePath, torrent.Name)
                    : string.Empty;

                try
                {
                    if (path.Length > 0)
                    {
                        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

                        _roots.TryAdd(root, (torrent.Name.Length > 0 ? torrent.Name : Path.GetFileName(root), torrent));
                    }
                }
                catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    // Not a path any of our files can be under.
                }
            }
        }

        // The path itself or any folder above it: a few lookups per file
        // rather than one comparison per torrent.
        public string? Find(string path) => FindTorrent(path)?.Name;

        /// <summary>The torrent whose file or folder this is in, and that file or folder.</summary>
        public (string Name, TorrentRecord Record, string Root)? FindTorrent(string path)
        {
            var current = Path.TrimEndingDirectorySeparator(WithoutPartSuffix(path));

            while (!string.IsNullOrEmpty(current))
            {
                if (_roots.TryGetValue(current, out var found))
                {
                    return (found.Name, found.Record, current);
                }

                var parent = Path.GetDirectoryName(current);

                if (parent is null || parent.Length >= current.Length)
                {
                    break;
                }

                current = Path.TrimEndingDirectorySeparator(parent);
            }

            return null;
        }
    }
}
