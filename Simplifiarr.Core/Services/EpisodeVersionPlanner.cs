using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services.Metadata;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Works out how a show's other copies have to be named so Jellyfin takes
/// them for versions of one episode: in the season folder of Sonarr's file,
/// under its name, with what tells the copy apart at the end
/// ("Show - S01E03 - Title - DVD.avi"). Sonarr's own files stay as they are.
/// </summary>
public static partial class EpisodeVersionPlanner
{
    private static readonly HashSet<string> ExtraFolders =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "extras", "extra", "trailers", "trailer", "featurettes", "samples", "sample", "behind the scenes", "deleted scenes",
            "interviews", "scenes", "shorts", "clips", "other", "backdrops"
        };

    /// <param name="videos">Every video in the show's folder.</param>
    /// <param name="exists">Whether a name is taken.</param>
    public static (List<SeasonVersions> Seasons, List<EpisodeVersionLeft> Left) Plan(SonarrMatchShow show, IEnumerable<string> videos, Func<string, bool> exists)
    {
        var known = show.Files.Select(file => Same(file.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var held = show.Episodes.Where(episode => episode.FileId > 0).ToLookup(episode => episode.FileId);
        var titles = show.Episodes.ToLookup(episode => episode.Season);
        var left = new List<EpisodeVersionLeft>();
        var moves = new List<(int Season, int Episode, EpisodeVersionMove Move)>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var mains =
            show.Files
                .Where(file => held[file.Id].Any())
                .Select(file => (File: file, Episodes: held[file.Id].OrderBy(episode => episode.Number).ToList()))
                .GroupBy(main => (main.Episodes[0].Season, main.Episodes[0].Number))
                .ToDictionary(group => group.Key, group => group.First());

        foreach (var path in videos.Where(path => !known.Contains(Same(path))).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (IsExtra(show.Folder, path) || DoubleEpisodePlanner.NumbersIn(path) is not { } name)
            {
                continue;
            }

            // Sonarr has no file for it: there is nothing to put it with.
            if (!mains.TryGetValue((name.Season, name.First), out var main))
            {
                if (mains.Values.FirstOrDefault(other => other.Episodes[0].Season == name.Season && other.Episodes[0].Number < name.First && other.Episodes[^1].Number >= name.First) is { File: { } around })
                {
                    Leave($"It is a part of {NameOf(around.Path)}, which holds several episodes.");
                }

                continue;
            }

            if (DoubleEpisodePlanner.NumbersIn(main.File.Path) is not { } mainName || (mainName.First, mainName.Last) != (main.Episodes[0].Number, main.Episodes[^1].Number))
            {
                Leave($"The name of Sonarr's own file, {NameOf(main.File.Path)}, doesn't have the number Sonarr has it under. Double episodes can rename it.");
                continue;
            }

            if (name.Last != mainName.Last)
            {
                Leave($"It doesn't hold the same episodes as {NameOf(main.File.Path)}. Look at the season in Double episodes first.");
                continue;
            }

            // The title of another episode than its number says: joined, it would be hidden behind the wrong one.
            var others = titles[name.Season].Except(main.Episodes).Select(episode => episode.Title).Where(title => main.Episodes.All(own => !Contains(own.Title, title)));

            if (DoubleEpisodePlanner.HasTitle(show.Title, path, others) && !DoubleEpisodePlanner.HasTitle(show.Title, path, main.Episodes.Select(episode => episode.Title)))
            {
                Leave("Its name has the title of another episode than its number.");
                continue;
            }

            var (_, label) = Split(path, main.Episodes);

            if (OnePart().IsMatch(DoubleEpisodePlanner.NameOf(path)))
            {
                Leave("It looks like one part of an episode in several files.");
                continue;
            }

            var folder = Path.GetDirectoryName(main.File.Path)!;
            var (before, _) = Split(main.File.Path, main.Episodes);

            if (Same(Path.GetDirectoryName(path)!).Equals(Same(folder), StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileNameWithoutExtension(path).StartsWith(before + " - ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string target;
            var number = 1;

            do
            {
                number++;
                target = Path.Combine(folder, $"{before} - {(label.Length == 0 ? $"Version {number}" : number == 2 ? label : $"{label} {number - 1}")}{Path.GetExtension(path)}");
            }
            while (taken.Contains(Stem(target)) || exists(target));

            taken.Add(Stem(target));
            moves.Add((name.Season, name.First, new EpisodeVersionMove(path, target, NameOf(main.File.Path))));

            void Leave(string why) => left.Add(new EpisodeVersionLeft(show.Title, path, why));
        }

        return (
            moves.GroupBy(move => move.Season)
                .OrderBy(group => group.Key)
                .Select(group => new SeasonVersions(show.Id, show.Title, group.Key, [.. group.OrderBy(move => move.Episode).Select(move => move.Move)]))
                .ToList(),
            left);
    }

    /// <summary>
    /// A name in two: up to and with the episode's title, and what the copy
    /// is ("DVD", "WEBRip-1080p"), which is empty when nothing says.
    /// </summary>
    public static (string Name, string Version) Split(string path, IReadOnlyList<SonarrMatchEpisode> episodes)
    {
        var (_, after) = DoubleEpisodePlanner.AroundNumbers(path);
        var whole = DoubleEpisodePlanner.NameOf(path);
        var words = EpisodeVersionFinder.Word().Matches(after).ToList();
        var skip = 0;

        // The title can hold a word like "Web", so it goes first.
        foreach (var title in episodes.Select(episode => EpisodeVersionFinder.Words(episode.Title)))
        {
            if (title.Length > 0 && words.Skip(skip).Take(title.Length).Select(word => word.Value.ToLowerInvariant()).SequenceEqual(title))
            {
                skip += title.Length;
            }
        }

        var at = words.Skip(skip).FirstOrDefault(word => EpisodeVersionFinder.Source().IsMatch(word.Value.ToLowerInvariant()))?.Index;

        // A word of your own after the title: " - Director's cut".
        if (at is null && skip > 0 && skip < words.Count)
        {
            at = words[skip].Index;
        }

        return at is null
            ? (whole.TrimEnd(' ', '.', '_', '-'), string.Empty)
            : (whole[..(whole.Length - after.Length + at.Value)].TrimEnd(' ', '.', '_', '-', '[', '('),
               Brackets().Replace(after[at.Value..], " ").Trim(' ', '.', '_', '-'));
    }

    private static bool IsExtra(string show, string path)
    {
        var inside = Same(path)[Math.Min(Same(path).Length, Same(show).Length)..].Split('/', StringSplitOptions.RemoveEmptyEntries);

        return inside.SkipLast(1).Any(ExtraFolders.Contains) || Extra().IsMatch(DoubleEpisodePlanner.NameOf(path));
    }

    private static bool Contains(string title, string other) =>
        DoubleEpisodePlanner.Plain(title).Contains(DoubleEpisodePlanner.Plain(other), StringComparison.Ordinal);

    // Two copies with one name but for the extension would share their subtitles.
    private static string Stem(string path) => Same(Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path)));

    private static string NameOf(string path) => path.Replace('\\', '/').Split('/')[^1];

    private static string Same(string path) => path.Replace('\\', '/').TrimEnd('/');

    [GeneratedRegex(@"[\[\]()\s]+")]
    private static partial Regex Brackets();

    [GeneratedRegex(@"(?<![a-z])(cd|disc|disk|part|pt|dvd)[ ._-]?\d$", RegexOptions.IgnoreCase)]
    private static partial Regex OnePart();

    [GeneratedRegex(@"(^|[ ._-])(sample|trailer|featurette|behindthescenes|deleted|interview|scene|short|clip)$", RegexOptions.IgnoreCase)]
    private static partial Regex Extra();
}
