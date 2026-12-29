namespace Simplifiarr.Core.Models;

/// <summary>An episode as Sonarr has it. FileId is 0 when it has no file.</summary>
public sealed record SonarrMatchEpisode(int Id, int Season, int Number, string Title, int FileId, int RuntimeMinutes, bool Aired);

/// <summary>A file as Sonarr has it. Length is null when Sonarr hasn't measured it.</summary>
public sealed record SonarrMatchFile(int Id, int Season, string RelativePath, string Path, long SizeBytes, TimeSpan? Length);

/// <summary>A show in Sonarr, and which of its files is matched to which episodes.</summary>
public sealed record SonarrMatchShow(
    int Id,
    string Title,
    string Folder,
    IReadOnlyList<SonarrMatchFile> Files,
    IReadOnlyList<SonarrMatchEpisode> Episodes);

/// <summary>One file's match in Sonarr, now and after the fix.</summary>
public sealed record DoubleEpisodeChange(
    string RelativePath,
    string Before,
    string After,
    IReadOnlyList<int> BeforeIds,
    IReadOnlyList<int> AfterIds);

/// <summary>Two episodes a long file may hold, and every match that would change with it.</summary>
/// <param name="Changes">The long file first, then each later file that moves up by one.</param>
/// <param name="Why">What speaks for it.</param>
/// <param name="Caution">What speaks against it; null when nothing does.</param>
public sealed record DoubleEpisodeOption(
    string Label,
    IReadOnlyList<DoubleEpisodeChange> Changes,
    IReadOnlyList<string> Why,
    string? Caution)
{
    /// <summary>The show's other copies of these episodes, which Sonarr doesn't know.</summary>
    public IReadOnlyList<EpisodeVersion> Versions { get; init; } = [];

    /// <summary>What couldn't be looked at for other copies; null when everything was.</summary>
    public string? VersionsNote { get; init; }

    /// <summary>The same only when the other copies are the same too.</summary>
    public string VersionsKey =>
        string.Join("|", Versions.Select(version => $"{version.Id}:{version.State}:{string.Join(",", version.Renames.Select(rename => $"{rename.Path}>{rename.NewPath}"))}"));

    /// <summary>The same only when every change is the same: what was confirmed is what is done.</summary>
    public string Key =>
        string.Join("|", Changes.Select(change => $"{change.RelativePath}:{string.Join(",", change.BeforeIds)}>{string.Join(",", change.AfterIds)}"));
}

public enum EpisodeVersionState
{
    /// <summary>Has the double too, under the same numbers: it has to change along.</summary>
    Moves,

    /// <summary>Its numbers are right as they are.</summary>
    Stays,

    /// <summary>Can't be told from its files: for you to say.</summary>
    Unsure,

    /// <summary>Its files don't fit the change at all.</summary>
    Blocked
}

/// <summary>A file, or folder beside it, and its new name.</summary>
public sealed record EpisodeRename(string Path, string NewPath);

/// <summary>
/// Another copy of a season's episodes, such as one from DVD next to one
/// from the web. Sonarr has one file for each episode, so it knows nothing
/// of these, while Jellyfin puts copies together by the numbers in their names.
/// </summary>
/// <param name="Example">One of its files, to know it by.</param>
/// <param name="Renames">Its videos that would change, if it changes along.</param>
public sealed record EpisodeVersion(
    string Id,
    string Folder,
    string Example,
    int Files,
    EpisodeVersionState State,
    string Why,
    IReadOnlyList<EpisodeRename> Renames);

/// <summary>A file matched to one episode that is about as long as two.</summary>
public sealed record DoubleEpisode
{
    public int SeriesId { get; init; }

    public string Show { get; init; } = string.Empty;

    public int Season { get; init; }

    /// <summary>What it is matched to now: "S03E17 - The Lighthouse".</summary>
    public string Matched { get; init; } = string.Empty;

    public string RelativePath { get; init; } = string.Empty;

    public long SizeBytes { get; init; }

    public int Minutes { get; init; }

    /// <summary>How long the show's other episodes usually are.</summary>
    public int UsualMinutes { get; init; }

    /// <summary>The best guess first. Empty when no second episode fits.</summary>
    public IReadOnlyList<DoubleEpisodeOption> Options { get; init; } = [];

    /// <summary>Why it is probably one long episode after all; null when it is probably two.</summary>
    public string? ProbablyOne { get; init; }

    /// <summary>You said it is one episode.</summary>
    public bool Kept { get; init; }

    /// <summary>Stays the same when the file is renamed.</summary>
    public string Key => $"{SeriesId}:{SizeBytes}";
}

/// <summary>
/// A season with a double episode where the numbers in the file names aren't
/// the ones Sonarr has. Jellyfin goes by the names.
/// </summary>
public sealed record OldEpisodeNames(int SeriesId, string Show, int Season, IReadOnlyList<OldEpisodeName> Files);

public sealed record OldEpisodeName(string RelativePath, string Matched);

public sealed class DoubleEpisodesResult
{
    public DateTime CheckedUtc { get; set; } = DateTime.UtcNow;

    public bool SonarrIsSetUp { get; set; }

    /// <summary>Whether Sonarr's Rename Episodes is on; null when it couldn't be asked.</summary>
    public bool? SonarrRenames { get; set; }

    public int ShowsChecked { get; set; }

    /// <summary>Shows whose files Sonarr has no lengths for.</summary>
    public List<string> NoLengths { get; set; } = [];

    public List<DoubleEpisode> Found { get; set; } = [];

    public List<OldEpisodeNames> OldNames { get; set; } = [];

    /// <summary>What couldn't be asked, in words.</summary>
    public List<string> Problems { get; set; } = [];
}

/// <summary>What a fix changed, kept in History so it can be undone.</summary>
public sealed record DoubleEpisodeFix(int SeriesId, string Show, int Season, IReadOnlyList<DoubleEpisodeChange> Changes)
{
    /// <summary>What was renamed of the other copies.</summary>
    public IReadOnlyList<EpisodeRename> Renamed { get; init; } = [];
}

public sealed record DoubleEpisodeOutcome(bool Succeeded, string Message);
