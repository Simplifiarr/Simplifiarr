using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Utilities;

/// <summary>
/// What to ask the indexers for a torrent. The bare title ("pier") brings
/// back hundreds of results and pushes the one release that matters out of
/// them, so the search names the episode, season or year: "Grey Tide S01E03",
/// "Grey Tide S01", "Pier 2024". When that finds nothing of the right size, the
/// release's own name is tried, which other trackers often keep.
/// </summary>
public static partial class CrossSeedQuery
{
    [GeneratedRegex(@"^\s*(www\.)?[a-z0-9-]+\.(org|com|net|to|cc|me)\s*-\s*", RegexOptions.IgnoreCase)]
    private static partial Regex SitePrefix();

    [GeneratedRegex(@"\.(mkv|mp4|avi|m4v|ts|wmv|mov)$", RegexOptions.IgnoreCase)]
    private static partial Regex VideoExtension();

    [GeneratedRegex(@"[._]+")]
    private static partial Regex Separators();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();

    public static IReadOnlyList<string> For(ParsedRelease parsed, string torrentName)
    {
        var name = Clean(torrentName);
        var title = parsed.NormalizedTitle.Trim();

        var queries = new List<string>();

        if (title.Length > 0)
        {
            var specific =
                parsed.AirDate is { } aired ? $"{title} {aired:yyyy MM dd}"
                : parsed.Season is { } season && parsed.Episode is { } episode ? $"{title} S{season:00}E{episode:00}"
                : parsed.Season is { } packSeason ? $"{title} S{packSeason:00}"
                : parsed.Year is { } year ? $"{title} {year}"
                : null;

            if (specific is not null)
            {
                queries.Add(specific);
            }
        }

        if (name.Length > 0 && !queries.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            queries.Add(name);
        }

        if (queries.Count == 0 && title.Length > 0)
        {
            queries.Add(title);
        }

        return queries;
    }

    /// <summary>The release name as words: no site in front, no extension, spaces for dots.</summary>
    public static string Clean(string torrentName)
    {
        var name = SitePrefix().Replace(torrentName, string.Empty);

        name = VideoExtension().Replace(name, string.Empty);
        name = Separators().Replace(name, " ");

        return Spaces().Replace(name, " ").Trim();
    }
}
