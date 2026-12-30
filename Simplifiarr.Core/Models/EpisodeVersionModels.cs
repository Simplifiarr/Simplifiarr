namespace Simplifiarr.Core.Models;

/// <summary>Another copy of an episode, and the name that puts it with Sonarr's file.</summary>
/// <param name="Beside">Sonarr's file of the same episode, which stays as it is.</param>
public sealed record EpisodeVersionMove(string Path, string NewPath, string Beside);

/// <summary>A season with copies Jellyfin can't put together the way they are named and kept now.</summary>
public sealed record SeasonVersions(int SeriesId, string Show, int Season, IReadOnlyList<EpisodeVersionMove> Moves)
{
    /// <summary>The same only when every move is the same: what was confirmed is what is done.</summary>
    public string Key => $"{SeriesId}|{Season}|" + string.Join("|", Moves.Select(move => $"{move.Path}>{move.NewPath}"));
}

/// <summary>A copy that is left alone, and why.</summary>
public sealed record EpisodeVersionLeft(string Show, string Path, string Why);

public sealed class EpisodeVersionsResult
{
    public DateTime CheckedUtc { get; set; } = DateTime.UtcNow;

    public bool SonarrIsSetUp { get; set; }

    public int ShowsChecked { get; set; }

    /// <summary>Jellyfin's version; null when it couldn't be asked.</summary>
    public string? JellyfinVersion { get; set; }

    public List<SeasonVersions> Seasons { get; set; } = [];

    public List<EpisodeVersionLeft> Left { get; set; } = [];

    /// <summary>What couldn't be asked or read, in words.</summary>
    public List<string> Problems { get; set; } = [];

    /// <summary>Jellyfin puts the versions of an episode together since 12.0. Null when its version isn't known.</summary>
    public bool? JellyfinMerges =>
        int.TryParse(JellyfinVersion?.Split('.')[0], out var major) ? major >= 12 : null;
}

/// <summary>What was renamed, kept in History so it can be undone.</summary>
public sealed record EpisodeVersionsMoved(string Show, int Season, IReadOnlyList<EpisodeRename> Renamed);

public sealed record EpisodeVersionsOutcome(bool Succeeded, string Message);
