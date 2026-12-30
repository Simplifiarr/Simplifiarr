using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Works out which of a show's files probably hold two episodes while Sonarr
/// has them down as one, and which matches would have to change. Only looks
/// at what it is given; asks and changes nothing.
/// </summary>
public static partial class DoubleEpisodePlanner
{
    // Two episodes in one file lose a set of titles or credits, or gain a recap.
    internal const double AtLeast = 1.7;
    private const double AtMost = 2.4;

    /// <summary>Fewer files than this don't say how long an episode usually is.</summary>
    private const int EnoughFiles = 3;

    // Shorts vary too much in length to tell.
    private static readonly TimeSpan ShortestUsual = TimeSpan.FromMinutes(5);

    public static List<DoubleEpisode> Find(SonarrMatchShow show)
    {
        var held = show.Episodes.Where(episode => episode.FileId > 0).ToLookup(episode => episode.FileId);

        // Specials are any length, so they are neither checked nor counted.
        var singles =
            show.Files
                .Where(file => file.Season > 0 && file.Length > TimeSpan.Zero && held[file.Id].Count() == 1)
                .ToList();

        var found = new List<DoubleEpisode>();

        foreach (var file in singles)
        {
            if (UsualLength(singles, file) is not { } usual || usual < ShortestUsual)
            {
                continue;
            }

            var ratio = file.Length!.Value / usual;

            if (ratio is < AtLeast or > AtMost)
            {
                continue;
            }

            found.Add(Describe(show, file, held[file.Id].Single(), usual));
        }

        return found
            .OrderBy(file => file.ProbablyOne is not null)
            .ThenBy(file => file.Season)
            .ThenBy(file => file.Matched, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The seasons with a double episode in them where file names give other numbers than Sonarr has.</summary>
    public static List<OldEpisodeNames> FindOldNames(SonarrMatchShow show)
    {
        var held = show.Episodes.Where(episode => episode.FileId > 0).ToLookup(episode => episode.FileId);

        return show.Files
            .Select(file => (File: file, Episodes: held[file.Id].OrderBy(episode => episode.Number).ToList()))
            .Where(entry => HasOldName(show, entry.File))
            .GroupBy(entry => entry.File.Season)
            .Where(season => season.Any(entry => entry.Episodes.Count > 1 || NumbersIn(entry.File.RelativePath) is { } name && name.Last > name.First))
            .OrderBy(season => season.Key)
            .Select(season => new OldEpisodeNames(
                show.Id,
                show.Title,
                season.Key,
                season.OrderBy(entry => entry.Episodes[0].Number).Select(entry => new OldEpisodeName(entry.File.RelativePath, Label(entry.Episodes))).ToList()))
            .ToList();
    }

    /// <summary>Whether a file's name gives other episodes than Sonarr has it matched to.</summary>
    public static bool HasOldName(SonarrMatchShow show, SonarrMatchFile file)
    {
        var held = show.Episodes.Where(episode => episode.FileId == file.Id).OrderBy(episode => episode.Number).ToList();

        return held.Count > 0 && NumbersIn(file.RelativePath) is { } name && name != (held[0].Season, held[0].Number, held[^1].Number);
    }

    /// <summary>The season, and first and last episode, a file's name gives; null when it gives none.</summary>
    public static (int Season, int First, int Last)? NumbersIn(string path)
    {
        var match = EpisodeNumbers().Match(NameOf(path));

        if (!match.Success)
        {
            return null;
        }

        var numbers = match.Groups["episode"].Captures.Select(capture => int.Parse(capture.Value)).ToList();

        return (int.Parse(match.Groups["season"].Value), numbers.Min(), numbers.Max());
    }

    /// <summary>The path with other episode numbers in the file's name, and the rest of it as it was.</summary>
    public static string WithNumbers(string path, int first, int last)
    {
        var name = Path.GetFileName(path);
        var match = EpisodeNumbers().Match(Path.GetFileNameWithoutExtension(path));
        var text = match.Groups["episode"].Captures[0];
        var digits = $"D{text.Length}";
        var start = match.Value[..(text.Index - match.Index)];

        return Path.Combine(
            Path.GetDirectoryName(path) ?? string.Empty,
            name[..match.Index] + start + first.ToString(digits) + (last > first ? $"-{start[^1]}{last.ToString(digits)}" : string.Empty) + name[(match.Index + match.Length)..]);
    }

    /// <summary>What a file's name has before and after its episode numbers.</summary>
    internal static (string Before, string After) AroundNumbers(string path)
    {
        var name = NameOf(path);
        var match = EpisodeNumbers().Match(name);

        return (name[..match.Index], name[(match.Index + match.Length)..]);
    }

    /// <summary>"S03E17" or "S03E17-E18".</summary>
    public static string Label(IReadOnlyList<SonarrMatchEpisode> episodes) =>
        episodes.Count == 0
            ? "nothing"
            : $"S{episodes[0].Season:00}E{episodes[0].Number:00}" + (episodes.Count > 1 ? $"-E{episodes[^1].Number:00}" : string.Empty);

    private static DoubleEpisode Describe(SonarrMatchShow show, SonarrMatchFile file, SonarrMatchEpisode matched, TimeSpan usual)
    {
        var season = show.Episodes.Where(episode => episode.Season == matched.Season).OrderBy(episode => episode.Number).ToList();
        var at = season.IndexOf(matched);
        var options = new List<(DoubleEpisodeOption Option, int Strength)>();

        if (MoveUp(show, season, file, at) is { } forward)
        {
            options.Add(Weigh(show, season, file, at, forward));
        }

        // Named after its second half: the episode before it has no file.
        if (at > 0 && season[at - 1] is { FileId: 0, Aired: true } && season[at - 1].Number == matched.Number - 1)
        {
            options.Add(Weigh(show, season, file, at - 1, [(file, [at - 1, at])]));
        }

        var certain = options.Any(option => option.Strength >= 10);

        return new DoubleEpisode
        {
            SeriesId = show.Id,
            Show = show.Title,
            Season = matched.Season,
            Matched = Named(matched),
            RelativePath = file.RelativePath,
            SizeBytes = file.SizeBytes,
            Minutes = Minutes(file.Length!.Value),
            UsualMinutes = Minutes(usual),
            Options = options.OrderByDescending(option => option.Strength).Select(option => option.Option).ToList(),
            ProbablyOne =
                options.Count == 0
                    ? "No second episode fits: the ones around it have files of their own, all the way to the end of the season."
                    : !certain && matched.RuntimeMinutes >= AtLeast * usual.TotalMinutes
                        ? $"Sonarr lists this episode itself as {matched.RuntimeMinutes} minutes long."
                        : null
        };
    }

    /// <summary>
    /// The file takes the next episode too, and each later file moves up by
    /// one until an episode without a file takes up the slack. Null when
    /// there is none, or a later file isn't matched in a plain row.
    /// </summary>
    private static List<(SonarrMatchFile File, List<int> Takes)>? MoveUp(SonarrMatchShow show, List<SonarrMatchEpisode> season, SonarrMatchFile file, int at)
    {
        var moves = new List<(SonarrMatchFile File, List<int> Takes)> { (file, [at, at + 1]) };

        while (true)
        {
            var last = moves[^1].Takes[^1];

            if (last >= season.Count || !season[last].Aired || season[last].Number != season[last - 1].Number + 1)
            {
                return null;
            }

            if (season[last].FileId == 0)
            {
                return moves;
            }

            var next = show.Files.FirstOrDefault(other => other.Id == season[last].FileId);
            var held = show.Episodes.Where(episode => episode.FileId == season[last].FileId).Select(episode => season.IndexOf(episode)).Order().ToList();

            if (next is null || held[0] != last || held[^1] != last + held.Count - 1)
            {
                return null;
            }

            moves.Add((next, held.Select(index => index + 1).ToList()));
        }
    }

    private static (DoubleEpisodeOption Option, int Strength) Weigh(
        SonarrMatchShow show,
        List<SonarrMatchEpisode> season,
        SonarrMatchFile file,
        int first,
        List<(SonarrMatchFile File, List<int> Takes)> moves)
    {
        var pair = new[] { season[first], season[first + 1] };
        var why = new List<string>();
        var strength = 0;

        if (PartOf(pair[0].Title) is { Number: 1 } one && PartOf(pair[1].Title) is { Number: 2 } two && one.Name == two.Name)
        {
            why.Add("Their titles are parts 1 and 2 of one story.");
            strength += 10;
        }

        if (NumbersIn(file.RelativePath) is { } numbers && numbers == (pair[0].Season, pair[0].Number, pair[1].Number))
        {
            why.Add("The file's name gives both episodes.");
            strength += 10;
        }

        var later = moves.Skip(1).ToList();

        if (later.Count == 0)
        {
            var without = pair.Single(episode => episode.FileId == 0);

            why.Add($"{Label([without])} has no file of its own.");
            strength += without == pair[1] ? 3 : 2;
        }
        else
        {
            var gap = season[later[^1].Takes[^1]];

            why.Add($"{Label([gap])} has no file, so the {(later.Count == 1 ? "file" : $"{later.Count} files")} after it can move up by one.");
            strength += 1;
        }

        // A name with a title in it says more than one with only a number.
        var right = later.Count(move => HasTitle(show, move.File, season, move.Takes));
        var wrong = later.Count(move => HasTitle(show, move.File, season, move.Takes.Select(index => index - 1)) && !HasTitle(show, move.File, season, move.Takes));

        if (right > 0)
        {
            why.Add($"{right} of the later files already {(right == 1 ? "has" : "have")} the title of the episode {(right == 1 ? "it" : "they")} would move to in the name.");
        }

        var changes =
            moves
                .Select(move =>
                {
                    var before = show.Episodes.Where(episode => episode.FileId == move.File.Id).OrderBy(episode => episode.Number).ToList();
                    var after = move.Takes.Select(index => season[index]).ToList();

                    return new DoubleEpisodeChange(move.File.RelativePath, Named([.. before]), Named([.. after]), before.Select(episode => episode.Id).ToList(), after.Select(episode => episode.Id).ToList());
                })
                .ToList();

        return (
            new DoubleEpisodeOption(
                Named(pair),
                changes,
                why,
                wrong == 0
                    ? null
                    : $"{wrong} of the later files {(wrong == 1 ? "has" : "have")} the title of the episode {(wrong == 1 ? "it's" : "they're")} matched to now in the name. If Sonarr didn't give {(wrong == 1 ? "it that name" : "them those names")}, {(wrong == 1 ? "it is" : "they are")} probably right already."),
            strength);
    }

    /// <summary>The middle length of the season's other files, or of the show's when the season has too few.</summary>
    private static TimeSpan? UsualLength(List<SonarrMatchFile> singles, SonarrMatchFile file)
    {
        var others = singles.Where(other => other.Id != file.Id).ToList();
        var season = others.Where(other => other.Season == file.Season).ToList();
        var lengths = (season.Count >= EnoughFiles ? season : others).Select(other => other.Length!.Value).Order().ToList();

        return lengths.Count < EnoughFiles ? null : lengths[(lengths.Count - 1) / 2];
    }

    private static bool HasTitle(SonarrMatchShow show, SonarrMatchFile file, List<SonarrMatchEpisode> season, IEnumerable<int> indexes) =>
        HasTitle(show.Title, file.RelativePath, indexes.Select(index => season[index].Title));

    internal static bool HasTitle(string show, string path, IEnumerable<string> titles)
    {
        var name = Plain(NameOf(path));
        var title = Plain(show);

        // The show's own name could hold an episode's title.
        if (title.Length > 0 && name.StartsWith(title, StringComparison.Ordinal))
        {
            name = name[title.Length..];
        }

        return titles.Select(Plain).Any(wanted => wanted.Length >= 5 && name.Contains(wanted, StringComparison.Ordinal));
    }

    private static (string Name, int Number)? PartOf(string title)
    {
        var match = Part().Match(title);

        return match.Success
            ? (Plain(title[..match.Index]),
               match.Groups["part"].Value.ToLowerInvariant() switch { "1" or "i" or "one" => 1, "2" or "ii" or "two" => 2, _ => 0 })
            : null;
    }

    /// <summary>"The Lighthouse (1)" and "The Lighthouse, Part 2" as "The Lighthouse"; any other title as it is.</summary>
    internal static string WithoutPart(string title) =>
        Part().Match(title) is { Success: true, Index: > 0 } match ? title[..match.Index] : title;

    private static string Named(params SonarrMatchEpisode[] episodes) =>
        $"{Label(episodes)} - {string.Join(" + ", episodes.Select(episode => episode.Title))}";

    internal static string Plain(string text) =>
        string.Concat(text.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    internal static string NameOf(string path) =>
        Path.GetFileNameWithoutExtension(path.Replace('\\', '/').Split('/')[^1]);

    private static int Minutes(TimeSpan length) => (int)Math.Round(length.TotalMinutes);

    // S03E17, S03E17-E18, S03E17E18, S03E17-18, S03E17.S03E18 - but not the 720 of S03E17-720p.
    [GeneratedRegex(@"\bS(?<season>\d{1,4})[ ._]?E(?<episode>\d{1,4})(?:(?:[ ._]?-?[ ._]?(?:S\d{1,4})?E|-)(?<episode>\d{1,3})(?![\dpi]))*", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex EpisodeNumbers();

    // "The Lighthouse (1)", "The Lighthouse, Part 2", "The Lighthouse: Part Two"
    [GeneratedRegex(@"[\s,:\-]*(?:\((?:part\s*)?(?<part>\d|i{1,3}|one|two)\)|\bpart\s+(?<part>\d|i{1,3}|one|two))\s*$", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex Part();
}
