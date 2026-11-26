namespace Simplifiarr.Core.Models;

/// <summary>
/// One file of a torrent as the client lists it: its path relative to the
/// torrent's save folder (including the torrent's own folder, if it has
/// one), its size, and how much of it the client has (1 = all of it).
/// </summary>
public sealed record TorrentContentFile(
    string RelativePath,
    long SizeBytes,
    double Progress = 1);
