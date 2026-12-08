using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services;

public interface IProwlarrClient
{
    /// <summary>
    /// categoryId, when given, is a Torznab top-level category (2000 =
    /// Movies, 5000 = TV) passed straight to Prowlarr's own search so
    /// non-video results (music, books, etc. that happen to match the
    /// query text) never come back at all - cheaper and more reliable
    /// than filtering client-side after the fact.
    /// </summary>
    Task<List<ProwlarrSearchResult>> SearchAsync(
        string query,
        int? categoryId = null,
        IReadOnlyCollection<int>? indexerIds = null);

    /// <summary>
    /// Like <see cref="SearchAsync"/>, but null when the search itself
    /// failed - Prowlarr couldn't be reached, timed out, or said its
    /// trackers were unavailable - rather than finding nothing. A failed
    /// search shouldn't be remembered as "nothing there".
    /// </summary>
    async Task<List<ProwlarrSearchResult>?> TrySearchAsync(
        string query,
        int? categoryId = null,
        IReadOnlyCollection<int>? indexerIds = null) =>
        await SearchAsync(query, categoryId, indexerIds);

    /// <summary>
    /// Prowlarr's torrent indexers, so a search can be kept to some of
    /// them. Empty when Prowlarr can't be reached.
    /// </summary>
    Task<List<ProwlarrIndexer>> GetIndexersAsync();

    Task<byte[]?> DownloadTorrentAsync(string downloadUrl);

    /// <summary>
    /// What a release's download link gives: a .torrent file, or a magnet
    /// link (some indexers only have those). Null when neither can be had.
    /// </summary>
    Task<ReleaseSource?> GetReleaseAsync(string downloadUrl);

    Task<bool> TestConnectionAsync();
}

/// <summary>One of Prowlarr's indexers. Public ones share torrents with everyone, private ones need an account.</summary>
public sealed record ProwlarrIndexer(int Id, string Name, bool IsPrivate, bool Enabled)
{
    /// <summary>The top-level categories it carries (2000 films, 5000 TV...); empty when Prowlarr doesn't say.</summary>
    public IReadOnlySet<int> Kinds { get; init; } = new HashSet<int>();
}

/// <summary>A .torrent file or a magnet link; exactly one is set.</summary>
public sealed record ReleaseSource(byte[]? TorrentBytes, string? Magnet);