namespace Simplifiarr.Core.Models;

/// <summary>
/// A new drive entry with every folder filled in the usual way, so a new
/// drive only needs its folders created: downloads in "Torrents", each
/// library at the top of the drive, and a downloads folder inside
/// "Torrents" for the kinds that need their own.
/// </summary>
public static class DriveSetup
{
    public static DriveProfile NewDrive(string root, IEnumerable<CustomLibrary> customLibraries)
    {
        var drive = Path.GetPathRoot(root.Trim()) is { Length: > 0 } found ? found : root.Trim();
        var letter = drive.TrimEnd('\\', '/', ':');
        var torrents = Path.Combine(drive, "Torrents");

        var profile = new DriveProfile
        {
            Name = $"{letter} Drive",
            DriveRoot = drive,
            Enabled = true,
            DownloadPath = torrents,
            SeedOnlyPath = Path.Combine(torrents, "SeedOnly"),
            MovieLibraryPath = Path.Combine(drive, "Movies"),
            TvLibraryPath = Path.Combine(drive, "TV"),
            BookLibraryPath = Path.Combine(drive, "Books"),
            AudiobookLibraryPath = Path.Combine(drive, "Audiobooks"),
            MusicLibraryPath = Path.Combine(drive, "Music"),
            ComicLibraryPath = Path.Combine(drive, "Comics"),
            AudiobookDownloadPath = Path.Combine(torrents, "Audiobooks"),
            MusicDownloadPath = Path.Combine(torrents, "Music"),
            ComicDownloadPath = Path.Combine(torrents, "Comics")
        };

        foreach (var library in customLibraries.Where(library => !string.IsNullOrWhiteSpace(library.Name)))
        {
            var folder = string.Concat(library.Name.Trim().Split(Path.GetInvalidFileNameChars()));

            profile.CustomFolders[library.Id] = new CustomLibraryFolders
            {
                LibraryPath = Path.Combine(drive, folder),
                DownloadPath = Path.Combine(torrents, folder)
            };
        }

        return profile;
    }

    /// <summary>Every folder a drive entry names, so they can all be checked or made.</summary>
    public static IEnumerable<string> FoldersOf(DriveProfile profile) =>
        new[]
            {
                profile.DownloadPath, profile.SeedOnlyPath,
                profile.MovieLibraryPath, profile.TvLibraryPath, profile.BookLibraryPath,
                profile.AudiobookLibraryPath, profile.MusicLibraryPath, profile.ComicLibraryPath,
                profile.MovieDownloadPath, profile.TvDownloadPath, profile.BookDownloadPath,
                profile.AudiobookDownloadPath, profile.MusicDownloadPath, profile.ComicDownloadPath
            }
            .Concat(profile.CustomFolders.Values.SelectMany(folders => new[] { folders.LibraryPath, folders.DownloadPath }))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The usual folder for one kind's own downloads, inside the drive's main
    /// downloads folder. Null while the main one isn't set.
    /// </summary>
    public static string? OwnDownloads(DriveProfile profile, string name) =>
        string.IsNullOrWhiteSpace(profile.DownloadPath) ? null : Path.Combine(profile.DownloadPath.Trim(), name);

    /// <summary>The folders a drive entry names that aren't there yet and can be made.</summary>
    public static List<string> MissingFolders(DriveProfile profile) =>
        FoldersOf(profile).Where(path => !Directory.Exists(path) && CanCreate(path)).ToList();

    /// <summary>
    /// Only a full path on a drive that is there: "Torrents\Books" or a
    /// missing drive letter would make a folder somewhere unexpected.
    /// </summary>
    public static bool CanCreate(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);

            return Path.IsPathFullyQualified(path) &&
                   !string.IsNullOrEmpty(root) &&
                   Directory.Exists(root);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Makes a folder. Null on success, otherwise why not.</summary>
    public static string? Create(string path)
    {
        try
        {
            Directory.CreateDirectory(path.Trim());

            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return $"Couldn't create it: {exception.Message}";
        }
    }
}
