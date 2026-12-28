namespace Simplifiarr.Core.Models;

/// <summary>
/// Where a torrent client saves: its default folder, and each category's
/// own folder (empty when the category uses the default folder plus its name;
/// one without a drive is under the default folder).
/// </summary>
public sealed record TorrentClientLayout(string DefaultSavePath, IReadOnlyDictionary<string, string> Categories)
{
    /// <summary>New torrents go to the default folder whatever their category, so its folder decides nothing.</summary>
    public bool IgnoresCategoryFolders { get; init; }

    /// <summary>A torrent given another category is moved to that category's folder.</summary>
    public bool MovesWithCategory { get; init; }

    /// <summary>The folder a category's torrents are saved to.</summary>
    public string FolderOf(string? category) =>
        string.IsNullOrWhiteSpace(category) || !Categories.TryGetValue(category, out var path)
            ? DefaultSavePath
            : string.IsNullOrWhiteSpace(path)
                ? UnderParent(category)
                : System.IO.Path.Combine(DefaultSavePath, path.Replace('/', System.IO.Path.DirectorySeparatorChar));

    // "tv/anime" is in the folder "tv" has, when there is such a category.
    private string UnderParent(string category)
    {
        var slash = category.LastIndexOf('/');

        return slash > 0 && Categories.ContainsKey(category[..slash])
            ? System.IO.Path.Combine(FolderOf(category[..slash]), category[(slash + 1)..])
            : System.IO.Path.Combine(DefaultSavePath, category);
    }
}

public class TorrentRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string TorrentHash { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Category { get; set; } = string.Empty;

    public string SavePath { get; set; } = string.Empty;

    public string ContentPath { get; set; } = string.Empty;

    /// <summary>The client's own word for the state, for showing and logs.</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>The state in Simplifiarr's words, the same for every client.</summary>
    public TorrentStatus Status { get; set; }

    public long SizeBytes { get; set; }

    /// <summary>How much of the torrent is on disk and verified, from 0 to 1.</summary>
    public double Progress { get; set; }

    /// <summary>The client's current tracker URL for this torrent (may be empty).</summary>
    public string Tracker { get; set; } = string.Empty;

    /// <summary>v1 / v2 info-hashes (hybrid torrents have both; blank if the client doesn't report them).</summary>
    public string InfoHashV1 { get; set; } = string.Empty;

    public string InfoHashV2 { get; set; } = string.Empty;

    /// <summary>Seeders connected right now, and in the whole swarm.</summary>
    public int SeedsConnected { get; set; }

    public int SeedsInSwarm { get; set; }

    /// <summary>Leechers connected right now, and in the whole swarm.</summary>
    public int LeechersConnected { get; set; }

    public int LeechersInSwarm { get; set; }

    /// <summary>Bytes per second.</summary>
    public long DownloadSpeed { get; set; }

    /// <summary>Time left to finish; null when unknown.</summary>
    public TimeSpan? TimeLeft { get; set; }

    /// <summary>Uploaded divided by downloaded.</summary>
    public double Ratio { get; set; }

    /// <summary>How long it has seeded in total.</summary>
    public TimeSpan SeedingTime { get; set; }

    /// <summary>The ratio it stops seeding at, or null when it has none.</summary>
    public double? SeedRatioLimit { get; set; }

    /// <summary>How long it seeds before it stops, or null when there's no limit.</summary>
    public TimeSpan? SeedTimeLimit { get; set; }

    /// <summary>
    /// About how long until it stops seeding by itself: the client's own
    /// estimate while it seeds, else what's left of its time limit. Null
    /// when it has no limit (it seeds until it's stopped).
    /// </summary>
    public TimeSpan? SeedingLeft =>
        Status == TorrentStatus.Seeding && TimeLeft is { } estimate ? estimate
        : SeedTimeLimit is { } limit ? limit > SeedingTime ? limit - SeedingTime : TimeSpan.Zero
        : null;

    /// <summary>The client's tags, comma separated.</summary>
    public string Tags { get; set; } = string.Empty;

    /// <summary>True for a private tracker's torrent, null when the client doesn't say.</summary>
    public bool? IsPrivate { get; set; }

    /// <summary>
    /// Whether both limits must be reached before it stops (qBittorrent's
    /// "MatchAll"), rather than either one.
    /// </summary>
    public bool LimitsNeedBoth { get; set; }
}

/// <summary>One of a torrent's trackers, as the client last heard from it.</summary>
/// <param name="Working">False when the tracker didn't answer or refused the torrent.</param>
/// <param name="Message">What the tracker (or the connection) last said; may be empty.</param>
public sealed record TorrentTracker(string Url, bool Working, string Message);
