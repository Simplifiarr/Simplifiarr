using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Whether the folders Jellyfin's libraries read are there. Jellyfin keeps
/// listing what was in a folder that's gone (its drive moved, emptied or
/// turned off), so its titles look fine until someone presses play.
/// </summary>
public static class JellyfinFolderCheck
{
    private const string LibrariesTitle = "Every library has a folder to read";
    private const string FoldersTitle = "Its libraries list only folders that are there";
    private const string EmptyTitle = "No empty folder still has titles listed in it";
    private const string How = "In Jellyfin: Dashboard, Libraries, the library's menu, Manage library";

    /// <param name="exists">Whether a folder is there.</param>
    /// <param name="countAsync">How many titles Jellyfin lists in a library, by its id; null when it can't say.</param>
    /// <param name="isEmpty">Whether a folder that is there has nothing at all in it.</param>
    /// <param name="listedPathsAsync">Where everything Jellyfin lists is; only asked when a folder is empty.</param>
    public static async Task<List<SetupCheck>> CheckAsync(
        IReadOnlyList<JellyfinLibrary> libraries,
        Func<string, bool> exists,
        Func<string, Task<int?>> countAsync,
        Func<string, bool>? isEmpty = null,
        Func<Task<IReadOnlyList<string>>>? listedPathsAsync = null)
    {
        var folders =
            libraries
                // A network address may need a sign-in only Jellyfin has.
                .Select(library => (Library: library, Here: library.Folders.Where(folder => !folder.StartsWith(@"\\", StringComparison.Ordinal) && !folder.StartsWith("//", StringComparison.Ordinal)).ToList()))
                .Where(entry => entry.Here.Count > 0)
                .Select(entry => (entry.Library, Gone: entry.Here.Where(folder => !exists(folder)).ToList(), Checked: entry.Here.Count))
                .ToList();

        // None of them: Jellyfin is on another computer, or in a container
        // with its own names for the folders. There's nothing to compare.
        if (folders.Count == 0 || folders.All(entry => entry.Gone.Count == entry.Checked))
        {
            return
            [
                new SetupCheck("jellyfin-libraries", "Jellyfin", LibrariesTitle, SetupStatus.Skipped,
                    "None of its library folders can be seen from here, so they weren't checked. That's normal when Jellyfin runs on another computer or in a container.")
            ];
        }

        var dead = folders.Where(entry => entry.Gone.Count == entry.Library.Folders.Count).ToList();
        var some = folders.Where(entry => entry.Gone.Count > 0 && entry.Gone.Count < entry.Library.Folders.Count).ToList();
        var checks = new List<SetupCheck>();

        if (dead.Count == 0)
        {
            checks.Add(new SetupCheck("jellyfin-libraries", "Jellyfin", LibrariesTitle, SetupStatus.Ok, $"All {folders.Count} libraries do."));
        }
        else
        {
            var parts = new List<string>();

            foreach (var (library, gone, _) in dead)
            {
                var count = await countAsync(library.Id);

                parts.Add(
                    $"\"{library.Name}\" reads only {string.Join(" and ", gone)}, which {(gone.Count == 1 ? "isn't" : "aren't")} there" +
                    (count > 0 ? $", so the {count:N0} title(s) it still lists won't play." : "."));
            }

            checks.Add(
                new SetupCheck("jellyfin-libraries", "Jellyfin", LibrariesTitle, SetupStatus.Manual,
                    $"{string.Join(" ", parts)} If the files moved, add their new folder and take the old one out. If a drive is off, turn it on. {How}."));
        }

        checks.Add(
            some.Count == 0
                ? new SetupCheck("jellyfin-folders", "Jellyfin", FoldersTitle, SetupStatus.Ok, "No other folder is missing.")
                : new SetupCheck("jellyfin-folders", "Jellyfin", FoldersTitle, SetupStatus.Manual,
                    $"Not there: {string.Join(", ", some.SelectMany(entry => entry.Gone.Select(folder => $"{folder} ({entry.Library.Name})")))}. " +
                    $"Anything Jellyfin lists in them won't play. If a drive is gone for good, take its folders out; if it's only off, turn it on. {How}."));

        if (isEmpty is not null && listedPathsAsync is not null)
        {
            checks.Add(await EmptyCheckAsync(folders.SelectMany(entry => entry.Library.Folders.Except(entry.Gone)).Where(exists), isEmpty, listedPathsAsync));
        }

        return checks;
    }

    // Jellyfin skips a library folder with nothing at all in it, so a rescan
    // never clears what it listed there before it was emptied.
    private static async Task<SetupCheck> EmptyCheckAsync(IEnumerable<string> there, Func<string, bool> isEmpty, Func<Task<IReadOnlyList<string>>> listedPathsAsync)
    {
        var empty = there.Where(isEmpty).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var parts = new List<string>();

        if (empty.Count > 0)
        {
            var listed = await listedPathsAsync();

            foreach (var folder in empty)
            {
                var titles =
                    listed
                        .Where(path => PathContainment.IsPathUnderRoot(path, folder))
                        .Select(path => Path.GetRelativePath(folder, path).Split('\\', '/')[0])
                        .Where(name => name is not ("." or ""))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Order(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                if (titles.Count > 0)
                {
                    parts.Add($"{folder} is empty, but Jellyfin still lists {titles.Count:N0} title(s) in it: {string.Join(", ", titles.Take(5))}{(titles.Count > 5 ? "..." : string.Empty)}.");
                }
            }
        }

        return parts.Count == 0
            ? new SetupCheck("jellyfin-empty", "Jellyfin", EmptyTitle, SetupStatus.Ok, "None does.")
            : new SetupCheck("jellyfin-empty", "Jellyfin", EmptyTitle, SetupStatus.Manual,
                $"{string.Join(" ", parts)} They won't play, and Jellyfin skips an empty folder, so a rescan doesn't clear them. " +
                "Look at Lost titles in Folder Fixer first: putting any file in the folder while Sonarr or Radarr still points there can make them download everything again.");
    }
}
