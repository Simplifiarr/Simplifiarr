using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Utilities;

/// <summary>
/// The files and folders of torrents that haven't finished yet. Nothing in
/// them is offered for the library: Sonarr, Radarr and the rest import a
/// download once it completes, so it is only worth a look after that. The
/// one exception: a file of a pack still downloading that is itself whole
/// (a finished film of a collection) when the client says so.
/// </summary>
public sealed class UnfinishedDownloads
{
    private readonly List<string> _roots;

    private readonly HashSet<string> _whole;

    private UnfinishedDownloads(List<string> roots, HashSet<string>? whole = null)
    {
        _roots = roots;
        _whole = whole ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public static UnfinishedDownloads None { get; } = new([]);

    /// <summary>
    /// As <see cref="From"/>, but asks the client which files of each pack
    /// still downloading are already whole, so those can be offered now.
    /// A torrent being checked or moved is held back whole.
    /// </summary>
    public static async Task<UnfinishedDownloads> FromAsync(IEnumerable<TorrentRecord>? torrents, Services.ITorrentClient client)
    {
        var unfinished = (torrents ?? []).Where(IsUnfinished).ToList();
        var whole = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var torrent in unfinished)
        {
            if (torrent.Status is TorrentStatus.Checking or TorrentStatus.Moving or TorrentStatus.Preparing ||
                string.IsNullOrWhiteSpace(torrent.SavePath) ||
                string.IsNullOrWhiteSpace(torrent.TorrentHash) ||
                // A single file is whole only when the torrent is.
                File.Exists(RootOf(torrent)))
            {
                continue;
            }

            var files = await client.GetTorrentFilesAsync(torrent.TorrentHash);

            foreach (var file in files ?? [])
            {
                if (file.Progress >= 1 && file.SizeBytes > 0)
                {
                    whole.Add(Path.GetFullPath(Path.Combine(torrent.SavePath.Replace('/', Path.DirectorySeparatorChar), file.RelativePath)));
                }
            }
        }

        return new(
            unfinished
                .Select(RootOf)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            whole);
    }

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
        _roots.Any(root => PathContainment.IsPathUnderRoot(path, root)) &&
        !_whole.Contains(Path.GetFullPath(path));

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
