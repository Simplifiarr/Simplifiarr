namespace Simplifiarr.Core.Utilities;

/// <summary>
/// Whether a title's folder is really gone, as opposed to on a drive that
/// is off. Anything that can't be read counts as "can't tell", never as gone.
/// </summary>
public static class TitleFolderState
{
    /// <summary>
    /// Gone, or there with no files in it - while its drive is on and the
    /// library folder it was in can be read.
    /// </summary>
    public static bool IsGone(string folder, string? libraryFolder = null) =>
        IsGoneOrEmpty(folder) &&
        IsReadable(libraryFolder ?? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Normalize(folder))) ?? string.Empty);

    /// <summary>Not there, or there with no files, on a drive that is on.</summary>
    public static bool IsGoneOrEmpty(string folder)
    {
        var path = Normalize(folder);

        return DriveIsConnected(path) && (!Directory.Exists(path) || !HasFiles(path));
    }

    /// <summary>
    /// False for a drive that is off, and for a path that isn't one of this
    /// computer's (Sonarr in a container has its own names for folders).
    /// </summary>
    public static bool DriveIsConnected(string path) =>
        Path.IsPathFullyQualified(Normalize(path)) &&
        Path.GetPathRoot(Normalize(path)) is { Length: > 0 } root &&
        Directory.Exists(root);

    /// <summary>True when a file is somewhere in it, or it can't be read.</summary>
    public static bool HasFiles(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>There and readable, with nothing at all in it: no file and no folder.</summary>
    public static bool IsEmptyLibrary(string folder)
    {
        try
        {
            return Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool IsReadable(string folder)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return false;
            }

            _ = Directory.EnumerateFileSystemEntries(folder).Any();

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The folder's own name.</summary>
    public static string NameOf(string folder) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(Normalize(folder)));

    public static bool Same(string one, string other) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Normalize(one)),
            Path.TrimEndingDirectorySeparator(Normalize(other)),
            StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string path) =>
        path.Replace('/', Path.DirectorySeparatorChar);
}
