namespace Simplifiarr.Core.Models;

/// <summary>A published Simplifiarr release on GitHub.</summary>
public record ReleaseInfo(
    string Version,
    string Name,
    string Notes,
    string PageUrl,
    DateTime? PublishedUtc,
    string? SetupUrl,
    string? SetupName,
    long SetupBytes,
    string? ChecksumsUrl);

/// <summary>Which versions the Updates page offers.</summary>
public static class UpdateChannels
{
    /// <summary>Published releases only.</summary>
    public const string Stable = "stable";

    /// <summary>A build of every change as it's made: the "nightly" pre-release, when it's newer.</summary>
    public const string Nightly = "nightly";
}

/// <summary>What Updates remembers between restarts (updates.json).</summary>
public class UpdateState
{
    /// <summary>Look on GitHub for a new version twice a day.</summary>
    public bool CheckAutomatically { get; set; } = true;

    /// <summary>Install a new version by itself at <see cref="InstallTime"/>.</summary>
    public bool InstallAutomatically { get; set; }

    /// <summary>Local time, "HH:mm".</summary>
    public string InstallTime { get; set; } = "04:00";

    public DateTime? LastCheckedUtc { get; set; }

    /// <summary>Which versions are offered: one of <see cref="UpdateChannels"/>.</summary>
    public string Channel { get; set; } = UpdateChannels.Stable;

    /// <summary>The version on offer: the newest release, or on Nightly the nightly build when that's newer.</summary>
    public ReleaseInfo? Latest { get; set; }

    public string? LastError { get; set; }

    /// <summary>The newest nightly build, whatever the channel: what's changed since the last release.</summary>
    public ReleaseInfo? Nightly { get; set; }

    /// <summary>Recent published releases, newest first, for the update log.</summary>
    public List<ReleaseInfo> History { get; set; } = [];

    /// <summary>The version an update was last started for, and when.</summary>
    public string? InstallingVersion { get; set; }

    public DateTime? InstallStartedUtc { get; set; }

    /// <summary>The version that was running when that update started.</summary>
    public string? InstallFromVersion { get; set; }
}

/// <summary>How Simplifiarr is running, and so whether it can update itself.</summary>
public record InstallInfo(
    bool CanUpdateItself,
    string? WhyNot,
    string? ServiceName,
    string? InstallFolder);
