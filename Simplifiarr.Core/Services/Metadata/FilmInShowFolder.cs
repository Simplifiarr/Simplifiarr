using System.Globalization;
using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// A film kept inside a show's folder (a show's films, a "Final Break"
/// in Specials): what it's probably called, and where it would go in the
/// Movies library on the same drive. Jellyfin only treats a file as a film
/// when it's in a movie library, so moving it is the fix.
/// </summary>
public static partial class FilmInShowFolder
{
    /// <summary>
    /// A title (and year, when the name has one) from a file name, plus a
    /// second guess: the part after " - ", which is often the film's own name.
    /// </summary>
    public static (string Title, int? Year, string? Alternative) Guess(string fileName)
    {
        var name = Brackets().Replace(fileName, " ");

        // Scene names use dots for spaces; names with spaces keep them ("1.11").
        if (!name.Contains(' '))
        {
            name = name.Replace('.', ' ').Replace('_', ' ');
        }

        int? year = null;

        // A year at the very start is the title ("2001 ..."), not the year.
        if (Year().Match(name) is { Success: true, Index: > 0 } found)
        {
            year = int.Parse(found.Groups["year"].Value, CultureInfo.InvariantCulture);
            name = name[..found.Index];
        }

        if (Quality().Match(name) is { Success: true } quality)
        {
            name = name[..quality.Index];
        }

        var title = Spaces().Replace(name, " ").Trim(' ', '-', '(', '[', '.');

        var dash = title.LastIndexOf(" - ", StringComparison.Ordinal);
        var alternative = dash > 0 ? title[(dash + 3)..].Trim() : null;

        // "25'" alone is no film name to look up.
        if (alternative is not null && alternative.Count(char.IsLetter) < 4)
        {
            alternative = null;
        }

        return (title, year, alternative);
    }

    /// <summary>"Title (Year)" made safe for a folder name.</summary>
    public static string FolderName(string title, int? year)
    {
        var safe = title.Replace(": ", " - ").Replace(':', '-');

        safe = Invalid().Replace(safe, string.Empty);
        safe = Spaces().Replace(safe, " ").Trim(' ', '.');

        return year is null ? safe : $"{safe} ({year})";
    }

    /// <summary>
    /// Where the film would go: the Movies library on the same drive (the
    /// drive entry whose TV library holds it first), in its own folder, under
    /// its own file name. Null, with why, when there's no such library or
    /// something is already there.
    /// </summary>
    public static (string? Target, string? Problem) Target(string path, string folderName, IEnumerable<DriveProfile> profiles)
    {
        var drive = Path.GetPathRoot(path) ?? string.Empty;

        var library =
            profiles
                .Where(profile => profile.Enabled && !string.IsNullOrWhiteSpace(profile.MovieLibraryPath))
                .Where(profile => string.Equals(Path.GetPathRoot(profile.MovieLibraryPath), drive, StringComparison.OrdinalIgnoreCase))
                .OrderBy(profile => PathContainment.IsPathUnderRoot(path, profile.TvLibraryPath) ? 0 : 1)
                .Select(profile => profile.MovieLibraryPath)
                .FirstOrDefault();

        if (library is null)
        {
            return (null, $"There's no Movies library on {drive.TrimEnd('\\')} in Settings, so it can't be moved there without copying.");
        }

        var target = Path.Combine(library, folderName, Path.GetFileName(path));

        return File.Exists(target)
            ? (null, $"{target} is already there.")
            : (target, null);
    }

    /// <summary>The film and the files that go with it: subtitles, .nfo, pictures named after it.</summary>
    public static List<string> FilesOf(string videoPath)
    {
        var folder = Path.GetDirectoryName(videoPath) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(videoPath);

        var files = new List<string> { videoPath };

        if (Directory.Exists(folder))
        {
            files.AddRange(
                Directory.EnumerateFiles(folder)
                    .Where(file => !string.Equals(file, videoPath, StringComparison.OrdinalIgnoreCase))
                    .Where(file =>
                    {
                        var other = Path.GetFileName(file);

                        return other.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase) ||
                               other.StartsWith(name + "-", StringComparison.OrdinalIgnoreCase);
                    })
                    .Where(file => !MovieNfoWriter.VideoExtensions.Contains(Path.GetExtension(file))));
        }

        return files;
    }

    [GeneratedRegex(@"\[[^\]]*\]")]
    private static partial Regex Brackets();

    [GeneratedRegex(@"[\s(\[]*(?<!\d)(?<year>(19|20)\d{2})(?!\d)")]
    private static partial Regex Year();

    [GeneratedRegex(@"\b(2160p|1080p|720p|576p|480p|BluRay|Blu-Ray|BDRip|WEB-?DL|WEBRip|HDTV|DVDRip|x26[45]|HEVC|REMUX)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Quality();

    [GeneratedRegex(@"[<>""/\\|?*]")]
    private static partial Regex Invalid();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
