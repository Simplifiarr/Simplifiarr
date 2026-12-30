using System.Globalization;
using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>One episode in a show's list. Absolute is its running number, counted from the show's first episode.</summary>
public sealed record ListedEpisode(int Season, int Number, int? Absolute, string Aired, string TvdbId, string Title)
{
    public string Code => EpisodeNumbers.Code(Season, Number);
}

/// <summary>Every episode of a show, and (from Sonarr) which file holds which.</summary>
public sealed record EpisodeList(string Source, bool IsAnime, IReadOnlyList<ListedEpisode> Episodes)
{
    /// <summary>A file's path (see <see cref="EpisodeNumbers.PathKey"/>) and the episodes in it.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<ListedEpisode>> Files { get; init; } = new Dictionary<string, IReadOnlyList<ListedEpisode>>();
}

/// <summary>Which episode a file is, and what says so.</summary>
public sealed record NumberedEpisode
{
    /// <summary>Null when it couldn't be told, with <see cref="Why"/>.</summary>
    public ListedEpisode? Episode { get; init; }

    /// <summary>Every episode in a file that holds several, <see cref="Episode"/> first, when it's known which they are.</summary>
    public IReadOnlyList<ListedEpisode> All { get; init; } = [];

    /// <summary>The file holds several episodes, so no single one's details fit it.</summary>
    public bool IsSeveral { get; init; }

    /// <summary>False: the best reading there is, but it needs a look.</summary>
    public bool IsCertain { get; init; } = true;

    /// <summary>What says so, as the end of a sentence; or why it couldn't be told.</summary>
    public string Why { get; init; } = string.Empty;

    /// <summary>Whose list it is in.</summary>
    public string Source { get; init; } = string.Empty;
}

/// <summary>
/// Works out which episode a file is when the media server's own number for
/// it can't be relied on: a running number ("Show 027"), an air date
/// ("Show.2026.11.30"), or a name the server misread because the title has a
/// number in it ("Show 03x11 40 Boats"). Asks nothing and changes nothing.
/// </summary>
public static partial class EpisodeNumbers
{
    /// <summary>More than this apart, "S01E05-105" isn't a range of episodes.</summary>
    private const int LongestRange = 3;

    public static string Code(int season, int episode) => $"S{season:00}E{episode:00}";

    /// <summary>"S03E11", "3x11" or "s3 e11" as its numbers; null when it's something else.</summary>
    public static (int Season, int Episode)? Parse(string? text) =>
        TypedCode().Match(text ?? string.Empty) is { Success: true } match
            ? (int.Parse(match.Groups["season"].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups["episode"].Value, CultureInfo.InvariantCulture))
            : null;

    public static string PathKey(string path) => path.Replace('\\', '/').TrimEnd('/').ToLowerInvariant();

    /// <summary>The season and episode(s) a file's name gives as "S03E11" or "03x11"; null when it gives none.</summary>
    public static (int Season, int First, int Last)? CodeIn(string path, string show = "")
    {
        var name = WithoutShow(NameOf(path), show);
        var match = SeasonAndEpisode().Match(name);

        if (!match.Success)
        {
            match = SeasonXEpisode().Match(name);
        }

        if (!match.Success)
        {
            return null;
        }

        var numbers = match.Groups["episode"].Captures.Select(capture => int.Parse(capture.Value, CultureInfo.InvariantCulture)).ToList();
        var last = numbers.Max();

        return (
            int.Parse(match.Groups["season"].Value, CultureInfo.InvariantCulture),
            numbers[0],
            last > numbers[0] && last - numbers[0] <= LongestRange ? last : numbers[0]);
    }

    /// <summary>The lone number in a file's name ("Show 027", "[Group] Show - 27v2 [1080p]"); null when there is none, or it's a special.</summary>
    public static int? RunningNumberIn(string path, string show = "")
    {
        var full = NameOf(path);

        if (Special().IsMatch(full))
        {
            return null;
        }

        var name = Brackets().Replace(full, " ");

        if (!name.Trim().Contains(' '))
        {
            name = name.Replace('.', ' ').Replace('_', ' ');
        }

        if (Quality().Match(name) is { Success: true, Index: > 0 } quality)
        {
            name = name[..quality.Index];
        }

        name = WithoutShow(name.Trim(), show);

        foreach (var pattern in new[] { AfterDash(), AfterWord(), AtStart(), Alone() })
        {
            if (Number(pattern.Match(name)) is { } number)
            {
                return number;
            }
        }

        return Number(InBrackets().Match(full));

        // A year isn't an episode, and neither is a 0.
        static int? Number(Match match) =>
            match.Success && int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture) is var number and > 0 and not (>= 1900 and < 2100) ? number : null;
    }

    /// <summary>
    /// Whether an episode's number needs working out: it has none (or half
    /// of one), its name says another, or it's anime, which often goes by
    /// running numbers.
    /// </summary>
    public static bool NeedsLook(MetadataItem episode, bool anime)
    {
        if (anime || episode.EpisodeCode.Length == 0)
        {
            return true;
        }

        return CodeIn(episode.Path, episode.SeriesName) is { } code
            ? (code.Season, code.First) != (episode.Season, episode.Episode)
            : !MetadataPlanner.FileNameHasEpisode(episode) || MetadataPlanner.AirDateIn(NameOf(episode.Path)) is not null;
    }

    /// <summary>
    /// Which episode a file is. Null: nothing says otherwise than the media
    /// server does, or nothing says anything.
    /// </summary>
    /// <param name="list">The show's episodes; null when no one could be asked.</param>
    /// <param name="beside">The show's files in the same folder, which tell what their numbers count.</param>
    public static NumberedEpisode? Resolve(MetadataItem item, EpisodeList? list, bool anime, IReadOnlyList<string> beside)
    {
        anime |= list?.IsAnime == true;

        var blank = item.EpisodeCode.Length == 0;
        var code = CodeIn(item.Path, item.SeriesName);
        var saysSo = !blank && code is { } own && (own.Season, own.First) == (item.Season, item.Episode);

        // Sonarr has this very file: it knows, except where it is out of step
        // with a name the server follows (Double episodes lists those).
        if (list is not null && !(saysSo && !anime) && list.Files.TryGetValue(PathKey(item.Path), out var held) && held.Count > 0)
        {
            return held.Count > 1
                ? new NumberedEpisode { IsSeveral = true }
                : Found(held[0], $"{list.Source} has this file as {held[0].Code}");
        }

        if (code is { } several && several.Last > several.First)
        {
            return new NumberedEpisode { IsSeveral = true };
        }

        var episodes = list?.Episodes ?? [];

        if (blank && item.IdFrom("tvdb") is { Length: > 0 } id && episodes.FirstOrDefault(episode => episode.TvdbId == id) is { } byId)
        {
            return Found(byId, $"the TVDB id it has is {byId.Code}'s");
        }

        if (code is { } named)
        {
            if (episodes.FirstOrDefault(episode => episode.Season == named.Season && episode.Number == named.First) is { } exact)
            {
                return Found(exact, $"its file name says {exact.Code}");
            }

            // "S01E27" of a season with 26: numbered through from the start.
            if (anime &&
                Running(episodes, named.First) is { } running &&
                (named.Season == 1 || running.Episode.Season == named.Season))
            {
                return Found(running.Episode, $"its file name has the running number {named.First}, which is {running.Episode.Code}", running.IsListed || HasTitleOf(item, running.Episode));
            }

            // Not in the list, or there is no list: the name still says it.
            return blank || !saysSo ? Found(new ListedEpisode(named.Season, named.First, null, string.Empty, string.Empty, string.Empty), $"its file name says {Code(named.Season, named.First)}") : null;
        }

        if (MetadataPlanner.AirDateIn(NameOf(item.Path)) is { } date)
        {
            var aired = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var that = episodes.Where(episode => episode.Aired == aired).ToList();

            if (that.Count > 1)
            {
                that = that.Where(episode => HasTitleOf(item, episode)).ToList() is { Count: 1 } titled ? titled : that.Where(episode => episode.Season > 0).ToList();
            }

            return that.Count == 1
                ? Found(that[0], $"the episode that aired on {aired} is {that[0].Code}")
                : list is null
                    ? null
                    : new NumberedEpisode
                    {
                        Source = list.Source,
                        IsCertain = false,
                        Why = that.Count == 0
                            ? $"{list.Source} has no episode of this show that aired on {aired}."
                            : $"{list.Source} has {that.Count} episodes of this show that aired on {aired}."
                    };
        }

        if (RunningNumberIn(item.Path, item.SeriesName) is { } number && episodes.Count > 0 && ByRunningNumber(item, episodes, number, beside, anime) is { } counted)
        {
            return counted.Episode is null ? counted : counted with { Source = list!.Source };
        }

        // Its title is all there is to go by.
        return blank && episodes.Where(episode => HasTitleOf(item, episode)).Take(2).ToList() is { Count: 1 } only
            ? Found(only[0], $"it has the title of {only[0].Code}")
            : null;

        NumberedEpisode Found(ListedEpisode episode, string why, bool certain = true) =>
            new() { Episode = episode, Why = why, IsCertain = certain, Source = list?.Source ?? "file name" };
    }

    /// <summary>
    /// For an episode whose number is right by its file name: itself, when
    /// the details it has are those of another one in the list. Null when
    /// they aren't, or when it can't be told which of the two the file is.
    /// </summary>
    public static NumberedEpisode? WithOthersDetails(MetadataItem item, EpisodeList list)
    {
        if (CodeIn(item.Path, item.SeriesName) is not { } code || code.Last > code.First || (code.Season, code.First) != (item.Season, item.Episode) ||
            list.Episodes.FirstOrDefault(episode => episode.Season == code.Season && episode.Number == code.First) is not { } own ||
            HasTitleOf(item, own) ||
            list.Episodes.FirstOrDefault(episode => episode.Season == code.Season && episode.Number != code.First && HasTitleOf(item, episode)) is not { } other)
        {
            return null;
        }

        // The file has to say it too: by the title in its name, or by being the one Sonarr has there.
        var name = TmdbMovieSource.Normal(WithoutShow(NameOf(item.Path), item.SeriesName)).Replace(" ", string.Empty);
        var named = Has(own) && !(Has(other) && !Normal(own).Contains(Normal(other), StringComparison.Ordinal));
        var held = list.Files.TryGetValue(PathKey(item.Path), out var holds) && holds.Count == 1 && holds[0] == own;

        return named || held && !Has(other)
            ? new NumberedEpisode
            {
                Episode = own,
                Source = list.Source,
                Why = $"{list.Source} has {own.Code} as \"{own.Title}\", and \"{other.Title}\" is {other.Code} there. The site Jellyfin asked counts this season's episodes differently"
            }
            : null;

        static string Normal(ListedEpisode episode) => TmdbMovieSource.Normal(episode.Title).Replace(" ", string.Empty);

        bool Has(ListedEpisode episode) => Normal(episode) is { Length: >= 5 } title && name.Contains(title, StringComparison.Ordinal);
    }

    /// <summary>
    /// The same for a file with several episodes: all of them, when its title
    /// ("One / Other", as Jellyfin joins them) has one that isn't in the file.
    /// </summary>
    public static NumberedEpisode? SeveralWithOthersDetails(MetadataItem item, EpisodeList list)
    {
        if (CodeIn(item.Path, item.SeriesName) is not { } code || (code.Season, code.First, code.Last) != (item.Season, item.Episode, item.EpisodeEnd))
        {
            return null;
        }

        var season = list.Episodes.Where(episode => episode.Season == code.Season).OrderBy(episode => episode.Number).ToList();
        var own = season.Where(episode => episode.Number >= code.First && episode.Number <= code.Last).ToList();

        if (own.Count != code.Last - code.First + 1)
        {
            return null;
        }

        var titles = (item.Get(MetadataFields.Title).FirstOrDefault() ?? string.Empty).Split(" / ").Select(Normal).Where(title => title.Length >= 3).ToList();

        if (season.Except(own).FirstOrDefault(episode => !own.Any(mine => IsSame(mine, Normal(episode.Title))) && titles.Any(title => IsSame(episode, title))) is not { } other)
        {
            return null;
        }

        // The file has to say it too, as for a single one.
        var name = Normal(WithoutShow(NameOf(item.Path), item.SeriesName));
        var held = list.Files.TryGetValue(PathKey(item.Path), out var holds) && holds.SequenceEqual(own);

        return own.Any(Has) || held && !Has(other)
            ? new NumberedEpisode
            {
                Episode = own[0],
                All = own,
                Source = list.Source,
                Why = $"{list.Source} has {own[0].Code} to {own[^1].Code} as \"{TitleOf(own.Select(episode => episode.Title))}\", and \"{other.Title}\" is {other.Code} there. The site Jellyfin asked counts this season's episodes differently"
            }
            : null;

        static string Normal(string title) => TmdbMovieSource.Normal(title).Replace(" ", string.Empty);

        static bool IsSame(ListedEpisode episode, string title) => title == Normal(episode.Title) || title == Normal(DoubleEpisodePlanner.WithoutPart(episode.Title));

        bool Has(ListedEpisode episode) => Normal(DoubleEpisodePlanner.WithoutPart(episode.Title)) is { Length: >= 5 } title && name.Contains(title, StringComparison.Ordinal);
    }

    /// <summary>One title for several episodes: "The Lighthouse" for its two parts, else "One / Other".</summary>
    public static string TitleOf(IEnumerable<string> titles)
    {
        var all = titles.Where(title => title.Length > 0).ToList();
        var names = all.Select(DoubleEpisodePlanner.WithoutPart).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        return names.Count == 1 ? names[0] : string.Join(" / ", all.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static NumberedEpisode? ByRunningNumber(MetadataItem item, IReadOnlyList<ListedEpisode> episodes, int number, IReadOnlyList<string> beside, bool anime)
    {
        var folder = SeasonFolders.NumberOf(Path.GetFileName(Path.GetDirectoryName(item.Path.Replace('\\', '/')) ?? string.Empty))?.Season;
        var season = SeasonIn(WithoutShow(NameOf(item.Path), item.SeriesName)) ?? folder;

        if (season == 0)
        {
            return null;
        }

        var running = Running(episodes, number);
        var within = season is null ? null : episodes.FirstOrDefault(episode => episode.Season == season && episode.Number == number);

        // Only anime goes by running numbers. For another show it has to have the title too.
        if (!anime)
        {
            return new[] { running?.Episode, within }.OfType<ListedEpisode>().FirstOrDefault(episode => HasTitleOf(item, episode)) is { } titled
                ? new NumberedEpisode { Episode = titled, Why = $"it has the number and title of {titled.Code}" }
                : null;
        }

        if (running is null && within is null)
        {
            return new NumberedEpisode
            {
                IsCertain = false,
                Why = $"Its file name has the number {number}, but the show has no such episode in the list."
            };
        }

        if (running is { } same && same.Episode == within)
        {
            return AsRunning(same);
        }

        if (new[] { running?.Episode, within }.OfType<ListedEpisode>().Where(episode => HasTitleOf(item, episode)).Distinct().ToList() is { Count: 1 } one)
        {
            return one[0] == within ? AsWithin(within) : AsRunning(running!.Value);
        }

        if (within is null)
        {
            return AsRunning(running!.Value);
        }

        // The number fits both ways. In its season's folder a running number
        // has to land in that season.
        if (running is not { } counted || counted.Episode.Season != season)
        {
            return AsWithin(within);
        }

        // The files beside it tell: past the season's end they count through,
        // and below its first running number they count from its start.
        var last = episodes.Where(episode => episode.Season == season).Max(episode => episode.Number);
        var first = episodes.Where(episode => episode.Season < season && episode.Season > 0).Count() + 1;
        var numbers = beside.Select(path => RunningNumberIn(path, item.SeriesName)).OfType<int>().ToList();
        var past = numbers.Any(other => other > last);
        var below = numbers.Any(other => other < first);

        return past == below
            ? new NumberedEpisode
            {
                IsCertain = false,
                Why = $"Its file name has the number {number}, which could be {within.Code} or, counted from the first episode, {counted.Episode.Code}."
            }
            : past ? AsRunning(counted) : AsWithin(within);

        NumberedEpisode AsRunning((ListedEpisode Episode, bool IsListed) found) =>
            new()
            {
                Episode = found.Episode,
                IsCertain = found.IsListed || HasTitleOf(item, found.Episode),
                Why = $"episode {number}, counted from the first, is {found.Episode.Code}"
            };

        NumberedEpisode AsWithin(ListedEpisode found) =>
            new() { Episode = found, Why = $"episode {number} of its season is {found.Code}" };
    }

    /// <summary>
    /// The episode with this running number. Where the list has none at all
    /// they are counted out, which isn't as sure.
    /// </summary>
    private static (ListedEpisode Episode, bool IsListed)? Running(IReadOnlyList<ListedEpisode> episodes, int number)
    {
        var regular = episodes.Where(episode => episode.Season > 0).ToList();

        if (regular.Any(episode => episode.Absolute is not null))
        {
            return regular.Where(episode => episode.Absolute == number).Take(2).ToList() is { Count: 1 } found ? (found[0], true) : null;
        }

        return regular.OrderBy(episode => episode.Season).ThenBy(episode => episode.Number).ElementAtOrDefault(number - 1) is { } counted ? (counted, false) : null;
    }

    /// <summary>Whether its title now is this episode's: its real one, not one made from the file name.</summary>
    public static bool HasTitleOf(MetadataItem item, ListedEpisode episode) =>
        !MetadataPlanner.HasPlaceholderTitle(item) &&
        TmdbMovieSource.Normal(item.Get(MetadataFields.Title).FirstOrDefault() ?? string.Empty) is { Length: >= 3 } title &&
        title == TmdbMovieSource.Normal(episode.Title);

    /// <summary>"S2", "Season 2" or "2nd Season" in a name without an episode's code.</summary>
    private static int? SeasonIn(string name) =>
        SeasonAlone().Match(name) is { Success: true } match ? int.Parse(match.Groups["season"].Value, CultureInfo.InvariantCulture) : null;

    // The show's own name can have a number in it.
    private static string WithoutShow(string name, string show)
    {
        var words = show.Split([' ', '.', '_', '-', ':'], StringSplitOptions.RemoveEmptyEntries);

        if (words.Length == 0 || !words.Any(word => word.Any(char.IsAsciiDigit)))
        {
            return name;
        }

        var match = Regex.Match(name, @"^(?:\s*\[[^\]]*\]\s*)?" + string.Join(@"[\s._:\-]+", words.Select(Regex.Escape)) + @"(?!\w)", RegexOptions.IgnoreCase);

        return match.Success ? name[match.Length..] : name;
    }

    private static string NameOf(string path) => Path.GetFileNameWithoutExtension(path.Replace('\\', '/').Split('/')[^1]);

    [GeneratedRegex(@"^\s*(?:S\s*(?<season>\d{1,4})\s*E|(?<season>\d{1,4})\s*x)\s*(?<episode>\d{1,4})\s*$", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex TypedCode();

    [GeneratedRegex(@"(?<![A-Za-z0-9])S(?<season>\d{1,4})[ ._-]*E(?<episode>\d{1,4})(?:(?:[ ._]?-?[ ._]?E|-)(?<episode>\d{1,4})(?![\dpi]))*", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex SeasonAndEpisode();

    // Never the 1920x1080 of a picture's size.
    [GeneratedRegex(@"(?<![A-Za-z0-9.])(?<season>\d{1,2})x(?<episode>\d{1,3})(?:-(?:\d{1,2}x)?(?<episode>\d{1,3})(?![\dpi]))*(?!\d)", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex SeasonXEpisode();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:S(?:eason)?[ ._]?(?<season>\d{1,2})|(?<season>\d{1,2})(?:st|nd|rd|th)[ ._]season)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex SeasonAlone();

    [GeneratedRegex(@"(?<![A-Za-z])(OVA|OAD|ONA|SP|Specials?|NCOP|NCED|Movie|Film)\d*(?![A-Za-z])", RegexOptions.IgnoreCase)]
    private static partial Regex Special();

    [GeneratedRegex(@"\[[^\]]*\]|\([^)]*\)")]
    private static partial Regex Brackets();

    [GeneratedRegex(@"\b(\d{3,4}[pi]|BluRay|Blu-Ray|BDRip|WEB-?DL|WEB|WEBRip|HDTV|DVDRip|[xh]\.?26[45]|HEVC|REMUX)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Quality();

    // Each: not half of "1.11" or "13.5", and "27v2" is still 27.
    [GeneratedRegex(@"\s-\s*(?<number>\d{1,4})(v\d)?(?=$|[\s_-])", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex AfterDash();

    [GeneratedRegex(@"(?<![A-Za-z])E(p|pisode)?[\s._]*(?<number>\d{1,4})(v\d)?(?=$|[\s_-])", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex AfterWord();

    [GeneratedRegex(@"^\s*(?<number>\d{1,4})(v\d)?(?=$|[\s_-])", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex AtStart();

    [GeneratedRegex(@"(?<=[\s_])(?<number>\d{2,4})(v\d)?(?=$|[\s_-])", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex Alone();

    [GeneratedRegex(@"\[(?<number>\d{1,4})(v\d)?\]", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex InBrackets();
}
