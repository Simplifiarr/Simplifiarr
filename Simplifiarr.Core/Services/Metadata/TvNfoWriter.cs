using System.Globalization;
using System.Xml.Linq;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// Where a show's and an episode's .nfo and pictures go, in the layout
/// Kodi and Jellyfin read: tvshow.nfo, poster.jpg and fanart.jpg in the
/// show's folder; "episode.nfo" and "episode-thumb.jpg" beside each episode.
/// </summary>
public static class TvNfoWriter
{
    public const string SeriesRoot = "tvshow";
    public const string EpisodeRoot = "episodedetails";

    /// <summary>The show's tvshow.nfo, or null (with why) when one is there that isn't a show's.</summary>
    public static string? SeriesNfoPath(string folder, out string? problem)
    {
        problem = null;

        var path = Path.Combine(folder, "tvshow.nfo");

        if (File.Exists(path) && !MovieNfoWriter.IsNfo(path, SeriesRoot))
        {
            problem = "Its tvshow.nfo isn't a show's details, so it was left alone.";

            return null;
        }

        return path;
    }

    /// <summary>The episode's own .nfo, or null (with why) when that name is taken by a release's notes.</summary>
    public static string? EpisodeNfoPath(string videoPath, out string? problem)
    {
        problem = null;

        var path = Path.Combine(Path.GetDirectoryName(videoPath) ?? string.Empty, Path.GetFileNameWithoutExtension(videoPath) + ".nfo");

        if (File.Exists(path) && !MovieNfoWriter.IsNfo(path, EpisodeRoot))
        {
            problem = "There's already a .nfo with the episode's name that isn't metadata (a release's notes), so it was left alone. Junk Cleanup can remove it.";

            return null;
        }

        return path;
    }

    /// <summary>"poster" or "fanart" in the show's folder.</summary>
    public static string SeriesPicturePath(string folder, string kind, string extension) =>
        Path.Combine(folder, kind + extension);

    public static string EpisodeThumbPath(string videoPath, string extension) =>
        Path.Combine(Path.GetDirectoryName(videoPath) ?? string.Empty, $"{Path.GetFileNameWithoutExtension(videoPath)}-thumb{extension}");

    public static string WriteSeries(string? existing, IEnumerable<MetadataChange> changes) =>
        MovieNfoWriter.Write(existing, changes, SeriesRoot, "tvdb");

    /// <summary>
    /// A new episode .nfo also says which season and episode it is: the ones
    /// the server has. Another number is only written as a change of its own.
    /// </summary>
    public static string WriteEpisode(string? existing, IEnumerable<MetadataChange> changes, MetadataItem episode) =>
        MovieNfoWriter.Write(
            existing,
            changes,
            EpisodeRoot,
            "tvdb",
            (EpisodeNumbers.Parse(episode.Get(MetadataFields.Number).FirstOrDefault())
             ?? (episode.Known is null && episode.Season is { } season && episode.Episode is { } number ? (season, number) : null)) is var (inSeason, numbered)
                ?
                [
                    new XElement("season", inSeason.ToString(CultureInfo.InvariantCulture)),
                    new XElement("episode", numbered.ToString(CultureInfo.InvariantCulture)),
                    // Without it Jellyfin would take a file with several for the first one alone.
                    .. episode.IsMultiEpisode ? [new XElement("episodenumberend", episode.EpisodeEnd!.Value.ToString(CultureInfo.InvariantCulture))] : Array.Empty<XElement>()
                ]
                : null);
}
