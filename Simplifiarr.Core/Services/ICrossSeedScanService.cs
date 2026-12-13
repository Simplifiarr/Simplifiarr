using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Where a running cross-seed scan has got to.
/// </summary>
public sealed record CrossSeedScanProgress(
    int Done,
    int Total,
    string CurrentTorrent,
    int Found);

/// <summary>
/// A release the right size that turned out not to be your files, and why.
/// </summary>
public sealed record CrossSeedNearMiss(string Title, string Indexer, long SizeBytes, string Why);

/// <summary>
/// What happened when matches were added.
/// </summary>
public sealed record CrossSeedAddSummary(
    int Linked,
    int FailedToLink,
    int AddedToClient,
    int FailedToAddToClient)
{
    /// <summary>Why each one that wasn't added wasn't: "Title: reason".</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];
}

/// <summary>
/// Cross-seeding: for everything already seeding in the client, looks on
/// the indexers for other torrents of the very same files, proves each one
/// byte-for-byte, and can then add it to the client pointing at hardlinks
/// of the files already on disk.
///
/// One scan runs at a time for the whole app and keeps running if the page
/// is closed, so the state lives here. Matches are kept in memory until the
/// next scan or a restart.
/// </summary>
public interface ICrossSeedScanService
{
    bool IsScanning { get; }

    /// <summary>Null when no scan is running.</summary>
    CrossSeedScanProgress? Progress { get; }

    /// <summary>How the last scan ended, as a sentence.</summary>
    string? LastMessage { get; }

    bool LastSucceeded { get; }

    /// <summary>
    /// Proven matches that haven't been added yet.
    /// </summary>
    IReadOnlyList<CrossSeedScanResult> Matches { get; }

    /// <summary>
    /// Indexer results left out because the same torrent is already in
    /// the client.
    /// </summary>
    IReadOnlyList<string> AlreadyInClient { get; }

    /// <summary>
    /// From the last search for one release: the releases the right size
    /// that weren't your files, each with why.
    /// </summary>
    IReadOnlyList<CrossSeedNearMiss> NearMisses => [];

    /// <summary>
    /// Raised (from the scan's own thread) whenever any of the above changes.
    /// </summary>
    event Action? Changed;

    /// <summary>When it last searched by itself.</summary>
    DateTime? LastAutomaticUtc { get; }

    /// <summary>Prowlarr's indexers, to choose which a search asks.</summary>
    Task<List<ProwlarrIndexer>> GetIndexersAsync();

    /// <summary>
    /// Does nothing if a scan is already running. With a hash, searches for
    /// that one torrent only and keeps the matches already found for others.
    /// Automatic: by itself, so it adds to the list, skips torrents searched
    /// lately and waits a moment between searches.
    /// </summary>
    Task ScanAsync(string? torrentHash = null, bool automatic = false);

    /// <summary>Takes matches off the list; the next search doesn't offer them again.</summary>
    void Dismiss(IReadOnlyCollection<CrossSeedScanResult> matches);

    /// <summary>
    /// Searches for a library folder that isn't (or is no longer) in the
    /// client: its files are what any release is proven against, and
    /// <paramref name="searchAs"/> is what the indexers are asked for.
    /// Adds to the matches already found.
    /// </summary>
    Task ScanFolderAsync(string folder, string searchAs);

    void Stop();

    /// <summary>The whole-library search, running, paused or finished; null when there's none.</summary>
    LibraryScanStatus? LibraryScan => null;

    /// <summary>
    /// Starts searching every chosen library folder in turn, as a search for
    /// one release would, after skipping those already seeding or searched
    /// lately. Replaces any earlier whole-library search; keeps the matches.
    /// </summary>
    Task StartLibraryScanAsync(LibraryScanChoice choice) => Task.CompletedTask;

    /// <summary>Carries on a paused whole-library search from the folder it had reached.</summary>
    Task ResumeLibraryScanAsync() => Task.CompletedTask;

    /// <summary>Pauses the whole-library search after the folder it's on; it doesn't resume by itself.</summary>
    void PauseLibraryScan()
    {
    }

    /// <summary>Forgets a paused or finished whole-library search; its matches stay.</summary>
    void ForgetLibraryScan()
    {
    }

    /// <summary>
    /// Hardlinks each match's files into the cross-seed folder under the
    /// names the new torrent expects, then adds the torrent to the client,
    /// stopped. A match that was added leaves <see cref="Matches"/>.
    /// </summary>
    Task<CrossSeedAddSummary> AddAsync(
        IReadOnlyCollection<CrossSeedScanResult> matches,
        Action<string>? onProgress = null);
}
