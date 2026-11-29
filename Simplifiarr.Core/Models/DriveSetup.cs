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
}
