namespace Simplifiarr.Core.Models;

/// <summary>Where a private torrent stands against its tracker's seeding rules.</summary>
public enum SeedCheckState
{
    /// <summary>Not seeding (stopped, queued or in error) before its rules are met: a hit-and-run is coming.</summary>
    AtRisk,

    /// <summary>Gone from the client before its rules were met.</summary>
    RemovedEarly,

    /// <summary>Its tracker refused it or said something other than a connection problem.</summary>
    TrackerProblem,

    /// <summary>Seeding, with time or ratio still to go.</summary>
    Seeding,

    /// <summary>Its rules are met: safe to remove whenever you like.</summary>
    Done,

    /// <summary>It has no seeding limit, no minimum for its tracker and no "done" tag, so there's nothing to check it against.</summary>
    NoRule
}

/// <summary>One private torrent checked against its rules.</summary>
public sealed class SeedCheckItem
{
    public string Hash { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>The tracker's host name, for grouping ("tracker.example.org").</summary>
    public string Tracker { get; set; } = string.Empty;

    public SeedCheckState State { get; set; }

    public TorrentStatus Status { get; set; }

    public double Ratio { get; set; }

    public TimeSpan SeedingTime { get; set; }

    public double? RatioLimit { get; set; }

    public TimeSpan? TimeLimit { get; set; }

    public bool LimitsNeedBoth { get; set; }

    /// <summary>The time limit is the minimum you set for its tracker, not a limit on the torrent.</summary>
    public bool FromTracker { get; set; }

    /// <summary>Seeding time still owed, when its rule is a time.</summary>
    public TimeSpan? TimeOwed { get; set; }

    /// <summary>Ratio still owed, when its rule is a ratio.</summary>
    public double? RatioOwed { get; set; }

    /// <summary>A short reason in plain words, or what the tracker said.</summary>
    public string Note { get; set; } = string.Empty;

    /// <summary>For a torrent removed early: when it was found gone.</summary>
    public DateTime? RemovedUtc { get; set; }
}

/// <summary>The least time a tracker wants each torrent seeded, as you set it.</summary>
/// <param name="Tracker">The tracker's domain ("example.org"), which covers its announce addresses too.</param>
public sealed record TrackerMinimum(string Tracker, TimeSpan Time);

/// <summary>What the seed check keeps between runs.</summary>
public sealed class SeedCheckStore
{
    /// <summary>
    /// Tags that mean a torrent's minimum is met even though it has no stop
    /// limit, for trackers you seed forever on ("Min Met").
    /// </summary>
    public List<string> DoneTags { get; set; } = [];

    /// <summary>Your minimum seed time for each tracker. None are built in: every user's trackers differ.</summary>
    public List<TrackerMinimum> Minimums { get; set; } = [];

    public DateTime? LastCheckUtc { get; set; }

    /// <summary>The last check's private torrents.</summary>
    public List<SeedCheckItem> Items { get; set; } = [];

    /// <summary>Torrents removed before their rules were met, until dismissed.</summary>
    public List<SeedCheckItem> Removed { get; set; } = [];

    /// <summary>How many public or unfinished torrents the last check left out.</summary>
    public int Skipped { get; set; }

    /// <summary>What went wrong the last time, or null.</summary>
    public string? Problem { get; set; }

    /// <summary>Your account on each tracker site, as last read.</summary>
    public List<TrackerSiteStatus> Sites { get; set; } = [];
}

/// <summary>The kinds of tracker site Simplifiarr can read your account from.</summary>
public enum TrackerSiteKind
{
    /// <summary>A UNIT3D site: an API key from your profile.</summary>
    Unit3d,

    /// <summary>A Gazelle site: an API key (token) from your profile's settings.</summary>
    Gazelle,

    /// <summary>DigitalCore: the uid and pass cookies from a logged-in browser.</summary>
    DigitalCore
}

/// <summary>
/// A tracker site and how to read your account there. Kept in its own file
/// (never in Settings or a support bundle) because it holds keys and cookies.
/// </summary>
public sealed class TrackerSite
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public TrackerSiteKind Kind { get; set; }

    /// <summary>The site's address, "https://tracker.example.org".</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>UNIT3D and Gazelle: the API key.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>DigitalCore: the uid cookie.</summary>
    public string CookieUid { get; set; } = string.Empty;

    /// <summary>DigitalCore: the pass cookie.</summary>
    public string CookiePass { get; set; } = string.Empty;
}

public sealed class TrackerSiteStore
{
    public List<TrackerSite> Sites { get; set; } = [];
}

/// <summary>Your account on a tracker site, as last read. Holds no secrets.</summary>
public sealed class TrackerSiteStatus
{
    public Guid SiteId { get; set; }

    public DateTime CheckedUtc { get; set; }

    /// <summary>Every hit-and-run the site has ever counted against you, or null when it didn't say. A rise is a new one.</summary>
    public int? HitAndRuns { get; set; }

    /// <summary>The hit-and-runs still standing, or null when the site only gives the all-time count.</summary>
    public int? ActiveHitAndRuns { get; set; }

    /// <summary>The count you last saw, so only a rise is warned about.</summary>
    public int? SeenHitAndRuns { get; set; }

    /// <summary>The site has warned you about hit-and-runs.</summary>
    public bool? HitAndRunWarned { get; set; }

    /// <summary>The site has given you a warning.</summary>
    public bool? Warned { get; set; }

    public double? Ratio { get; set; }

    /// <summary>Gazelle: the ratio you must keep.</summary>
    public double? RequiredRatio { get; set; }

    /// <summary>Below the ratio the site requires (Gazelle's ratio watch).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool OnRatioWatch => Ratio is { } ratio && RequiredRatio is > 0 and var required && ratio < required;

    /// <summary>How many torrents the site sees you seeding.</summary>
    public int? SeedingOnSite { get; set; }

    /// <summary>How many of its torrents qBittorrent is seeding.</summary>
    public int SeedingHere { get; set; }

    /// <summary>What went wrong reading it, or null.</summary>
    public string? Problem { get; set; }

    /// <summary>The warnings it has now were marked as seen.</summary>
    public bool SeenWarnings { get; set; }

    /// <summary>True when there's something to warn about: more hit-and-runs than you've seen, or a warning not yet seen.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NeedsAttention =>
        Problem is null &&
        (HitAndRuns is { } count && count > (SeenHitAndRuns ?? 0) || !SeenWarnings && HasWarning);

    /// <summary>A warning on the account, or ratio watch.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasWarning => HitAndRunWarned == true || Warned == true || OnRatioWatch;
}
