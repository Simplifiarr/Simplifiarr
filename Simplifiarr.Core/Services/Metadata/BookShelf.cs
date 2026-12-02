using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// One book and its details: a book in a Calibre library (its folder,
/// Calibre's record of it), or a loose book file (what its .opf, or the
/// EPUB itself, or its name says).
/// </summary>
public sealed class BookRecord
{
    /// <summary>A Calibre book's folder, or a loose book's file: the review list's id for it.</summary>
    public required string Path { get; init; }

    /// <summary>The Calibre library it's in, and its id there; null for a loose book.</summary>
    public string? Library { get; init; }

    public int? CalibreId { get; init; }

    public bool InCalibre => Library is not null && CalibreId is not null;

    public string Title { get; set; } = string.Empty;

    public List<string> Authors { get; set; } = [];

    public string? Description { get; set; }

    public List<string> Genres { get; set; } = [];

    public string? Year { get; set; }

    public string? Publisher { get; set; }

    public string? Series { get; set; }

    public double? SeriesIndex { get; set; }

    /// <summary>"isbn" -> "978...", "google" -> "...", as Calibre keeps them.</summary>
    public Dictionary<string, string> Identifiers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool HasCover { get; set; }

    /// <summary>The item the fixer works with; its current values by field.</summary>
    public MetadataItem ToItem()
    {
        var current = new Dictionary<string, List<string>>();

        void Put(string field, IEnumerable<string?> values)
        {
            var list = values.OfType<string>().Select(value => value.Trim()).Where(value => value.Length > 0).ToList();

            if (list.Count > 0)
            {
                current[field] = list;
            }
        }

        Put(MetadataFields.Title, [Title]);
        Put(MetadataFields.Authors, Authors);
        Put(MetadataFields.Plot, [Description]);
        Put(MetadataFields.Genres, Genres);
        Put(MetadataFields.Year, [Year]);
        Put(MetadataFields.Publisher, [Publisher]);
        Put(MetadataFields.BookSeries, [SeriesText(Series, SeriesIndex)]);
        Put(MetadataFields.Ids, Identifiers.Select(id => MetadataIds.Make(id.Key.ToLowerInvariant(), id.Value)));
        Put(MetadataFields.Poster, [HasCover ? JellyfinMetadataMap.Has : null]);

        return new MetadataItem
        {
            Id = Path,
            Kind = MetadataKind.Books,
            Name = Authors.Count > 0 ? $"{string.Join(", ", Authors)} - {Title}" : Title,
            Year = int.TryParse(Year, out var year) ? year : null,
            Path = Path,
            Current = current
        };
    }

    /// <summary>"Name #2", as the review list shows a series.</summary>
    public static string? SeriesText(string? series, double? index) =>
        string.IsNullOrWhiteSpace(series)
            ? null
            : index is { } number ? $"{series} #{number.ToString("0.##", CultureInfo.InvariantCulture)}" : series;
}

/// <summary>Finds the books in the book libraries and reads their details.</summary>
public static partial class BookShelf
{
    /// <summary>Book files (not comics: those are the Comics tab's).</summary>
    public static readonly IReadOnlySet<string> Extensions =
        new HashSet<string>([".epub", ".pdf", ".mobi", ".azw", ".azw3", ".kfx", ".fb2", ".djvu", ".lit"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Every book library folder on an enabled drive.</summary>
    public static List<string> LibraryRoots(SimplifiarrSettings settings) =>
        settings.DriveProfiles
            .Where(profile => profile.Enabled && !string.IsNullOrWhiteSpace(profile.BookLibraryPath))
            .Select(profile => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(profile.BookLibraryPath)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Every book under these folders. A folder (or one just inside it)
    /// with Calibre's metadata.db is a Calibre library, read through
    /// Calibre - or from the metadata.opf Calibre keeps beside each book,
    /// when Calibre can't be asked. Book files anywhere else are loose books.
    /// </summary>
    public static async Task<List<BookRecord>> ReadAsync(IReadOnlyList<string> roots, ICalibre calibre, CancellationToken cancellationToken)
    {
        var books = new List<BookRecord>();
        var libraries = new List<string>();

        foreach (var root in roots.Where(Directory.Exists))
        {
            libraries.AddRange(new[] { root }.Concat(SafeFolders(root)).Where(Calibre.IsLibrary));
        }

        foreach (var library in libraries.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();

            books.AddRange(await ReadLibraryAsync(library, calibre, null, cancellationToken));
        }

        foreach (var root in roots.Where(Directory.Exists))
        {
            foreach (var file in BookFiles(root, libraries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                books.Add(ReadLoose(file));
            }
        }

        return books;
    }

    /// <summary>One book again, by its review list id (its folder, or its file); null when it isn't there any more.</summary>
    public static async Task<BookRecord?> ReadOneAsync(string path, ICalibre calibre, CancellationToken cancellationToken)
    {
        if (File.Exists(path))
        {
            return Extensions.Contains(System.IO.Path.GetExtension(path)) ? ReadLoose(path) : null;
        }

        if (!Directory.Exists(path) || System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(path)) is not { } library || !Calibre.IsLibrary(library))
        {
            return null;
        }

        var id = CalibreIdOf(path);

        return (await ReadLibraryAsync(library, calibre, id, cancellationToken))
            .FirstOrDefault(book => string.Equals(book.Path, path, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<List<BookRecord>> ReadLibraryAsync(string library, ICalibre calibre, int? id, CancellationToken cancellationToken)
    {
        if (await calibre.ListAsync(library, id, cancellationToken) is { } listed)
        {
            return listed
                .Select(book => (Book: book, Folder: FolderOf(book)))
                .Where(entry => entry.Folder is not null)
                .Select(entry => FromCalibre(library, entry.Book, entry.Folder!))
                .ToList();
        }

        // Calibre couldn't be asked: its metadata.opf copies are the next best.
        return SafeFiles(library, "metadata.opf")
            .Select(opf => (Opf: opf, Folder: System.IO.Path.GetDirectoryName(opf)!))
            .Where(entry => id is null || CalibreIdOf(entry.Folder) == id)
            .Select(entry => FromOpf(library, entry.Folder, entry.Opf))
            .OfType<BookRecord>()
            .ToList();
    }

    private static BookRecord FromCalibre(string library, CalibreBook book, string folder) =>
        new()
        {
            Path = folder,
            Library = library,
            CalibreId = book.Id,
            Title = book.Title,
            Authors = [.. book.Authors],
            Description = book.Comments,
            Genres = [.. book.Tags],
            Year = YearOf(book.PubDate),
            Publisher = book.Publisher,
            Series = book.Series,
            SeriesIndex = book.Series is null ? null : book.SeriesIndex,
            Identifiers = new Dictionary<string, string>(book.Identifiers, StringComparer.OrdinalIgnoreCase),
            HasCover = book.CoverPath is { } cover && File.Exists(cover)
        };

    private static BookRecord? FromOpf(string library, string folder, string opf)
    {
        var read = Opf.Read(opf);

        if (read is null || read.CalibreId is not { } id)
        {
            return null;
        }

        return new BookRecord
        {
            Path = folder,
            Library = library,
            CalibreId = id,
            Title = read.Title,
            Authors = read.Authors,
            Description = read.Description,
            Genres = read.Genres,
            Year = read.Year,
            Publisher = read.Publisher,
            Series = read.Series,
            SeriesIndex = read.SeriesIndex,
            Identifiers = read.Identifiers,
            HasCover = File.Exists(System.IO.Path.Combine(folder, "cover.jpg"))
        };
    }

    /// <summary>A loose book: its .opf beside it, or the EPUB's own details, or its file name.</summary>
    public static BookRecord ReadLoose(string file)
    {
        var read = Opf.Read(SidecarOf(file)) ?? (File.Exists(MetadataOpfOf(file)) && AloneInFolder(file) ? Opf.Read(MetadataOpfOf(file)) : null);

        if (read is null && System.IO.Path.GetExtension(file).Equals(".epub", StringComparison.OrdinalIgnoreCase))
        {
            read = Opf.ReadFromEpub(file);
        }

        var (title, author) = FromName(System.IO.Path.GetFileNameWithoutExtension(file));
        var folder = System.IO.Path.GetDirectoryName(file)!;

        return new BookRecord
        {
            Path = file,
            Title = read?.Title is { Length: > 0 } named ? named : title,
            Authors = read?.Authors is { Count: > 0 } authors ? authors : author is null ? [] : [author],
            Description = read?.Description,
            Genres = read?.Genres ?? [],
            Year = read?.Year,
            Publisher = read?.Publisher,
            Series = read?.Series,
            SeriesIndex = read?.SeriesIndex,
            Identifiers = read?.Identifiers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),

            // An EPUB nearly always has its cover inside, which the media server shows.
            HasCover = System.IO.Path.GetExtension(file).Equals(".epub", StringComparison.OrdinalIgnoreCase) ||
                       File.Exists(System.IO.Path.ChangeExtension(file, ".jpg")) ||
                       AloneInFolder(file) && File.Exists(System.IO.Path.Combine(folder, "cover.jpg"))
        };
    }

    /// <summary>"Title - Author" (how Calibre names its files), or just a title.</summary>
    public static (string Title, string? Author) FromName(string name)
    {
        var parts = name.Split(" - ", 2, StringSplitOptions.TrimEntries);

        return parts.Length == 2 && parts[1].Length > 0 ? (parts[0], parts[1]) : (name.Trim(), null);
    }

    /// <summary>The .opf beside a loose book: "Book.opf" for "Book.epub".</summary>
    public static string SidecarOf(string file) => System.IO.Path.ChangeExtension(file, ".opf");

    public static string MetadataOpfOf(string file) => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(file)!, "metadata.opf");

    /// <summary>The only book in its folder: a cover.jpg or metadata.opf there is its own.</summary>
    public static bool AloneInFolder(string file)
    {
        try
        {
            return Directory.EnumerateFiles(System.IO.Path.GetDirectoryName(file)!)
                .Where(other => Extensions.Contains(System.IO.Path.GetExtension(other)))
                .Select(other => System.IO.Path.GetFileNameWithoutExtension(other))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count() <= 1;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>"2019" from Calibre's "2019-05-01T12:00:00+00:00"; nothing for its "no date" (the year 101).</summary>
    public static string? YearOf(string? date) =>
        date is { Length: >= 4 } && int.TryParse(date[..4], out var year) && year >= 1000 ? date[..4] : null;

    /// <summary>A Calibre book folder is "Title (id)".</summary>
    public static int? CalibreIdOf(string folder) =>
        FolderId().Match(System.IO.Path.GetFileName(folder)) is { Success: true } match && int.TryParse(match.Groups[1].Value, out var id) ? id : null;

    [GeneratedRegex(@"\((\d+)\)$")]
    private static partial Regex FolderId();

    private static string? FolderOf(CalibreBook book) =>
        (book.Formats.FirstOrDefault() ?? book.CoverPath) is { } file ? System.IO.Path.GetDirectoryName(file) : null;

    private static IEnumerable<string> BookFiles(string root, IReadOnlyList<string> libraries) =>
        SafeFiles(root, "*")
            .Where(file => Extensions.Contains(System.IO.Path.GetExtension(file)))
            .Where(file => !libraries.Any(library => PathContainment.IsPathUnderRoot(file, library)));

    private static IEnumerable<string> SafeFolders(string root)
    {
        try
        {
            return Directory.EnumerateDirectories(root).ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static IEnumerable<string> SafeFiles(string root, string pattern)
    {
        try
        {
            return Directory.EnumerateFiles(root, pattern, new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"Couldn't read {root}: {exception.Message}");

            return [];
        }
    }
}

/// <summary>A book's details in an OPF (Calibre's metadata.opf, a sidecar, or inside an EPUB).</summary>
public sealed class OpfBook
{
    public string Title { get; set; } = string.Empty;

    public List<string> Authors { get; set; } = [];

    public string? Description { get; set; }

    public List<string> Genres { get; set; } = [];

    public string? Year { get; set; }

    public string? Publisher { get; set; }

    public string? Series { get; set; }

    public double? SeriesIndex { get; set; }

    public string? Language { get; set; }

    public Dictionary<string, string> Identifiers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public int? CalibreId { get; set; }
}

/// <summary>Reads and writes OPF package files (version 2, as Calibre writes them).</summary>
public static class Opf
{
    private static readonly XNamespace Package = "http://www.idpf.org/2007/opf";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";

    public static OpfBook? Read(string path)
    {
        try
        {
            return File.Exists(path) ? Parse(XDocument.Parse(File.ReadAllText(path))) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>The details an EPUB carries inside it.</summary>
    public static OpfBook? ReadFromEpub(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);

            var container = zip.GetEntry("META-INF/container.xml");

            if (container is null)
            {
                return null;
            }

            XDocument containerXml;

            using (var stream = container.Open())
            {
                containerXml = XDocument.Load(stream);
            }

            var rootFile = containerXml.Descendants().FirstOrDefault(element => element.Name.LocalName == "rootfile")?.Attribute("full-path")?.Value;

            if (rootFile is null || zip.GetEntry(rootFile) is not { } opf)
            {
                return null;
            }

            using var opfStream = opf.Open();

            return Parse(XDocument.Load(opfStream));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException)
        {
            return null;
        }
    }

    public static OpfBook Parse(XDocument document)
    {
        var metadata = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "metadata");
        var book = new OpfBook();

        if (metadata is null)
        {
            return book;
        }

        IEnumerable<XElement> Dc(string name) => metadata.Elements().Where(element => element.Name.LocalName == name);

        string? Meta(string name) =>
            metadata.Elements().FirstOrDefault(element => element.Name.LocalName == "meta" && element.Attribute("name")?.Value == name)?.Attribute("content")?.Value;

        static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

        book.Title = Clean(Dc("title").FirstOrDefault()?.Value) ?? string.Empty;
        book.Authors =
            Dc("creator")
                .Where(creator => creator.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == "role")?.Value is null or "aut")
                .Select(creator => creator.Value.Trim())
                .Where(author => author.Length > 0 && !author.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                .ToList();
        book.Description = Clean(Dc("description").FirstOrDefault()?.Value);
        book.Genres = Dc("subject").Select(subject => subject.Value.Trim()).Where(subject => subject.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        book.Year = BookShelf.YearOf(Clean(Dc("date").FirstOrDefault()?.Value));
        book.Publisher = Clean(Dc("publisher").FirstOrDefault()?.Value);
        book.Language = Clean(Dc("language").FirstOrDefault()?.Value);
        book.Series = Clean(Meta("calibre:series"));
        book.SeriesIndex = double.TryParse(Meta("calibre:series_index"), NumberStyles.Float, CultureInfo.InvariantCulture, out var index) ? index : null;

        foreach (var identifier in Dc("identifier"))
        {
            var scheme = identifier.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == "scheme")?.Value?.ToLowerInvariant();
            var value = identifier.Value.Trim();

            // "urn:isbn:978..." and the like, as EPUB 3 writes them.
            if (scheme is null && value.StartsWith("urn:", StringComparison.OrdinalIgnoreCase) && value.Split(':') is { Length: >= 3 } urn)
            {
                (scheme, value) = (urn[1].ToLowerInvariant(), string.Join(':', urn[2..]));
            }

            if (scheme is null || value.Length == 0)
            {
                continue;
            }

            if (scheme == "calibre")
            {
                book.CalibreId = int.TryParse(value, out var id) ? id : null;
            }
            else if (scheme != "uuid")
            {
                book.Identifiers.TryAdd(scheme, value);
            }
        }

        return book;
    }

    /// <summary>An OPF for a loose book, as Calibre writes one; the media server reads it beside the book.</summary>
    public static string Write(OpfBook book)
    {
        var opf = (XNamespace)"http://www.idpf.org/2007/opf";

        var metadata =
            new XElement(
                Package + "metadata",
                new XAttribute(XNamespace.Xmlns + "dc", Dc.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "opf", opf.NamespaceName),
                new XElement(Dc + "title", book.Title),
                book.Authors.Select(author => new XElement(Dc + "creator", new XAttribute(opf + "role", "aut"), author)),
                book.Description is { } description ? new XElement(Dc + "description", description) : null,
                book.Publisher is { } publisher ? new XElement(Dc + "publisher", publisher) : null,
                book.Year is { } year ? new XElement(Dc + "date", $"{year}-01-01") : null,
                book.Language is { } language ? new XElement(Dc + "language", language) : null,
                book.Identifiers.Select(id => new XElement(Dc + "identifier", new XAttribute(opf + "scheme", id.Key.ToUpperInvariant()), id.Value)),
                book.Genres.Select(genre => new XElement(Dc + "subject", genre)),
                book.Series is { } series ? new XElement(Package + "meta", new XAttribute("name", "calibre:series"), new XAttribute("content", series)) : null,
                book.Series is not null && book.SeriesIndex is { } index
                    ? new XElement(Package + "meta", new XAttribute("name", "calibre:series_index"), new XAttribute("content", index.ToString(CultureInfo.InvariantCulture)))
                    : null);

        var document =
            new XDocument(
                new XDeclaration("1.0", "utf-8", null),
                new XElement(Package + "package", new XAttribute("version", "2.0"), new XAttribute("unique-identifier", "uuid_id"), metadata));

        using var writer = new Utf8StringWriter();
        document.Save(writer);

        return writer.ToString();
    }

    private sealed class Utf8StringWriter : StringWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
    }
}
