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
    private const string How = "In Jellyfin: Dashboard, Libraries, the library's menu, Manage library";

    /// <param name="exists">Whether a folder is there.</param>
    /// <param name="countAsync">How many titles Jellyfin lists in a library, by its id; null when it can't say.</param>
    public static async Task<List<SetupCheck>> CheckAsync(
        IReadOnlyList<JellyfinLibrary> libraries,
        Func<string, bool> exists,
        Func<string, Task<int?>> countAsync)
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

        return checks;
    }
}
