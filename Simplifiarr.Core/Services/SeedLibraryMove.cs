using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>
/// The other way round from Move Seeds: the seed stays where it is and the
/// library title moves to the seed's drive, where each of its files that is
/// byte for byte the torrent's becomes another name of the torrent's file.
/// </summary>
public static class SeedLibraryMove
{
    /// <summary>
    /// The Storage move that takes this torrent's library title to the
    /// drive it seeds from, or why it can't.
    /// </summary>
    public static (StorageMoveRequest? Request, string? Why) Plan(SeedMoveCandidate candidate, SimplifiarrSettings settings)
    {
        var library = settings.DriveProfiles.FirstOrDefault(profile => profile.Name == candidate.TargetDriveName);
        var seeds = settings.DriveProfiles.FirstOrDefault(profile => profile.Name == candidate.SourceDriveName);

        if (library is null || seeds is null)
        {
            return (null, "Its drives aren't in Settings any more. Scan again.");
        }

        var libraryFiles =
            candidate.Files
                .SelectMany(file => file.LibraryCandidates.Select(path => (Path: path, File: file)))
                .ToList();

        if (libraryFiles.Count == 0)
        {
            return (null, "None of its files are in a library.");
        }

        var roots =
            new[] { (Kind: StorageKinds.Movies, Path: library.MovieLibraryPath), (Kind: StorageKinds.Tv, Path: library.TvLibraryPath) }
                .Where(root => !string.IsNullOrWhiteSpace(root.Path))
                .ToList();

        var root =
            roots.FirstOrDefault(entry => libraryFiles.All(file => PathContainment.IsPathUnderRoot(file.Path, entry.Path)));

        if (root.Path is null)
        {
            return (null, $"Its library files aren't all in {candidate.TargetDriveName}'s Movies or TV folder.");
        }

        var folders =
            libraryFiles
                .Select(file => TitleFolder(root.Path, file.Path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        if (folders.Count != 1 || folders[0] is null)
        {
            return (null, "Its files are in more than one title's folder, so there's no one folder to move.");
        }

        var toLibrary = root.Kind == StorageKinds.Tv ? seeds.TvLibraryPath : seeds.MovieLibraryPath;

        if (string.IsNullOrWhiteSpace(toLibrary))
        {
            return (null, $"{candidate.SourceDriveName} has no {root.Kind} library folder in Settings.");
        }

        var folder = folders[0]!;

        // Each library file and the torrent's file it should be another name of.
        var linkTo = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (path, file) in libraryFiles)
        {
            linkTo.TryAdd(path, Path.Combine(candidate.SavePath.Replace('/', '\\'), file.RelativePath.Replace('/', '\\')));
        }

        var size =
            Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length)
                : 0;

        var title =
            new StorageTitle
            {
                DriveName = library.Name,
                Kind = root.Kind,
                Name = Path.GetFileName(folder),
                FolderPath = folder,
                LibraryPath = root.Path,
                SizeBytes = size
            };

        return (new StorageMoveRequest(title, toLibrary, LinkTo: linkTo), null);
    }

    /// <summary>The title folder (first folder under the library) holding this file, or null when it's loose in the library.</summary>
    private static string? TitleFolder(string libraryRoot, string file)
    {
        var relative = Path.GetRelativePath(libraryRoot, file);
        var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];

        return first == relative ? null : Path.Combine(Path.TrimEndingDirectorySeparator(libraryRoot), first);
    }
}
