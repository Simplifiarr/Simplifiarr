namespace Simplifiarr.Core.Models;

/// <summary>
/// A release Sonarr or Radarr fetched or imported for a title: the name it
/// had on the tracker, and the torrent it came in when they know.
/// </summary>
/// <param name="Folder">The film's or show's folder in the library.</param>
/// <param name="Season">For a show, the season it was for; null for a film or when unknown.</param>
/// <param name="ReleaseName">The release's own name, as the tracker had it.</param>
/// <param name="TorrentHash">The torrent's hash, upper or lower case; null when not a torrent.</param>
/// <param name="Indexer">Where it was found, as the Arr names it.</param>
/// <param name="WhenUtc">When it happened.</param>
public sealed record ArrGrab(string Folder, int? Season, string ReleaseName, string? TorrentHash, string? Indexer, DateTime WhenUtc);
