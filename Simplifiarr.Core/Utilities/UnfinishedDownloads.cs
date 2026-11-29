using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Utilities;

/// <summary>
/// The files and folders of torrents that haven't finished yet. Nothing in
/// them is offered for the library: Sonarr, Radarr and the rest import a
/// download once it completes, so it is only worth a look after that.
/// </summary>
public sealed class UnfinishedDownloads
{
    private readonly List<string> _roots;

    private UnfinishedDownloads(List<string> roots) => _roots = roots;

    public static UnfinishedDownloads None { get; } = new([]);

    public static UnfinishedDownloads From(IEnumerable<TorrentRecord>? torrents) =>
        new(
            (torrents ?? [])
                .Where(IsUnfinished)
                .Select(RootOf)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList());

    /// <summary>
    /// Still being fetched, checked or moved. A paused torrent that isn't
    /// complete counts too: its files aren't whole.
    /// </summary>
    public static bool IsUnfinished(TorrentRecord torrent) =>
        torrent.Progress < 0.9999 ||
        torrent.Status is TorrentStatus.Downloading
            or TorrentStatus.Preparing
            or TorrentStatus.Checking
            or TorrentStatus.Moving;

    public bool Contains(string path) =>
        _roots.Any(root => PathContainment.IsPathUnderRoot(path, root));

    private static string RootOf(TorrentRecord torrent)
    {
        if (!string.IsNullOrWhiteSpace(torrent.ContentPath))
        {
            return torrent.ContentPath.Replace('/', Path.DirectorySeparatorChar);
        }

        return string.IsNullOrWhiteSpace(torrent.SavePath) || string.IsNullOrWhiteSpace(torrent.Name)
            ? string.Empty
            : Path.Combine(torrent.SavePath.Replace('/', Path.DirectorySeparatorChar), torrent.Name);
    }
}
