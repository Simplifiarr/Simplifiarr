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

    /// <summary>The id a book file has here: the file, or its folder when it's in a Calibre library.</summary>
    public static string IdOf(string file) =>
        System.IO.Path.GetDirectoryName(file) is { } folder &&
        System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(folder)) is { } library &&
        Calibre.IsLibrary(library)
            ? folder
            : file;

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

        var (title, author) = FromName(System.IO.Path.GetFileNameWithoutExtension(file), FoldersAbove(file));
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

    /// <summary>
    /// A title and author from a file name: "Title - Author" (how Calibre
    /// names its files) or "Author - Title" (how most others do), or just a
    /// title. Which side is the author is told by the folders it's in (the
    /// nearest first): an "Author" folder, or "Author\Title" folders; else
    /// by a "Last, First" name; else Calibre's way.
    /// </summary>
    public static (string Title, string? Author) FromName(string name, IReadOnlyList<string>? folders = null)
    {
        var parts = name.Split(" - ", 2, StringSplitOptions.TrimEntries);

        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
        {
            return (name.Trim(), null);
        }

        var (first, second) = (parts[0], parts[1]);
        var keys = (folders ?? []).Select(folder => MusicAnalyzer.Key(FolderTail().Replace(folder, string.Empty))).Where(key => key.Length > 0).ToList();

        int Where(string part) => keys.IndexOf(MusicAnalyzer.Key(part));

        var (atFirst, atSecond) = (Where(first), Where(second));

        // The one in the farther folder is the author's ("Author\Title\...").
        if (atFirst >= 0 && atSecond >= 0)
        {
            return atFirst > atSecond ? (second, first) : (first, second);
        }

        // One folder named for one side: an author's folder.
        if (atFirst >= 0)
        {
            return (second, first);
        }

        if (atSecond >= 0)
        {
            return (first, second);
        }

        static bool LastFirst(string part) => part.Count(character => character == ',') == 1 && part.Split(' ').Length <= 4;

        return LastFirst(first) && !LastFirst(second) ? (second, first) : (first, second);
    }

    /// <summary>The names of the two folders a file is in, the nearest first.</summary>
    public static List<string> FoldersAbove(string file)
    {
        var names = new List<string>();
        var folder = System.IO.Path.GetDirectoryName(file);

        while (names.Count < 2 && !string.IsNullOrEmpty(folder) && System.IO.Path.GetFileName(folder) is { Length: > 0 } name)
        {
            names.Add(name);
            folder = System.IO.Path.GetDirectoryName(folder);
        }

        return names;
    }

    // "Title (12)", "Title (2019)": a folder's id or year isn't part of its name.
    [GeneratedRegex(@"\s*\(\d+\)\s*$")]
    private static partial Regex FolderTail();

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

            return ReadFromEpub(zip);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>The details inside an EPUB that's open.</summary>
    public static OpfBook? ReadFromEpub(ZipArchive zip)
    {
        try
        {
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

            // No scheme, but an ISBN all the same: by its id ("isbn", "pub-id")
            // or because it reads as one, its check digit right.
            if (scheme is null &&
                (identifier.Attribute("id")?.Value.Contains("isbn", StringComparison.OrdinalIgnoreCase) == true || value.All(character => char.IsAsciiDigit(character) || character is '-' or 'X' or 'x')) &&
                BookIsbn.Valid(value) is { } isbn)
            {
                (scheme, value) = ("isbn", isbn);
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

/// <summary>ISBNs: checking one, and finding a book's own inside its EPUB.</summary>
public static partial class BookIsbn
{
    /// <summary>The digits of a real ISBN-10 or ISBN-13 (its check digit right), or null.</summary>
    public static string? Valid(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var digits = new string(text.Where(character => char.IsAsciiDigit(character) || character is 'X' or 'x').ToArray()).ToUpperInvariant();

        if (digits.Length == 13 && digits.All(char.IsAsciiDigit) && (digits.StartsWith("978", StringComparison.Ordinal) || digits.StartsWith("979", StringComparison.Ordinal)))
        {
            var sum = digits.Select((digit, index) => (digit - '0') * (index % 2 == 0 ? 1 : 3)).Sum();

            return sum % 10 == 0 ? digits : null;
        }

        if (digits.Length == 10 && digits[..9].All(char.IsAsciiDigit) && (char.IsAsciiDigit(digits[9]) || digits[9] == 'X'))
        {
            var sum = digits.Select((digit, index) => (digit == 'X' ? 10 : digit - '0') * (10 - index)).Sum();

            return sum % 11 == 0 ? digits : null;
        }

        return null;
    }

    [GeneratedRegex(@"ISBN(?:-?1[03])?[\s:#]*((?:97[89][\s\-]?)?(?:\d[\s\-]?){9}[\dXx])", RegexOptions.IgnoreCase)]
    private static partial Regex Labelled();

    /// <summary>
    /// The ISBN an EPUB carries: in its package details, else printed on
    /// its copyright page (near the front or the back). A print ISBN-13 is
    /// preferred. Null when there's none, or it can't be read.
    /// </summary>
    public static string? FromEpub(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);

            if (Opf.ReadFromEpub(zip) is { } opf &&
                opf.Identifiers.TryGetValue("isbn", out var listed) &&
                Valid(listed) is { } fromDetails)
            {
                return fromDetails;
            }

            var pages =
                zip.Entries
                    .Where(entry => entry.Length is > 0 and < 400_000 &&
                                    (entry.FullName.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase) ||
                                     entry.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                                     entry.FullName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)))
                    .ToList();

            // The copyright page: by its name first, then the first and last few pages.
            var likely =
                pages.Where(entry => Regex.IsMatch(entry.Name, "copyright|imprint|colophon|isbn", RegexOptions.IgnoreCase))
                    .Concat(pages.Take(6))
                    .Concat(pages.TakeLast(4))
                    .Distinct();

            foreach (var page in likely)
            {
                string text;

                using (var reader = new StreamReader(page.Open()))
                {
                    text = reader.ReadToEnd();
                }

                var found =
                    Labelled().Matches(text)
                        .Select(match => Valid(match.Groups[1].Value))
                        .OfType<string>()
                        .ToList();

                if (found.Count > 0)
                {
                    return found.FirstOrDefault(isbn => isbn.Length == 13) ?? found[0];
                }
            }

            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// The ISBN a book without one in its details carries in its own EPUB
    /// (a loose book's file, or the EPUB in a Calibre book's folder), as
    /// "isbn:978..."; empty when it has one already, or there's none.
    /// </summary>
    public static List<string> LocalIds(BookRecord book)
    {
        if (book.Identifiers.TryGetValue("isbn", out var known) && known.Length > 0)
        {
            return [];
        }

        string? epub = null;

        try
        {
            epub = File.Exists(book.Path)
                ? System.IO.Path.GetExtension(book.Path).Equals(".epub", StringComparison.OrdinalIgnoreCase) ? book.Path : null
                : Directory.Exists(book.Path)
                    ? Directory.EnumerateFiles(book.Path, "*.epub").FirstOrDefault()
                    : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return epub is not null && FromEpub(epub) is { } isbn ? [MetadataIds.Make("isbn", isbn)] : [];
    }
}
