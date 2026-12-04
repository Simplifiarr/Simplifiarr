using System.IO.Compression;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services.Metadata;

namespace Simplifiarr.Tests;

[TestClass]
public class FolderIdsTests
{
    private static MetadataItem Item(MetadataKind kind, string path, MetadataLevel level, params string[] ids) =>
        new()
        {
            Id = "1",
            Kind = kind,
            Level = level,
            Name = "Lantern Bay",
            Path = path,
            Current = ids.Length == 0 ? [] : new Dictionary<string, List<string>> { [MetadataFields.Ids] = [.. ids] }
        };

    [TestMethod]
    public void Ids_are_read_the_way_jellyfin_sonarr_and_radarr_write_them()
    {
        CollectionAssert.AreEqual(new[] { "tvdb:81189" }, FolderIds.In("Lantern Bay (2019) [tvdbid-81189]"));
        CollectionAssert.AreEqual(new[] { "tmdb:603" }, FolderIds.In("Lantern Bay (2019) {tmdb-603}"));
        CollectionAssert.AreEqual(new[] { "imdb:tt0133093", "tmdb:603" }, FolderIds.In("Lantern Bay [imdbid-tt0133093] [tmdbid=603]"));
        CollectionAssert.AreEqual(new[] { "tvdb:5" }, FolderIds.In("Show [TVDB-5]"));
        Assert.IsEmpty(FolderIds.In("Lantern Bay (2019)"));
        Assert.IsEmpty(FolderIds.In("Lantern Bay [imdbid-603]"), "An IMDb id has its tt.");
        Assert.IsEmpty(FolderIds.In("Lantern Bay [tmdbid-tt0133093]"));
    }

    [TestMethod]
    public void A_films_file_name_is_read_then_its_folder_and_a_shows_folder()
    {
        var film = Item(MetadataKind.Movies, Path.Combine("M", "Lantern Bay (2019) [tmdbid-42]", "Lantern Bay (2019) [imdbid-tt0000042].mkv"), MetadataLevel.Item);
        CollectionAssert.AreEqual(new[] { "imdb:tt0000042", "tmdb:42" }, FolderIds.For(film));

        var show = Item(MetadataKind.Tv, Path.Combine("T", "Lantern Bay [tvdbid-81189]"), MetadataLevel.Series);
        CollectionAssert.AreEqual(new[] { "tvdb:81189" }, FolderIds.For(show));

        var episode = Item(MetadataKind.Tv, Path.Combine("T", "Lantern Bay [tvdbid-81189]", "S01E01.mkv"), MetadataLevel.Episode);
        Assert.IsEmpty(FolderIds.For(episode), "An episode goes by its show's ids.");
    }

    [TestMethod]
    public void The_folders_id_stands_in_only_when_the_servers_disagrees()
    {
        var path = Path.Combine("T", "Lantern Bay [tvdbid-81189] [tmdbid-7]");

        Assert.IsNull(FolderIds.Disagreeing(Item(MetadataKind.Tv, path, MetadataLevel.Series)), "No ids yet: the folder's just fill in.");
        Assert.IsNull(FolderIds.Disagreeing(Item(MetadataKind.Tv, path, MetadataLevel.Series, "tvdb:81189")));
        Assert.AreEqual("tvdb:81189", FolderIds.Disagreeing(Item(MetadataKind.Tv, path, MetadataLevel.Series, "tmdb:99")), "A show goes by its TVDB id first.");

        var film = Item(MetadataKind.Movies, Path.Combine("M", "Lantern Bay [imdbid-tt0000042] [tmdbid-42]", "Lantern Bay.mkv"), MetadataLevel.Item, "imdb:tt9999999");
        Assert.AreEqual("tmdb:42", FolderIds.Disagreeing(film), "A film by its TMDB id first.");
    }
}

[TestClass]
public class BookIsbnTests : TempFolderTest
{
    /// <summary>A small EPUB: its package details, and its pages.</summary>
    public static string Epub(string path, string identifiers, params (string Name, string Html)[] pages)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        void Put(string name, string text)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(text);
        }

        Put("mimetype", "application/epub+zip");
        Put("META-INF/container.xml", """<?xml version="1.0"?><container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container"><rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/></rootfiles></container>""");
        Put("OEBPS/content.opf", $"""<?xml version="1.0"?><package xmlns="http://www.idpf.org/2007/opf" version="3.0"><metadata xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:title>Harbour Lights</dc:title>{identifiers}</metadata></package>""");

        foreach (var (name, html) in pages)
        {
            Put($"OEBPS/{name}", $"<html><body>{html}</body></html>");
        }

        return path;
    }

    [TestMethod]
    public void An_isbn_counts_only_with_its_check_digit_right()
    {
        Assert.AreEqual("9780306406157", BookIsbn.Valid("978-0-306-40615-7"));
        Assert.AreEqual("0306406152", BookIsbn.Valid("0-306-40615-2"));
        Assert.AreEqual("080442957X", BookIsbn.Valid("0-8044-2957-x"));
        Assert.IsNull(BookIsbn.Valid("9780306406158"));
        Assert.IsNull(BookIsbn.Valid("1234567890123"), "Not 978 or 979.");
        Assert.IsNull(BookIsbn.Valid("12345"));
    }

    [TestMethod]
    public void An_epubs_isbn_is_read_from_its_details_even_without_a_scheme()
    {
        var epub = Epub(Path.Combine(Folder, "a.epub"), """<dc:identifier id="uid">9780306406157</dc:identifier>""");

        Assert.AreEqual("9780306406157", BookIsbn.FromEpub(epub));
        Assert.AreEqual("9780306406157", Opf.ReadFromEpub(epub)!.Identifiers["isbn"]);
    }

    [TestMethod]
    public void An_epubs_isbn_is_read_from_its_copyright_page_preferring_isbn_13()
    {
        var epub = Epub(
            Path.Combine(Folder, "b.epub"),
            """<dc:identifier id="uid">urn:uuid:1b2c</dc:identifier>""",
            ("chapter1.xhtml", "<p>It began at the pier. Call 555-0100-2000.</p>"),
            ("copyright.xhtml", "<p>ISBN 0-306-40615-2 (paperback)</p><p>ISBN-13: 978-0-306-40615-7</p><p>ISBN 978-0-306-40615-8 (bad)</p>"));

        Assert.AreEqual("9780306406157", BookIsbn.FromEpub(epub));
    }

    [TestMethod]
    public void An_epub_without_one_has_none_and_a_bad_file_is_no_trouble()
    {
        var epub = Epub(Path.Combine(Folder, "c.epub"), string.Empty, ("text.xhtml", "<p>No numbers here.</p>"));
        var broken = Path.Combine(Folder, "d.epub");
        File.WriteAllText(broken, "not a zip");

        Assert.IsNull(BookIsbn.FromEpub(epub));
        Assert.IsNull(BookIsbn.FromEpub(broken));
    }

    [TestMethod]
    public void A_book_with_an_isbn_already_isnt_opened_and_a_calibre_folders_epub_is()
    {
        var folder = Path.Combine(Folder, "Low Tide", "Harbour Lights (7)");
        Epub(Path.Combine(folder, "Harbour Lights - Low Tide.epub"), """<dc:identifier opf:scheme="ISBN" xmlns:opf="http://www.idpf.org/2007/opf">978-0-306-40615-7</dc:identifier>""");

        CollectionAssert.AreEqual(new[] { "isbn:9780306406157" }, BookIsbn.LocalIds(new BookRecord { Path = folder }));

        var known = new BookRecord { Path = folder };
        known.Identifiers["isbn"] = "9781111111111";
        Assert.IsEmpty(BookIsbn.LocalIds(known));
    }

    [TestMethod]
    public void A_file_names_author_is_told_from_its_title_by_the_folders()
    {
        Assert.AreEqual(("Harbour Lights", "Low Tide"), BookShelf.FromName("Harbour Lights - Low Tide"), "Calibre's way, when nothing says otherwise.");
        Assert.AreEqual(("Harbour Lights", "Low Tide"), BookShelf.FromName("Low Tide - Harbour Lights", ["Low Tide", "Books"]), "An author's folder.");
        Assert.AreEqual(("Harbour Lights", "Low Tide"), BookShelf.FromName("Low Tide - Harbour Lights", ["Harbour Lights (2019)", "Low Tide"]), "Author, then title folders.");
        Assert.AreEqual(("Harbour Lights", "Low Tide"), BookShelf.FromName("Harbour Lights - Low Tide", ["Harbour Lights (7)", "Low Tide"]), "Calibre's own folders.");
        Assert.AreEqual(("Harbour Lights", "Tide, Low"), BookShelf.FromName("Tide, Low - Harbour Lights", ["Books"]), "\"Last, First\" is a name.");

        var file = Path.Combine(Folder, "Low Tide", "Low Tide - Harbour Lights.epub");
        Epub(file, string.Empty);

        var loose = BookShelf.ReadLoose(file);
        Assert.AreEqual("Harbour Lights", loose.Title, "Its details have a title; the name gives the author.");
        CollectionAssert.AreEqual(new[] { "Low Tide" }, loose.Authors);
    }
}
