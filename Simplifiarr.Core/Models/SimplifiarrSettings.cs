using System.Text.Json.Serialization;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Models;

public class SimplifiarrSettings
{
    [JsonConverter(typeof(JsonStringEnumConverter<TorrentClientKind>))]
    public TorrentClientKind TorrentClient { get; set; } =
        TorrentClientKind.QBittorrent;

    public string TorrentClientUrl { get; set; } =
        "http://localhost:8080";

    /// <summary>Blank when the client doesn't ask for a login.</summary>
    public string TorrentClientUsername { get; set; } =
        string.Empty;

    public string TorrentClientPassword { get; set; } =
        string.Empty;

    /// <summary>
    /// The address's old name, from before other clients were planned.
    /// Read from older settings files and carried over; never written.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QbittorrentUrl
    {
        get => null;
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                TorrentClientUrl = value;
            }
        }
    }

    public string RadarrUrl { get; set; } =
        "http://localhost:7878";

    public string RadarrApiKey { get; set; } =
        string.Empty;

    public string SonarrUrl { get; set; } =
        "http://localhost:8989";

    public string SonarrApiKey { get; set; } =
        string.Empty;

    public string ProwlarrUrl { get; set; } =
        "http://localhost:9696";

    public string ProwlarrApiKey { get; set; } =
        string.Empty;

    /// <summary>Jellyseerr or Overseerr: who asked for each title.</summary>
    public string SeerrUrl { get; set; } =
        "http://localhost:5055";

    public string SeerrApiKey { get; set; } =
        string.Empty;

    /// <summary>
    /// Storage suggests reviewing a title nobody has watched once it has
    /// been on the server this many months.
    /// </summary>
    public int StorageUnwatchedMonths { get; set; } = 6;

    public string JellyfinUrl { get; set; } =
        "http://localhost:8096";

    public string JellyfinApiKey { get; set; } =
        string.Empty;

    /// <summary>
    /// A personal fanart.tv API key. Optional: with it, the Posters page
    /// also offers fanart.tv's posters.
    /// </summary>
    public string FanartApiKey { get; set; } =
        string.Empty;

    /// <summary>
    /// A TMDB API key (v3) or read access token (v4), for the Metadata
    /// Fixer's movies. Free from a TMDB account's API settings.
    /// </summary>
    public string TmdbApiKey { get; set; } =
        string.Empty;

    /// <summary>
    /// A TheTVDB v4 API key, for the Metadata Fixer's TV. With a user-
    /// supported key, the subscriber PIN goes with it.
    /// </summary>
    public string TvdbApiKey { get; set; } =
        string.Empty;

    /// <summary>
    /// A Google Books API key (free), for the Metadata Fixer's Books.
    /// Without one, Google Books shares a small daily allowance with
    /// everyone else and is often unavailable.
    /// </summary>
    public string GoogleBooksApiKey { get; set; } =
        string.Empty;

    /// <summary>
    /// A Hardcover (hardcover.app) API token (free), for the Metadata
    /// Fixer's Books: series numbers and how many books a series has.
    /// Make it with only the "read:catalog" permission.
    /// </summary>
    public string HardcoverApiToken { get; set; } =
        string.Empty;

    /// <summary>
    /// Shows the power-user tools in the menu: Cross-Seed, Torrent
    /// Rebuilder, Size Reduction and Rolling. Off for a new install; on for
    /// one from before this switch, so nothing disappears on an update.
    /// The pages still open from their address either way.
    /// </summary>
    public bool ShowAdvancedTools { get; set; } = true;

    /// <summary>
    /// An OMDb API key (free for 1,000 lookups a day), for IMDb's details
    /// on the Metadata Fixer's TV and movies when TMDB and TVDB miss.
    /// </summary>
    public string OmdbApiKey { get; set; } =
        string.Empty;

    /// <summary>
    /// An AcoustID application key (free for non-commercial use), so the
    /// Metadata Fixer can know a track by its sound where its name fails.
    /// </summary>
    public string AcoustIdApiKey { get; set; } =
        string.Empty;

    /// <summary>An AcoustID user key: AcoustID asks for one as well from 2027.</summary>
    public string AcoustIdUserKey { get; set; } =
        string.Empty;

    /// <summary>
    /// Each music check listens to every track, not only the ones names
    /// couldn't settle: a track that sounds like another song than its tags
    /// say is listed. Each track is still listened to once.
    /// </summary>
    public bool ListenToEveryTrack { get; set; }

    /// <summary>
    /// Music fixes are written into the files' own tags. Off (the default),
    /// they go to Jellyfin instead and the files stay byte for byte the same,
    /// so torrents can still be seeded and rebuilt from them.
    /// </summary>
    public bool MusicTagsInFiles { get; set; }

    /// <summary>
    /// The OMDb key has the Poster API (a Patreon tier): its pictures are
    /// offered on Posters, and used when IMDb's own copy can't be fetched.
    /// </summary>
    public bool OmdbPosterApi { get; set; }

    /// <summary>"Don't show again" was ticked on Metadata's work-in-progress notice.</summary>
    public bool MetadataNoticeHidden { get; set; }

    /// <summary>Lidarr, so moving an artist's folder tells Lidarr where it went.</summary>
    public string LidarrUrl { get; set; } =
        string.Empty;

    public string LidarrApiKey { get; set; } =
        string.Empty;

    public string TvdbPin { get; set; } =
        string.Empty;

    /// <summary>
    /// A client registered at AniDB (its name and version), for anime. AniDB
    /// bans clients that ask too often, so it's asked at most every 2 seconds.
    /// </summary>
    public string AniDbClientName { get; set; } =
        string.Empty;

    public int AniDbClientVersion { get; set; } = 1;

    /// <summary>The language metadata is looked up in, like "en-US".</summary>
    public string MetadataLanguage { get; set; } = "en-US";

    /// <summary>Libraries of your own (Holiday, Music videos...), each given folders per drive.</summary>
    public List<CustomLibrary> CustomLibraries { get; set; } = [];

    /// <summary>
    /// Every drive entry the tools scan: the real ones, plus one made for
    /// each custom library on each drive that has a folder for it. Storage
    /// and anything about a drive's space use <see cref="DriveProfiles"/>.
    /// </summary>
    public List<DriveProfile> ScanProfiles()
    {
        var all = new List<DriveProfile>(DriveProfiles);

        foreach (var drive in DriveProfiles)
        {
            foreach (var library in CustomLibraries)
            {
                if (!drive.CustomFolders.TryGetValue(library.Id, out var folders) ||
                    string.IsNullOrWhiteSpace(folders.LibraryPath))
                {
                    continue;
                }

                var downloads = folders.DownloadPath ?? string.Empty;

                all.Add(new DriveProfile
                {
                    Name = $"{drive.Name} · {library.Name}",
                    DriveRoot = drive.DriveRoot,
                    Enabled = drive.Enabled,
                    IsCustomLibrary = true,
                    ParentName = drive.Name,
                    DownloadPath = downloads,
                    SeedOnlyPath = drive.SeedOnlyPath,
                    PreserveOriginalFileName = drive.PreserveOriginalFileName,
                    MovieLibraryPath = library.Kind == CustomLibraryKind.Movies ? folders.LibraryPath : string.Empty,
                    MovieDownloadPath = library.Kind == CustomLibraryKind.Movies ? downloads : string.Empty,
                    TvLibraryPath = library.Kind == CustomLibraryKind.Tv ? folders.LibraryPath : string.Empty,
                    TvDownloadPath = library.Kind == CustomLibraryKind.Tv ? downloads : string.Empty,
                    VideoLibraryPath = library.Kind == CustomLibraryKind.Videos ? folders.LibraryPath : string.Empty,
                    VideoDownloadPath = library.Kind == CustomLibraryKind.Videos ? downloads : string.Empty
                });
            }
        }

        return all;
    }

    /// <summary>
    /// The entries one drive covers: the drive itself and its custom
    /// libraries (every drive's, when <paramref name="driveName"/> is blank).
    /// Turned-off drives are left out.
    /// </summary>
    public List<DriveProfile> ProfilesFor(string? driveName) =>
        ScanProfiles()
            .Where(profile => profile.Enabled)
            .Where(profile =>
                string.IsNullOrWhiteSpace(driveName) ||
                string.Equals(profile.Name, driveName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(profile.ParentName, driveName, StringComparison.OrdinalIgnoreCase))
            .ToList();

    /// <summary>The real drive an entry is on: results are listed under it.</summary>
    public static string DriveOf(DriveProfile profile) =>
        profile.IsCustomLibrary ? profile.ParentName : profile.Name;

    /// <summary>How each Metadata Fixer tab fills its fields.</summary>
    public MetadataRules MetadataRules { get; set; } = new();

    /// <summary>
    /// The kinds of picture the Posters page offers (Jellyfin's names:
    /// "Primary", "Backdrop", "Logo"...). Set on the Posters page.
    /// </summary>
    public List<string> PictureTypes { get; set; } =
        [.. Models.PictureTypes.Defaults];

    /// <summary>
    /// The Windows account the media server runs as, for checking it can
    /// read library files. Blank: found from the Jellyfin, Emby or Plex
    /// Windows service.
    /// </summary>
    public string MediaServerAccount { get; set; } =
        string.Empty;

    /// <summary>
    /// Where 7z.exe is (the file or its folder), for unpacking packed
    /// releases. Blank: looked for in the usual 7-Zip install locations.
    /// </summary>
    public string SevenZipPath { get; set; } =
        string.Empty;

    /// <summary>
    /// Where ffprobe.exe is (the file or its folder). Leave blank to have
    /// Simplifiarr look in the usual install locations itself.
    /// </summary>
    public string FfprobePath { get; set; } =
        string.Empty;

    public string QuarantinePath { get; set; } =
        AppPaths.DefaultQuarantinePath;

    public string HistoryPath { get; set; } =
        AppPaths.DefaultHistoryFile;

    public string CrossSeedTorrentStoragePath { get; set; } =
        AppPaths.DefaultCrossSeedTorrentPath;

    public List<DriveProfile> DriveProfiles { get; set; } =
        [];

    /// <summary>When Scan runs by itself. Off by default.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<AutoScanMode>))]
    public AutoScanMode AutoScan { get; set; } =
        AutoScanMode.Off;

    /// <summary>For <see cref="AutoScanMode.EveryHours"/>.</summary>
    public int AutoScanEveryHours { get; set; } = 6;

    /// <summary>For <see cref="AutoScanMode.Daily"/>: local time, "HH:mm".</summary>
    public string AutoScanDailyTime { get; set; } = "03:00";

    /// <summary>
    /// After an automatic scan, also search the indexers for cross-seeds.
    /// Nothing is added to the torrent client without you.
    /// </summary>
    public bool AutoScanCrossSeed { get; set; }

    /// <summary>Prowlarr indexers cross-seed searches ask. Empty means all of them.</summary>
    public List<int> CrossSeedIndexerIds { get; set; } = [];

    /// <summary>Every tracker was unticked: cross-seeds aren't searched for at all (an empty list alone means all).</summary>
    public bool CrossSeedNoTrackers { get; set; }

    /// <summary>
    /// How often cross-seeds are searched for by themselves, in hours; 0 is
    /// never. With <see cref="AutoScanCrossSeed"/> from before, a day.
    /// </summary>
    public int CrossSeedEveryHours { get; set; }

    /// <summary>A search by itself skips torrents searched within this many days.</summary>
    public int CrossSeedSkipRecentDays { get; set; } = 7;

    /// <summary>
    /// A torrent still counts when it has small files you haven't got (an
    /// .nfo, subtitles): they're downloaded from its tracker once it starts.
    /// </summary>
    public bool CrossSeedAllowExtras { get; set; } = true;

    /// <summary>A search by itself adds what it proves for a new tracker, stopped.</summary>
    public bool CrossSeedAutoAdd { get; set; }

    /// <summary>
    /// A whole-library search stopped by a restart, or by trackers that
    /// stopped answering, carries on by itself (after an hour for trackers).
    /// One you paused waits for you.
    /// </summary>
    public bool CrossSeedLibraryAutoResume { get; set; }

    [JsonIgnore]
    public int CrossSeedEffectiveHours =>
        CrossSeedEveryHours > 0 ? CrossSeedEveryHours : AutoScanCrossSeed ? 24 : 0;

    /// <summary>
    /// A protected drive starts moving titles off above this used
    /// percentage, unless the drive has its own.
    /// </summary>
    public int StorageFullAtPercent { get; set; } = 90;

    /// <summary>
    /// Titles bigger than this (GB) are never suggested to move: they are
    /// left to move by hand, or to shrink with Size Reduction. 0: no limit.
    /// </summary>
    public int StorageLargestToMoveGb { get; set; } = 100;

    /// <summary>
    /// Titles added or changed within this many days are never suggested
    /// to move: a new episode may still be arriving, and new things are
    /// what people watch. 0: no wait.
    /// </summary>
    public int StorageRecentDays { get; set; } = 14;

    /// <summary>
    /// The rules Storage's plan follows (all of them unless you untick
    /// some on the Storage page). Automatic moves always follow all of them.
    /// </summary>
    public StoragePlanRules StoragePlanRules { get; set; } = StoragePlanRules.All;

    /// <summary>
    /// The drive entry new downloads land on, or blank when each drive has
    /// its own downloads. When set, that drive is the one kept clear: its
    /// finished titles move to the other drives as it fills, and nothing is
    /// moved onto it. Every other drive is an overflow drive. Shows still
    /// airing stay on it, so their new episodes keep being hardlinked.
    /// </summary>
    public string DownloadsDrive { get; set; } = string.Empty;

    /// <summary>
    /// After an automatic scan, queue the suggested moves by itself. Off
    /// by default.
    /// </summary>
    public bool StorageAutoMove { get; set; }

    /// <summary>
    /// After each scan, fix the lost titles that are certain by itself. Off
    /// by default. Set on the Folder Fixer page.
    /// </summary>
    public bool FixLostTitles { get; set; }

    /// <summary>
    /// Detailed logging (every call to the other apps, every decision) is
    /// on until then. It turns itself off so the log doesn't grow for ever.
    /// </summary>
    public DateTime? DetailedLoggingUntilUtc { get; set; }

    /// <summary>What Music converts to unless you pick otherwise.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<MusicConvertFormat>))]
    public MusicConvertFormat MusicConvertFormat { get; set; } = MusicConvertFormat.Mp3V0;

    /// <summary>What happens to the original when Music converts a track, unless you pick otherwise.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<MusicConvertMode>))]
    public MusicConvertMode MusicConvertMode { get; set; } = MusicConvertMode.OtherFolder;

    /// <summary>Where "save the new file in another folder" writes, in the same Artist\Album layout.</summary>
    public string MusicConvertOutputFolder { get; set; } = string.Empty;

    /// <summary>
    /// When replacing originals, leave seeding tracks out of the list: they
    /// can't be replaced without breaking the torrent.
    /// </summary>
    public bool MusicConvertHideSeeding { get; set; } = true;

    /// <summary>When Size Reduction searches the indexers by itself. Off by default.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<AutoScanMode>))]
    public AutoScanMode SizeReductionAuto { get; set; } =
        AutoScanMode.Off;

    /// <summary>For <see cref="AutoScanMode.EveryHours"/>; a week by default.</summary>
    public int SizeReductionEveryHours { get; set; } = 24 * 7;

    /// <summary>For <see cref="AutoScanMode.Daily"/>: local time, "HH:mm".</summary>
    public string SizeReductionDailyTime { get; set; } = "04:00";

    /// <summary>Drive entries searched automatically; empty means all of them.</summary>
    public List<string> SizeReductionDrives { get; set; } = [];

    /// <summary>
    /// Swap a finished Size Reduction download in by itself. Off: it waits
    /// for Swap now.
    /// </summary>
    public bool SizeReductionAutoSwap { get; set; }

    /// <summary>
    /// Which smaller releases Size Reduction offers, and what has been
    /// ignored. Set on the Size Reduction page.
    /// </summary>
    public EncodeRules SizeReductionRules { get; set; } = new();

    /// <summary>What Junk Cleanup looks for. Set on the Junk page.</summary>
    public JunkRules Junk { get; set; } = new();
}

public enum AutoScanMode
{
    Off,
    EveryHours,
    Daily
}