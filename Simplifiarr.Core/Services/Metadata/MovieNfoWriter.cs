using System.Text;
using System.Xml;
using System.Xml.Linq;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// The .nfo beside a film (Kodi's layout, which Jellyfin reads): where it
/// is, and the same file with some fields changed and everything else
/// left exactly as it was.
/// </summary>
public static class MovieNfoWriter
{
    public static readonly IReadOnlySet<string> VideoExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".ts", ".m2ts", ".mpg", ".mpeg", ".webm", ".iso"
        };

    /// <summary>
    /// The .nfo to write for this film: one already there if it is a
    /// film's .nfo (not a release's text notes), else a new one named
    /// after the file. Null, with why, when neither will do.
    /// </summary>
    public static string? PathFor(string videoPath, out string? problem)
    {
        problem = null;

        var folder = Path.GetDirectoryName(videoPath) ?? string.Empty;
        var named = Path.Combine(folder, Path.GetFileNameWithoutExtension(videoPath) + ".nfo");
        var movie = Path.Combine(folder, "movie.nfo");

        foreach (var candidate in new[] { named, movie })
        {
            if (File.Exists(candidate) && IsMovieNfo(candidate))
            {
                return candidate;
            }
        }

        if (!File.Exists(named))
        {
            return named;
        }

        // The file's own name is taken by a release's notes.
        if (!File.Exists(movie) && IsOnlyFilm(videoPath))
        {
            return movie;
        }

        problem = "There's already a .nfo with the film's name that isn't metadata (a release's notes), so it was left alone. Junk Cleanup can remove it.";

        return null;
    }

    /// <summary>The only film in its folder: its pictures can be plain poster.jpg and fanart.jpg.</summary>
    public static bool IsOnlyFilm(string videoPath)
    {
        var folder = Path.GetDirectoryName(videoPath);

        if (folder is null || !Directory.Exists(folder))
        {
            return false;
        }

        return Directory.EnumerateFiles(folder)
                   .Count(file => VideoExtensions.Contains(Path.GetExtension(file)) &&
                                  !Path.GetFileNameWithoutExtension(file).EndsWith("-trailer", StringComparison.OrdinalIgnoreCase) &&
                                  !Path.GetFileNameWithoutExtension(file).EndsWith("-sample", StringComparison.OrdinalIgnoreCase)) <= 1;
    }

    /// <summary>Where a picture goes: "poster" or "fanart", with the picture's own extension.</summary>
    public static string PicturePath(string videoPath, string kind, string extension)
    {
        var folder = Path.GetDirectoryName(videoPath) ?? string.Empty;

        return IsOnlyFilm(videoPath)
            ? Path.Combine(folder, kind + extension)
            : Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(videoPath)}-{kind}{extension}");
    }

    public static bool IsMovieNfo(string path) => IsNfo(path, "movie");

    /// <summary>
    /// An .nfo whose top element is this one ("movie", "tvshow",
    /// "episodedetails"), or an empty one (nothing but the XML header line),
    /// which holds nothing and can be written over.
    /// </summary>
    public static bool IsNfo(string path, string root)
    {
        try
        {
            // Read as a file, not a path: XDocument.Load(string) takes it as
            // a URI and can't open names with odd characters in them.
            var text = File.ReadAllText(path);

            return IsEmpty(text) || XDocument.Parse(text).Root?.Name.LocalName == root;
        }
        catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>An .nfo's text that holds no element at all: blank, or only the XML header line.</summary>
    public static bool IsEmpty(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"<\?xml[^>]*\?>", string.Empty)
            .Trim('﻿', 'ï', '»', '¿', ' ', '\t', '\r', '\n', '\0')
            .Length == 0;

    /// <summary>
    /// The .nfo's text with these fields set. <paramref name="existing"/>
    /// null: a new file, with <paramref name="root"/> as its top element and
    /// <paramref name="whenNew"/> in it first. The <paramref name="defaultId"/>
    /// source's id is marked as the one to use.
    /// </summary>
    public static string Write(
        string? existing,
        IEnumerable<MetadataChange> changes,
        string root = "movie",
        string defaultId = "tmdb",
        IEnumerable<XElement>? whenNew = null)
    {
        var document =
            existing is null || IsEmpty(existing)
                ? new XDocument(new XDeclaration("1.0", "utf-8", "yes"), new XElement(root, whenNew ?? []))
                : XDocument.Parse(existing);

        var movie = document.Root!;

        foreach (var change in changes)
        {
            switch (change.Field)
            {
                case MetadataFields.Title:
                case MetadataFields.SortTitle:
                case MetadataFields.OriginalTitle:
                case MetadataFields.Year:
                case MetadataFields.Plot:
                case MetadataFields.Tagline:
                case MetadataFields.Aired:
                case MetadataFields.ContentRating:
                case MetadataFields.Rating:
                    Replace(movie, Element(change.Field), [new XElement(Element(change.Field), change.New.FirstOrDefault() ?? string.Empty)]);
                    break;
                case MetadataFields.Number when EpisodeNumbers.Parse(change.New.FirstOrDefault()) is { } numbers:
                    Replace(movie, "season", [new XElement("season", numbers.Season)]);
                    Replace(movie, "episode", [new XElement("episode", numbers.Episode)]);
                    break;
                case MetadataFields.Genres:
                    Replace(movie, "genre", change.New.Select(value => new XElement("genre", value)));
                    break;
                case MetadataFields.Studios:
                    Replace(movie, "studio", change.New.Select(value => new XElement("studio", value)));
                    break;
                case MetadataFields.Directors:
                    Replace(movie, "director", change.New.Select(value => new XElement("director", value)));
                    break;
                case MetadataFields.Writers:
                    Replace(movie, "credits", change.New.Select(value => new XElement("credits", value)));
                    break;
                case MetadataFields.Cast:
                    Replace(
                        movie,
                        "actor",
                        change.New.Select((value, index) =>
                        {
                            var parts = value.Split(MetadataFields.CastSeparator, 2);
                            var actor = new XElement("actor", new XElement("name", parts[0].Trim()));

                            if (parts.Length == 2)
                            {
                                actor.Add(new XElement("role", parts[1].Trim()));
                            }

                            actor.Add(new XElement("type", "Actor"), new XElement("sortorder", index));

                            return actor;
                        }));
                    break;
                case MetadataFields.Ids:
                    var ids =
                        change.New
                            .Select(id => id.Split(MetadataFields.IdSeparator, 2))
                            .Where(parts => parts.Length == 2)
                            .Select(parts => new XElement(
                                "uniqueid",
                                new XAttribute("type", parts[0].ToLowerInvariant()),
                                parts[0].Equals(defaultId, StringComparison.OrdinalIgnoreCase) ? new XAttribute("default", "true") : null,
                                parts[1]))
                            .ToList();

                    Replace(movie, "uniqueid", ids);
                    break;
            }
        }

        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = true,
            OmitXmlDeclaration = false
        };

        using var stream = new MemoryStream();

        using (var writer = XmlWriter.Create(stream, settings))
        {
            document.Save(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string Element(string field) =>
        field switch
        {
            MetadataFields.ContentRating => "mpaa",
            _ => field
        };

    /// <summary>Swaps every element of this name for the new ones, where the first one was (or at the end).</summary>
    private static void Replace(XElement parent, string name, IEnumerable<XElement> elements)
    {
        var old = parent.Elements(name).ToList();
        var added = elements.ToList();

        if (old.Count > 0)
        {
            old[0].AddBeforeSelf(added);
            old.ForEach(element => element.Remove());
        }
        else
        {
            parent.Add(added);
        }
    }
}
