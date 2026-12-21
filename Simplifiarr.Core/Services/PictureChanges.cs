using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>
/// The Jellyfin items whose posters, pictures or covers Simplifiarr has
/// changed, so a list can show only the ones it hasn't touched.
/// </summary>
public interface IPictureChanges
{
    bool Has(string itemId);

    void Mark(string itemId);

    /// <summary>For an undo, which puts back what was there before.</summary>
    void Unmark(string itemId);
}

public sealed class PictureChanges : IPictureChanges
{
    private readonly string _path;
    private readonly object _sync = new();
    private readonly HashSet<string> _ids;

    public PictureChanges(string? path = null)
    {
        _path = path ?? AppPaths.DataFile("pictures-changed.json");
        _ids = new HashSet<string>(JsonFileStore.Load<List<string>>(_path) ?? [], StringComparer.OrdinalIgnoreCase);
    }

    public bool Has(string itemId)
    {
        lock (_sync)
        {
            return _ids.Contains(itemId);
        }
    }

    public void Mark(string itemId)
    {
        lock (_sync)
        {
            if (_ids.Add(itemId))
            {
                Save();
            }
        }
    }

    public void Unmark(string itemId)
    {
        lock (_sync)
        {
            if (_ids.Remove(itemId))
            {
                Save();
            }
        }
    }

    private void Save() =>
        JsonFileStore.Save(_path, _ids.Order(StringComparer.OrdinalIgnoreCase).ToList());

    /// <summary>
    /// Where the covers in the history went (the file saved, or the title
    /// given to Jellyfin), from the cover records that worked. Covers added
    /// before changes were kept by id are found this way.
    /// </summary>
    public static HashSet<string> CoverPlaces(IEnumerable<HistoryRecord> history) =>
        history
            .Where(record => record.ActionType == HistoryActionType.CoverAdded && record.Success && !string.IsNullOrWhiteSpace(record.LibraryPath))
            .Select(record => Trimmed(record.LibraryPath!))
            .SelectMany(place =>
                Path.GetFileNameWithoutExtension(place) is var name &&
                (name.Equals("cover", StringComparison.OrdinalIgnoreCase) || name.Equals("folder", StringComparison.OrdinalIgnoreCase)) &&
                Path.GetDirectoryName(place) is { Length: > 0 } folder
                    ? new[] { place, FolderMark + Trimmed(folder) }
                    : [place])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Marks the folder of a "cover" or "folder" picture saved there.
    private const string FolderMark = "folder>";

    /// <summary>
    /// Whether Simplifiarr added this title's cover: kept by id, or in the
    /// history as given to the title itself, or saved in its folder (an
    /// album's folder, or the folder a book or audiobook has to itself,
    /// where the cover is named "cover" or "folder").
    /// </summary>
    public static bool Changed(IPictureChanges changes, CoverItem item, IReadOnlySet<string> coverPlaces)
    {
        if (changes.Has(item.Id))
        {
            return true;
        }

        if (item.Path.Length == 0 || item.Kind is CoverKind.Artist or CoverKind.Author)
        {
            return false;
        }

        var path = Trimmed(item.Path);

        if (coverPlaces.Contains(path))
        {
            return true;
        }

        var folder = item.Kind == CoverKind.Album ? path : Path.GetDirectoryName(item.Path) is { Length: > 0 } parent ? Trimmed(parent) : null;

        return folder is not null && coverPlaces.Contains(FolderMark + folder);
    }

    // One spelling for comparing: "/" either way, no slash at the end.
    private static string Trimmed(string path) =>
        path.Replace('\\', '/').TrimEnd('/');
}
