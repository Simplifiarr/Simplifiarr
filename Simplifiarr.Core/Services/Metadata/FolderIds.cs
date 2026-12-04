using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// The ids a show's or film's own folder (or file) name carries, the way
/// Jellyfin, Sonarr and Radarr write them: "[tvdbid-81189]", "{tmdb-603}",
/// "[imdbid-tt0133093]". They say which title it is before any search.
/// </summary>
public static partial class FolderIds
{
    [GeneratedRegex(@"[\[{(]\s*(tvdb|tmdb|imdb)(?:id)?\s*[-=:]\s*(tt\d{5,}|\d+)\s*[\]})]", RegexOptions.IgnoreCase)]
    private static partial Regex Tag();

    /// <summary>The ids in a name, as "tvdb:81189"; imdb only with its "tt".</summary>
    public static List<string> In(string name)
    {
        var ids = new List<string>();

        foreach (Match match in Tag().Matches(name))
        {
            var source = match.Groups[1].Value.ToLowerInvariant();
            var id = match.Groups[2].Value.ToLowerInvariant();
            var isImdb = id.StartsWith("tt", StringComparison.Ordinal);

            if (isImdb != (source == "imdb") || MetadataIds.Get(ids, source).Length > 0)
            {
                continue;
            }

            ids.Add(MetadataIds.Make(source, id));
        }

        return ids;
    }

    /// <summary>
    /// A show's or film's ids from its path: a show's folder; a film's file
    /// name, then its folder. Episodes and books have none.
    /// </summary>
    public static List<string> For(MetadataItem item)
    {
        if (item.Kind is not (MetadataKind.Tv or MetadataKind.Movies) || item.Level == MetadataLevel.Episode || item.Path.Length == 0)
        {
            return [];
        }

        var path = item.Path.TrimEnd('\\', '/');
        var names = new List<string>();

        if (item.Kind == MetadataKind.Movies && Path.HasExtension(path))
        {
            names.Add(Path.GetFileNameWithoutExtension(path));
            path = Path.GetDirectoryName(path) ?? string.Empty;
        }

        names.Add(Path.GetFileName(path));

        var ids = new List<string>();

        foreach (var id in names.SelectMany(In))
        {
            if (MetadataIds.Get(ids, id.Split(MetadataFields.IdSeparator)[0]).Length == 0)
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    /// <summary>
    /// The folder's id to look the title up by when it disagrees with an id
    /// the server has (the server matched another title); null when they agree.
    /// A show's TVDB id is preferred, a film's TMDB id.
    /// </summary>
    public static string? Disagreeing(MetadataItem item)
    {
        var folder = For(item);

        if (folder.Count == 0)
        {
            return null;
        }

        var own = item.Get(MetadataFields.Ids);

        var differs = folder.Any(id =>
        {
            var source = id.Split(MetadataFields.IdSeparator)[0];
            var known = MetadataIds.Get(own, source);

            return known.Length > 0 && !string.Equals(known, MetadataIds.Get([id], source), StringComparison.OrdinalIgnoreCase);
        });

        if (!differs)
        {
            return null;
        }

        string[] order = item.Kind == MetadataKind.Tv ? ["tvdb", "tmdb", "imdb"] : ["tmdb", "imdb", "tvdb"];

        return order.Select(source => MetadataIds.Get(folder, source)).Zip(order)
            .Where(pair => pair.First.Length > 0)
            .Select(pair => MetadataIds.Make(pair.Second, pair.First))
            .FirstOrDefault();
    }
}
