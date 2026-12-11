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

    /// <summary>It has no seeding limit and no "done" tag, so there's nothing to check it against.</summary>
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

    /// <summary>Seeding time still owed, when its rule is a time.</summary>
    public TimeSpan? TimeOwed { get; set; }

    /// <summary>Ratio still owed, when its rule is a ratio.</summary>
    public double? RatioOwed { get; set; }

    /// <summary>A short reason in plain words, or what the tracker said.</summary>
    public string Note { get; set; } = string.Empty;

    /// <summary>For a torrent removed early: when it was found gone.</summary>
    public DateTime? RemovedUtc { get; set; }
}

/// <summary>What the seed check keeps between runs.</summary>
public sealed class SeedCheckStore
{
    /// <summary>
    /// Tags that mean a torrent's minimum is met even though it has no stop
    /// limit, for trackers you seed forever on ("Min Met").
    /// </summary>
    public List<string> DoneTags { get; set; } = [];

    public DateTime? LastCheckUtc { get; set; }

    /// <summary>The last check's private torrents.</summary>
    public List<SeedCheckItem> Items { get; set; } = [];

    /// <summary>Torrents removed before their rules were met, until dismissed.</summary>
    public List<SeedCheckItem> Removed { get; set; } = [];

    /// <summary>How many public or unfinished torrents the last check left out.</summary>
    public int Skipped { get; set; }

    /// <summary>What went wrong the last time, or null.</summary>
    public string? Problem { get; set; }
}
