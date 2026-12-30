using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services.Metadata;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Finds the copies of a season Sonarr doesn't know, in the show's folder and
/// in folders of the same name in the other TV libraries, and works out for
/// each whether a double episode's fix has to change its names too. One copy
/// can have a two-parter in one file and another in two. Changes nothing.
/// </summary>
public static partial class EpisodeVersionFinder
{
    private sealed record Copy(string Path, int First, int Last);

    /// <param name="lengthOf">How long a video is; null when it can't be measured.</param>
    public static async Task<DoubleEpisodeOption> AddVersionsAsync(
        SonarrMatchShow show,
        DoubleEpisode file,
        DoubleEpisodeOption option,
        IReadOnlyList<string> libraries,
        Func<string, Task<TimeSpan?>> lengthOf)
    {
        var season = show.Episodes.Where(episode => episode.Season == file.Season).ToList();
        var numbers = season.ToDictionary(episode => episode.Id, episode => episode.Number);
        var change = new Change(
            file.Season,
            numbers[option.Changes[0].BeforeIds[0]],
            option.Changes[0].AfterIds.Min(id => numbers[id]),
            option.Changes.SelectMany(entry => entry.AfterIds).Max(id => numbers[id]));

        var known = show.Files.Select(entry => Same(entry.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var flagged = show.Files.First(entry => entry.RelativePath == file.RelativePath);
        var notes = new List<string>();
        var versions = new List<EpisodeVersion>();
        var withoutNumbers = 0;

        foreach (var folder in FoldersOf(show, libraries, notes))
        {
            List<string> videos;

            try
            {
                videos = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                    .Where(path => MovieNfoWriter.VideoExtensions.Contains(Path.GetExtension(path)) && !known.Contains(Same(path)))
                    .ToList();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                notes.Add($"{folder} couldn't be read, so copies in it weren't looked for.");
                continue;
            }

            var copies = new List<Copy>();

            foreach (var path in videos)
            {
                if (DoubleEpisodePlanner.NumbersIn(path) is { } name)
                {
                    if (name.Season == file.Season)
                    {
                        copies.Add(new Copy(path, name.First, name.Last));
                    }
                }
                else if (SeasonFolders.NumberOf(Path.GetFileName(Path.GetDirectoryName(path)) ?? string.Empty)?.Season == file.Season)
                {
                    withoutNumbers++;
                }
            }

            foreach (var directory in copies.GroupBy(copy => Path.GetDirectoryName(copy.Path)!, StringComparer.OrdinalIgnoreCase).OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
            {
                foreach (var (name, group) in Split([.. directory], season))
                {
                    if (await JudgeAsync(show.Title, season, change, directory.Key, name, group, flagged, file.UsualMinutes, lengthOf) is { } version)
                    {
                        versions.Add(version);
                    }
                }
            }
        }

        // Sonarr keeps one file for each episode, and not always of the same copy.
        var kind = KindOf(flagged.Path, season, all: false);

        if (versions.Count > 0 &&
            option.Changes.Skip(1).Select(entry => entry.RelativePath).Where(path => KindOf(path, season, all: false) != kind).ToList() is { Count: > 0 } others)
        {
            notes.Add($"{others.Count} of the files Sonarr has here look like they are from another copy than the double, such as {Path.GetFileName(others[0].Replace('\\', '/'))}. The fix moves them up too, so check first that their numbers are one off as well.");
        }

        if (withoutNumbers > 0)
        {
            notes.Add($"{withoutNumbers} other video(s) in the season's folder have no episode number like S01E02 in the name, so they stay as they are.");
        }

        return option with { Versions = versions, VersionsNote = notes.Count == 0 ? null : string.Join(" ", notes.Distinct()) };
    }

    /// <param name="Double">The number the double has now.</param>
    /// <param name="First">The first of the two episodes it holds.</param>
    /// <param name="Gap">The last number that is taken, which no file had.</param>
    private sealed record Change(int Season, int Double, int First, int Gap)
    {
        /// <summary>Later numbers go up by one, unless the free number is one of the pair.</summary>
        public bool IsShifted(int number) => Gap > First + 1 && number > Double && number < Gap;
    }

    private static async Task<EpisodeVersion?> JudgeAsync(
        string show,
        List<SonarrMatchEpisode> season,
        Change change,
        string folder,
        string kind,
        List<Copy> copies,
        SonarrMatchFile flagged,
        int usualMinutes,
        Func<string, Task<TimeSpan?>> lengthOf)
    {
        var doubles = copies.Where(copy => copy.First == change.Double && copy.Last == change.Double).ToList();
        var later = copies.Where(copy => change.IsShifted(copy.First)).ToList();

        // Nothing of it is anywhere near the change.
        if (doubles.Count == 0 && later.Count == 0)
        {
            return null;
        }

        EpisodeVersion Version(EpisodeVersionState state, string why, List<EpisodeRename>? renames = null) =>
            new($"{folder}|{kind}", folder, Path.GetFileName((doubles.FirstOrDefault() ?? later[0]).Path), copies.Count, state, why, renames ?? []);

        var pair = $"S{change.Season:00}E{change.First:00}-E{change.First + 1:00}";

        if (copies.Any(copy => copy.First == change.First && copy.Last == change.First + 1))
        {
            return Version(EpisodeVersionState.Stays, $"It already has a file named {pair}.");
        }

        if (change.First < change.Double && copies.Any(copy => copy.First == change.First))
        {
            return Version(EpisodeVersionState.Stays, $"It has a file of its own for S{change.Season:00}E{change.First:00}.");
        }

        // What it would take, whether or not it turns out to be needed.
        var renames =
            doubles.Select(copy => new EpisodeRename(copy.Path, DoubleEpisodePlanner.WithNumbers(copy.Path, change.First, change.First + 1)))
                .Concat(later.OrderByDescending(copy => copy.First).Select(copy => new EpisodeRename(copy.Path, DoubleEpisodePlanner.WithNumbers(copy.Path, copy.First + 1, copy.Last + 1))))
                .ToList();

        var problem =
            copies.FirstOrDefault(copy => copy.Last >= change.Gap && copy.First <= change.Gap && change.Gap != change.Double) is { } taken
                ? $"{Path.GetFileName(taken.Path)} already has the number the last file would move to."
                : copies.FirstOrDefault(copy => copy.First <= change.Double && copy.Last > change.Double) is { } across
                    ? $"{Path.GetFileName(across.Path)} holds other episodes together."
                    : renames.FirstOrDefault(rename => File.Exists(rename.NewPath) && renames.All(other => Same(other.Path) != Same(rename.NewPath))) is { } occupied
                        ? $"There already is a {Path.GetFileName(occupied.NewPath)}."
                        : null;

        EpisodeVersion Along(EpisodeVersionState state, string why) =>
            problem is null
                ? Version(state, why, renames)
                : Version(EpisodeVersionState.Blocked, $"{why} But its files can't change along: {problem}");

        // Its own first part tells: about as long as two episodes, or as one.
        if (doubles.Count > 0)
        {
            if (await lengthOf(doubles[0].Path) is { } length && usualMinutes > 0)
            {
                var minutes = (int)Math.Round(length.TotalMinutes);
                var label = $"S{change.Season:00}E{change.Double:00}";

                return length.TotalMinutes >= DoubleEpisodePlanner.AtLeast * usualMinutes
                    ? Along(EpisodeVersionState.Moves, $"Its {label} is {minutes} minutes long, so it holds both too.")
                    : Version(EpisodeVersionState.Stays, $"Its {label} is {minutes} minutes long: one episode, so its numbers are right.", problem is null ? renames : null);
            }
        }
        else if (Path.GetDirectoryName(flagged.Path) is { } home && Same(home) == Same(folder) &&
                 copies.Any(copy => KindOf(copy.Path, season, all: true) == KindOf(flagged.Path, season, all: true)))
        {
            return Along(EpisodeVersionState.Moves, "Its files are named like the double itself, so they belong with it.");
        }

        var titles = season.ToDictionary(episode => episode.Number, episode => episode.Title);

        bool Has(Copy copy, int by) =>
            DoubleEpisodePlanner.HasTitle(show, copy.Path, Enumerable.Range(copy.First + by, copy.Last - copy.First + 1).Select(number => titles.GetValueOrDefault(number, string.Empty)));

        var moved = later.Count(copy => Has(copy, 1) && !Has(copy, 0));
        var right = later.Count(copy => Has(copy, 0) && !Has(copy, 1));

        return moved != right
            ? moved > right
                ? Along(EpisodeVersionState.Moves, $"{moved} of its names have the title of the episode after their number.")
                : Version(EpisodeVersionState.Stays, $"{right} of its names have the title that goes with their number.", problem is null ? renames : null)
            : Along(
                EpisodeVersionState.Unsure,
                doubles.Count > 0
                    ? "How long its files are couldn't be read (that takes ffprobe). Does it hold both episodes in one file too?"
                    : "It has no file for the double itself. Are its later files one off as well?");
    }

    // ------------------------------------------------------------- copies

    /// <summary>
    /// One copy a group. Without any number twice, a folder's files are one
    /// copy; else they are told apart by what their names say of the source.
    /// </summary>
    private static List<(string Kind, List<Copy> Copies)> Split(List<Copy> copies, List<SonarrMatchEpisode> season)
    {
        static bool Repeats(IEnumerable<Copy> group) => group.GroupBy(copy => copy.First).Any(same => same.Count() > 1);

        if (!Repeats(copies))
        {
            return [(string.Empty, copies)];
        }

        return copies
            .GroupBy(copy => KindOf(copy.Path, season, all: false))
            .SelectMany(group => Repeats(group) ? group.GroupBy(copy => KindOf(copy.Path, season, all: true)) : [group])
            .Select(group => (group.Key, group.ToList()))
            .ToList();
    }

    /// <summary>A name without its episode's number and title: "tide tables | dvdrip x264 group".</summary>
    private static string KindOf(string path, List<SonarrMatchEpisode> season, bool all)
    {
        var (before, after) = DoubleEpisodePlanner.AroundNumbers(path);
        var rest = Words(after);

        // A title can hold a word like "Web": it goes first.
        foreach (var title in season.Select(episode => Words(episode.Title)).Where(title => title.Length > 0).OrderByDescending(title => title.Length))
        {
            if (rest.Take(title.Length).SequenceEqual(title))
            {
                rest = rest[title.Length..];
                break;
            }
        }

        var source = rest.SkipWhile(word => !Source().IsMatch(word)).ToArray();

        return string.Join(" ", Words(before)) + " | " + string.Join(" ", all ? source.Append(Path.GetExtension(path).ToLowerInvariant()) : source.Where(word => Source().IsMatch(word)));
    }

    internal static string[] Words(string text) =>
        Word().Matches(text.ToLowerInvariant()).Select(match => match.Value).ToArray();

    private static List<string> FoldersOf(SonarrMatchShow show, IReadOnlyList<string> libraries, List<string> notes)
    {
        var folders = new List<string>();

        if (Directory.Exists(show.Folder))
        {
            folders.Add(show.Folder);
        }

        var name = Path.GetFileName(Same(show.Folder));
        var year = SeasonFolders.YearOf(name);

        foreach (var library in libraries)
        {
            try
            {
                if (!Directory.Exists(library))
                {
                    notes.Add($"{library} isn't there, so copies in it weren't looked for. Is its drive on?");
                    continue;
                }

                folders.AddRange(
                    Directory.EnumerateDirectories(library)
                        .Where(folder =>
                            DoubleEpisodePlanner.Plain(SeasonFolders.WithoutYear(Path.GetFileName(folder))) == DoubleEpisodePlanner.Plain(SeasonFolders.WithoutYear(name)) &&
                            (year is null || SeasonFolders.YearOf(Path.GetFileName(folder)) is not { } other || other == year)));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                notes.Add($"{library} couldn't be read, so copies in it weren't looked for.");
            }
        }

        return folders.DistinctBy(Same, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ------------------------------------------------------------- rename

    /// <summary>
    /// The videos and what goes with them: subtitles, pictures. An .nfo has
    /// the old number inside, which Jellyfin would believe over the name, so
    /// it is set aside under a name Jellyfin doesn't read.
    /// </summary>
    /// <param name="renumbered">False: only the name or folder changes, so an .nfo is still right.</param>
    public static List<EpisodeRename> WithExtras(IEnumerable<EpisodeRename> videos, bool renumbered = true)
    {
        var all = new List<EpisodeRename>();

        // "S01E03-720p.srt" goes with "S01E03-720p.mkv", not with "S01E03.mkv".
        static bool GoesWith(string other, string name) =>
            other.Length > name.Length && other[name.Length] is ('.' or '-') && other.StartsWith(name, StringComparison.OrdinalIgnoreCase);

        foreach (var video in videos)
        {
            var folder = Path.GetDirectoryName(video.Path)!;
            var name = Path.GetFileNameWithoutExtension(video.Path);
            var renamed = Path.GetFileNameWithoutExtension(video.NewPath);

            all.Add(video);

            var closer =
                Directory.EnumerateFiles(folder)
                    .Where(path => MovieNfoWriter.VideoExtensions.Contains(Path.GetExtension(path)))
                    .Select(path => Path.GetFileNameWithoutExtension(path))
                    .Where(other => GoesWith(other, name))
                    .ToList();

            foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
            {
                var other = Path.GetFileName(entry);

                if (!GoesWith(other, name) || closer.Any(longer => GoesWith(other, longer)) ||
                    MovieNfoWriter.VideoExtensions.Contains(Path.GetExtension(other)))
                {
                    continue;
                }

                var end = other[name.Length..];

                all.Add(new EpisodeRename(entry, Path.Combine(Path.GetDirectoryName(video.NewPath)!, renamed + end + (renumbered && end.Equals(".nfo", StringComparison.OrdinalIgnoreCase) ? ".old" : string.Empty))));
            }
        }

        return all;
    }

    /// <summary>Renames all of them or none. Null when done; otherwise why not.</summary>
    public static string? Rename(IReadOnlyList<EpisodeRename> renames)
    {
        var left = renames.ToList();
        var done = new List<EpisodeRename>();
        string? problem = null;

        while (left.Count > 0 && problem is null)
        {
            // A name another file is about to give up has to wait for it.
            var next = left.FirstOrDefault(rename => !File.Exists(rename.NewPath) && !Directory.Exists(rename.NewPath));

            if (next is null)
            {
                problem = $"there already is a {Path.GetFileName(left[0].NewPath)}.";
                break;
            }

            try
            {
                Move(next.Path, next.NewPath);
                done.Add(next);
                left.Remove(next);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                problem = $"{Path.GetFileName(next.Path)} couldn't be renamed: {exception.Message}";
            }
        }

        if (problem is null)
        {
            return null;
        }

        var stuck = 0;

        foreach (var rename in Enumerable.Reverse(done))
        {
            try
            {
                Move(rename.NewPath, rename.Path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"Couldn't give '{rename.NewPath}' its name back.", exception);
                stuck++;
            }
        }

        return stuck == 0 ? problem : $"{problem} {stuck} file(s) couldn't get their old name back; the log says which.";
    }

    public static List<EpisodeRename> Backwards(IEnumerable<EpisodeRename> renames) =>
        renames.Reverse().Select(rename => new EpisodeRename(rename.NewPath, rename.Path)).ToList();

    private static void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);

        if (Directory.Exists(from))
        {
            Directory.Move(from, to);
        }
        else
        {
            File.Move(from, to);
        }
    }

    private static string Same(string path) => path.Replace('\\', '/').TrimEnd('/');

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    internal static partial Regex Word();

    [GeneratedRegex(@"^(?:\d{3,4}[pi]|4k|uhd|dvd\w*|vhs\w*|web\w*|blu|blura?y\w*|bd\w*|br\w*rip|hdtv|sdtv|pdtv|tv|tvrip|remux|remaster\w*|original|broadcast|laserdisc|ld\w*|x26[45]|h26[45]|hevc|xvid|divx|avc|av1|mpeg2?)$")]
    internal static partial Regex Source();
}
