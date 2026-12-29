using Simplifiarr.Core.Models;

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
    /// <param name="emptied">The empty or missing folders it still lists titles in; null when that wasn't looked at.</param>
    public static async Task<List<SetupCheck>> CheckAsync(
        IReadOnlyList<JellyfinLibrary> libraries,
        Func<string, bool> exists,
        Func<string, Task<int?>> countAsync,
        IReadOnlyList<EmptiedLibrary>? emptied = null)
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

            var listed = emptied?.Where(library => library is { Missing: true, WholeLibrary: true }).ToList() ?? [];

            checks.Add(
                Offer("jellyfin-libraries", LibrariesTitle,
                    $"{string.Join(" ", parts)}{Described(listed)} If the files moved, add their new folder and take the old one out. If a drive is off, turn it on. {How}.", listed));
        }

        var missing = emptied?.Where(library => library is { Missing: true, WholeLibrary: false }).ToList() ?? [];

        checks.Add(
            some.Count == 0
                ? new SetupCheck("jellyfin-folders", "Jellyfin", FoldersTitle, SetupStatus.Ok, "No other folder is missing.")
                : Offer("jellyfin-folders", FoldersTitle,
                    $"Not there: {string.Join(", ", some.SelectMany(entry => entry.Gone.Select(folder => $"{folder} ({entry.Library.Name})")))}.{Described(missing)} " +
                    $"Anything Jellyfin lists in them won't play. If a drive is gone for good, take its folders out; if it's only off, turn it on. {How}.", missing));

        if (emptied is not null)
        {
            var empty = emptied.Where(library => !library.Missing).ToList();

            checks.Add(
                empty.Count == 0
                    ? new SetupCheck("jellyfin-empty", "Jellyfin", EmptyTitle, SetupStatus.Ok, "None does.")
                    : Offer("jellyfin-empty", EmptyTitle, $"{string.Join(" ", empty.Select(library => library.Describe()))} They won't play, and Jellyfin skips an empty folder, so a rescan doesn't clear them.", empty));
        }

        return checks;
    }

    private static string Described(IReadOnlyList<EmptiedLibrary> folders) =>
        string.Concat(folders.Select(folder => $" {folder.Describe()}"));

    /// <summary>A check with a button, when at least one of these folders can be finished.</summary>
    private static SetupCheck Offer(string id, string title, string detail, IReadOnlyList<EmptiedLibrary> folders)
    {
        var ready = folders.Where(folder => folder.Waiting is null).ToList();

        if (ready.Count == 0)
        {
            return new SetupCheck(id, "Jellyfin", title, SetupStatus.Manual, detail);
        }

        var only = ready.SelectMany(folder => folder.OnlyHere).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        return new SetupCheck(id, "Jellyfin", title, SetupStatus.CanFix, detail, "Clear old entries")
        {
            Confirm =
                $"Puts a .keep file in {string.Join(" and ", ready.Select(folder => folder.Path))}{(ready.Any(folder => folder.Missing) ? " (made again where it's gone)" : string.Empty)} and has Jellyfin scan, which takes what it lists there out of Jellyfin. No media is deleted or downloaded." +
                (only.Count > 0 ? " Titles with no other copy leave Jellyfin until their files are in a library again; if their downloads are still on a drive, Copies, Not in your library offers them." : string.Empty)
        };
    }
}
