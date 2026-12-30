using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Everything that takes space more than once, worked out in one pass over
/// every drive's library and download folders. Each download ends up in one
/// place: one file with a library name (fine), the same bytes as a library
/// file (link it or delete it), another version of a title the library has
/// (pick one), or not in the library at all (Hardlinks' job).
/// </summary>
public interface ICopiesService
{
    /// <summary>What the last check found, or null before the first one.</summary>
    CopiesScanResult? Last { get; }

    /// <summary>
    /// Checks again, using the file listings the last scan saved (folders
    /// whose listing is old or missing are read again). Asks the torrent
    /// client which downloads are still in use; nothing is read byte for
    /// byte here.
    /// </summary>
    Task<CopiesScanResult> ScanAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes each library copy another name for its download (the library
    /// copy goes to Quarantine first). Checked again right before.
    /// </summary>
    Task<CopiesActionResult> LinkAsync(IReadOnlyCollection<CopyToLink> links);

    /// <summary>
    /// Deletes download folders the library already has. Every copy is
    /// compared byte for byte with its library file first; anything that
    /// changed, or that a torrent uses again, is left alone.
    /// </summary>
    Task<CopiesActionResult> DeleteAsync(IReadOnlyCollection<DownloadLeftover> downloads);

    /// <summary>
    /// Moves one version of a title to Quarantine. Never the last one left,
    /// and never one a torrent is seeding.
    /// </summary>
    Task<CopiesActionResult> RemoveVersionAsync(CopyVersionGroup group, CopyFile version);

    /// <summary>Stops listing this file as a version of the title.</summary>
    void Ignore(CopyVersionGroup group, CopyFile version);

    /// <summary>Show and album folders kept apart.</summary>
    IReadOnlyList<KeptApart> KeptApart { get; }

    /// <summary>
    /// These show or album folders hold different things with the same
    /// names: their episodes or songs stop being listed as versions of each
    /// other, straight away.
    /// </summary>
    void KeepApart(string title, IReadOnlyCollection<string> folders);

    /// <summary>Compares them again from the next check.</summary>
    void UndoKeptApart(KeptApart entry);

    /// <summary>Titles whose versions are all kept on purpose, by show or artist.</summary>
    IReadOnlyList<IgnoredVersions> IgnoredVersions { get; }

    /// <summary>
    /// Stops listing these titles, straight away and in every later check.
    /// <paramref name="title"/> is the show or artist they belong to.
    /// </summary>
    void IgnoreAll(string title, IReadOnlyCollection<CopyVersionGroup> groups);

    /// <summary>Lists them again from the next check.</summary>
    void UndoIgnoreAll(IgnoredVersions entry);

    /// <summary>Titles waiting until their torrent is done seeding.</summary>
    IReadOnlyList<DeferredTitle> Deferred { get; }

    bool IsDeferred(CopyVersionGroup group);

    /// <summary>
    /// Lists the title apart until no torrent seeds it any more (a check
    /// after that brings it back). Only for a title something still seeds.
    /// </summary>
    void Defer(CopyVersionGroup group);

    /// <summary>Lists it with the others again straight away.</summary>
    void UndoDefer(DeferredTitle entry);
}
