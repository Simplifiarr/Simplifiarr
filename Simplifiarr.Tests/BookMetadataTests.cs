using System.Text.Json;
using System.Xml.Linq;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Services.Metadata;

namespace Simplifiarr.Tests;

[TestClass]
public class BookPartsTests
{
    [TestMethod]
    public void A_fetched_covers_file_ends_in_its_extension_not_its_type()
    {
        Assert.AreEqual(".jpg", MetadataFixerService.PictureExtension("image/jpeg"));
        Assert.AreEqual(".png", MetadataFixerService.PictureExtension("image/png"));
        Assert.AreEqual(".webp", MetadataFixerService.PictureExtension("image/webp"));
    }

    [TestMethod]
    public void Calibres_list_is_read_past_its_plugins_chatter_and_an_unknown_author_is_none()
    {
        var output = """
            Integration status: True
            [
              {"authors": "Low Tide & Shore", "comments": "A quiet book.", "cover": "M:\\Books\\Low Tide\\Harbour Lights (7)\\cover.jpg",
               "formats": ["M:\\Books\\Low Tide\\Harbour Lights (7)\\Harbour Lights - Low Tide.epub"], "id": 7,
               "identifiers": {"isbn": "9780306406157"}, "pubdate": "2019-05-01T12:00:00+00:00", "publisher": "Night Pier Press",
               "series": "Harbour", "series_index": 2.0, "tags": ["Fiction", "Sea"], "title": "Harbour Lights"},
              {"authors": "Unknown", "id": 8, "title": "Gulls", "pubdate": "0101-01-01T00:00:00+00:00", "tags": []}
            ]Integration status: True
            """;

        var books = Calibre.ParseList(output);

        Assert.HasCount(2, books);
        CollectionAssert.AreEqual(new[] { "Low Tide", "Shore" }, books[0].Authors.ToList());
        Assert.AreEqual("9780306406157", books[0].Identifiers["isbn"]);
        Assert.AreEqual(2.0, books[0].SeriesIndex);
        Assert.IsEmpty(books[1].Authors, "Calibre's \"Unknown\" means no author.");
        Assert.IsNull(BookShelf.YearOf(books[1].PubDate), "The year 101 is Calibre's \"no date\".");
        Assert.AreEqual("2019", BookShelf.YearOf(books[0].PubDate));
    }

    [TestMethod]
    public void Fields_go_to_calibredb_as_it_takes_them()
    {
        Assert.AreEqual("authors:Low Tide & Shore", MetadataFixerService.CalibreField(MetadataFields.Authors, ["Low Tide", "Shore"]));
        Assert.AreEqual("tags:Fiction,Sea  Shore", MetadataFixerService.CalibreField(MetadataFields.Genres, ["Fiction", "Sea, Shore"]), "A comma would split a genre in two.");
        Assert.AreEqual("pubdate:2019-01-01T12:00:00+00:00", MetadataFixerService.CalibreField(MetadataFields.Year, ["2019"]), "Midday with a time zone, or Calibre moves it a day.");
        Assert.AreEqual("pubdate:0101-01-01T00:00:00+00:00", MetadataFixerService.CalibreField(MetadataFields.Year, []), "No year puts Calibre's \"no date\" back.");
        Assert.AreEqual("identifiers:isbn:9780306406157,google:abc", MetadataFixerService.CalibreField(MetadataFields.Ids, ["isbn:9780306406157", "google:abc"]));
        Assert.AreEqual("comments:", MetadataFixerService.CalibreField(MetadataFields.Plot, []), "Nothing clears it.");
    }

    [TestMethod]
    public void An_opf_is_read_and_written_as_Calibre_does()
    {
        var book = new OpfBook
        {
            Title = "Harbour Lights",
            Authors = ["Low Tide"],
            Description = "A quiet book.",
            Genres = ["Fiction"],
            Year = "2019",
            Publisher = "Night Pier Press",
            Series = "Harbour",
            SeriesIndex = 2,
            Identifiers = new(StringComparer.OrdinalIgnoreCase) { ["isbn"] = "9780306406157" }
        };

        var read = Opf.Parse(XDocument.Parse(Opf.Write(book)));

        Assert.AreEqual("Harbour Lights", read.Title);
        CollectionAssert.AreEqual(new[] { "Low Tide" }, read.Authors);
        Assert.AreEqual("A quiet book.", read.Description);
        Assert.AreEqual("2019", read.Year);
        Assert.AreEqual("Night Pier Press", read.Publisher);
        Assert.AreEqual("Harbour", read.Series);
        Assert.AreEqual(2.0, read.SeriesIndex);
        Assert.AreEqual("9780306406157", read.Identifiers["isbn"]);

        // EPUB 3 writes an ISBN as a URN; Calibre keeps its own id among them.
        var epub = Opf.Parse(XDocument.Parse("""
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0"><metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
              <dc:title>Gulls</dc:title><dc:creator>Unknown</dc:creator>
              <dc:identifier>urn:isbn:9780306406157</dc:identifier>
              <dc:identifier xmlns:opf="http://www.idpf.org/2007/opf" opf:scheme="calibre">12</dc:identifier>
            </metadata></package>
            """));

        Assert.AreEqual("9780306406157", epub.Identifiers["isbn"]);
        Assert.AreEqual(12, epub.CalibreId);
        Assert.IsEmpty(epub.Authors);
    }

    [TestMethod]
    public void A_books_name_and_folder_say_what_they_can()
    {
        Assert.AreEqual(("Harbour Lights", "Low Tide"), BookShelf.FromName("Harbour Lights - Low Tide"));
        Assert.AreEqual(("Harbour Lights", (string?)null), BookShelf.FromName("Harbour Lights"));
        Assert.AreEqual(289, BookShelf.CalibreIdOf(@"M:\Books\Low Tide\Harbour Lights (289)"));
        Assert.IsNull(BookShelf.CalibreIdOf(@"M:\Books\Low Tide\Harbour Lights"));
    }

    [TestMethod]
    public void Only_real_genres_are_kept_from_what_the_sites_say()
    {
        var subjects = new[] { "Fantasy fiction", "Dragons", "Thrushes", "nyt:hardcover-fiction=2019-01-01", "Accessible book", "Juvenile fiction", "Fiction" };

        CollectionAssert.AreEqual(new[] { "Fantasy", "Children's" }, BookGenres.From(subjects, keepOthers: false), "Not what happens in it, not library notes; Fiction goes when there's more.");
        CollectionAssert.AreEqual(new[] { "Science fiction" }, BookGenres.From(["Science fiction"], keepOthers: false), "Not Science as well.");
        CollectionAssert.AreEqual(new[] { "Fantasy", "Epic" }, BookGenres.From(["Fiction / Fantasy / Epic"], keepOthers: true), "A store's category path; General says nothing.");
        CollectionAssert.AreEqual(new[] { "Fiction" }, BookGenres.From(["Fiction / General"], keepOthers: true));
    }

    [TestMethod]
    public void Titles_and_authors_match_however_they_are_written()
    {
        Assert.IsTrue(BookSource.SameTitle("Harbour Lights: A Novel", "Harbour Lights"), "Without its subtitle.");
        Assert.IsTrue(BookSource.SameTitle("Night Pier: Harbour: Gulls Return", "Harbour: Gulls Return"), "Without the series in front.");
        Assert.IsTrue(BookSource.SameTitle("Night Pier - 030 - Homecoming", "Homecoming"), "A numbered series in front.");
        Assert.IsTrue(BookSource.SameTitle("The Low Tide (Night Pier)", "The Low Tide"), "Without brackets.");
        Assert.IsFalse(BookSource.SameTitle("Night Pier: Gulls", "Night Pier: Shore"), "Only a series in common.");
        CollectionAssert.AreEqual(new[] { "Night Pier: Gulls", "Gulls", "Night Pier" }, BookSource.TitleForms("Night Pier: Gulls (Book 2)"), "Likeliest first: a series in front, then a subtitle.");
        Assert.IsTrue(BookSource.SameTitle("Harbour Lights", "Harbour Lights: A Novel"));
        Assert.IsTrue(BookSource.SameTitle("Harbour Lights (Harbour Book 2)", "Harbour lights"));
        Assert.IsFalse(BookSource.SameTitle("Harbour Lights", "Harbour Nights"));
        Assert.IsTrue(BookSource.SamePerson("J. R. Tide", "J.R. Tide"));
        Assert.IsTrue(BookSource.SamePerson("Tide, Low", "Low Tide"));
        Assert.IsFalse(BookSource.SamePerson("Low Tide", "Low Shore"));

        var item = new MetadataItem { Id = "x", Kind = MetadataKind.Books, Name = "x", Path = "x", Current = new() { [MetadataFields.Title] = ["Harbour Lights"], [MetadataFields.Authors] = ["Low Tide"] } };

        Assert.AreEqual(MetadataMatch.Exact, BookSource.Fit(item, "Harbour Lights", ["Low Tide"]));
        Assert.AreEqual(MetadataMatch.Unsure, BookSource.Fit(item, "Harbour Lights", ["Someone Else"]));
        Assert.AreEqual(MetadataMatch.None, BookSource.Fit(item, "Gulls", ["Low Tide"]));

        // Listed a little differently: a subtitle without its colon, a series in front another way.
        Assert.IsTrue(BookSource.SameTitle("Night Pier - 031 - The Farther Gulls", "Night Pier Stories - The Farther Gulls"), "The same title after different series.");
        Assert.IsFalse(BookSource.SameTitle("Night Pier: Gulls", "Night Pier: Shore"), "Still: only a series in common.");
        Assert.AreEqual(MetadataMatch.Unsure, BookSource.Fit(item, "Harbour Lights Real Stories Of The Shore", ["Low Tide"]), "More after it, by the same author: worth a look.");
        Assert.AreEqual(MetadataMatch.None, BookSource.Fit(item, "Harbour Lights Real Stories Of The Shore", ["Someone Else"]), "More after it, by someone else: not it.");
        Assert.IsFalse(BookSource.StartsTheOther("Harbour", "Harbour Lights"), "One word isn't enough.");
    }

    [TestMethod]
    public void Picked_ids_are_told_apart()
    {
        Assert.AreEqual("9780306406157", BookSource.Isbn("978-0-306-40615-7"));
        Assert.AreEqual("030640615X", BookSource.Isbn("0-306-40615-x"));
        Assert.IsNull(BookSource.Isbn("https://openlibrary.org/works/OL27482W"));
        Assert.AreEqual("OL27482W", OpenLibrarySource.WorkId("https://openlibrary.org/works/OL27482W/The_Book"));
        Assert.AreEqual("abcDEF123456", GoogleBooksSource.VolumeId("https://books.google.com/books?id=abcDEF123456&hl=en"));
        Assert.IsNull(GoogleBooksSource.VolumeId("OL123456789W"), "An Open Library id isn't a volume.");
    }

    [TestMethod]
    public void An_Open_Library_description_loses_the_lists_editors_add()
    {
        using var json = JsonDocument.Parse("""{"description":{"type":"/type/text","value":"A quiet book.\n----------\nAlso contained in:\n[Box set](/works/OL1W)"}}""");

        Assert.AreEqual("A quiet book.", OpenLibrarySource.Description(json.RootElement));
    }
}

[TestClass]
public class BookFixerTests : TempFolderTest
{
    /// <summary>A Calibre that keeps its books in memory and remembers what it was told.</summary>
    private sealed class FakeCalibre : ICalibre
    {
        public string? Program => "calibredb";

        public bool IsOpen { get; set; }

        public Dictionary<int, CalibreBook> Books { get; } = [];

        public List<(int Id, List<string> Fields)> Sets { get; } = [];

        public List<int> OpfWrites { get; } = [];

        public Task<IReadOnlyList<CalibreBook>?> ListAsync(string library, int? id = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CalibreBook>?>(Books.Values.Where(book => id is null || book.Id == id).ToList());

        public Task<string?> SetAsync(string library, int id, IReadOnlyList<string> fields, CancellationToken cancellationToken = default)
        {
            Sets.Add((id, [.. fields]));

            var book = Books[id];

            foreach (var field in fields)
            {
                var (name, value) = (field.Split(':', 2)[0], field.Split(':', 2)[1]);

                book = name switch
                {
                    "comments" => book with { Comments = value.Length == 0 ? null : value },
                    "tags" => book with { Tags = value.Split(',', StringSplitOptions.RemoveEmptyEntries) },
                    "publisher" => book with { Publisher = value.Length == 0 ? null : value },
                    _ => book
                };
            }

            Books[id] = book;

            return Task.FromResult<string?>(null);
        }

        public Task<string?> WriteOpfAsync(string library, IReadOnlyList<int> ids, CancellationToken cancellationToken = default)
        {
            OpfWrites.AddRange(ids);

            return Task.FromResult<string?>(null);
        }

        public List<int> Removed { get; } = [];

        public List<(List<string> Files, string Title, List<string> Authors)> Added { get; } = [];

        public Task<string?> RemoveAsync(string library, int id, CancellationToken cancellationToken = default)
        {
            Removed.Add(id);
            Books.Remove(id);

            return Task.FromResult<string?>(null);
        }

        public Task<(int? Id, string? Problem)> AddAsync(string library, IReadOnlyList<string> files, string title, IReadOnlyList<string> authors, CancellationToken cancellationToken = default)
        {
            Added.Add(([.. files], title, [.. authors]));

            return Task.FromResult<(int?, string?)>((500, null));
        }
    }

    /// <summary>A book site that has one book, found by its title.</summary>
    private sealed class FakeBookSite(string name, string title, Dictionary<string, List<string>> values, bool backup = false) : IMetadataSource
    {
        public string Name => name;

        public bool IsBackup => backup;

        public int Calls { get; private set; }

        public MetadataKind Kind => MetadataKind.Books;

        public bool IsMatcher => true;

        public IReadOnlyCollection<string> Provides { get; } = MetadataFields.Book.Select(field => field.Key).ToList();

        public string? NotReady(SimplifiarrSettings settings) => null;

        public Task<MetadataFound?> LookupAsync(MetadataItem item, IReadOnlyList<string> ids, SimplifiarrSettings settings, string? chosenId, CancellationToken cancellationToken) =>
            Task.FromResult(++Calls > 0 &&
                BookSource.SameTitle(item.Get(MetadataFields.Title).FirstOrDefault() ?? string.Empty, title)
                    ? new MetadataFound { Source = name, Match = MetadataMatch.Exact, FoundAs = title, Link = "https://books.example/1", Values = values }
                    : null);
    }

    private static readonly Dictionary<string, List<string>> Found =
        new()
        {
            [MetadataFields.Title] = ["Harbour Lights"],
            [MetadataFields.Authors] = ["Low Tide"],
            [MetadataFields.Plot] = ["A quiet book about a pier."],
            [MetadataFields.Genres] = ["Fiction", "Sea"],
            [MetadataFields.Publisher] = ["Night Pier Press"],
            [MetadataFields.Ids] = ["isbn:9780306406157"]
        };

    private (MetadataFixerService Fixer, JellyfinSettings Settings) Fixer(string library, ICalibre calibre, IReadOnlyList<IMetadataSource>? sources = null)
    {
        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, BookLibraryPath = library }];

        var http = new HttpClient(new FakeMetadataWeb());

        return (
            new MetadataFixerService(
                new JellyfinClient(http, settings),
                settings,
                new HistoryService(settings),
                http,
                sources ?? [new FakeBookSite("Book Site", "Harbour Lights", Found)],
                Path.Combine(Folder, "data"),
                calibre: calibre),
            settings);
    }

    private (string Library, FakeCalibre Calibre) CalibreLibrary()
    {
        var library = Path.Combine(Folder, "books");
        var bookFolder = Path.Combine(library, "Low Tide", "Harbour Lights (7)");

        Directory.CreateDirectory(bookFolder);
        File.WriteAllText(Path.Combine(library, "metadata.db"), string.Empty);

        var calibre = new FakeCalibre();
        calibre.Books[7] =
            new CalibreBook(7, "Harbour Lights", ["Low Tide"], null, [], new Dictionary<string, string>(), null, null, null, null, null, [Path.Combine(bookFolder, "Harbour Lights - Low Tide.epub")]);

        return (library, calibre);
    }

    /// <summary>A book site that only knows its book by ISBN, and remembers the ids it was asked with.</summary>
    private sealed class IsbnSite : IMetadataSource
    {
        public string Name => "Isbn Site";

        public bool IsBackup => false;

        public List<string> Asked { get; } = [];

        public MetadataKind Kind => MetadataKind.Books;

        public bool IsMatcher => true;

        public IReadOnlyCollection<string> Provides { get; } = MetadataFields.Book.Select(field => field.Key).ToList();

        public string? NotReady(SimplifiarrSettings settings) => null;

        public Task<MetadataFound?> LookupAsync(MetadataItem item, IReadOnlyList<string> ids, SimplifiarrSettings settings, string? chosenId, CancellationToken cancellationToken)
        {
            Asked.AddRange(ids);

            return Task.FromResult<MetadataFound?>(
                MetadataIds.Get(ids, "isbn") == "9780306406157"
                    ? new MetadataFound { Source = Name, Match = MetadataMatch.Exact, FoundAs = "Harbour Lights", Link = "https://books.example/1", Values = Found }
                    : new MetadataFound { Source = Name, Match = MetadataMatch.None });
        }
    }

    [TestMethod]
    public async Task A_book_is_looked_up_by_the_isbn_inside_its_epub_when_calibre_has_none()
    {
        var (library, calibre) = CalibreLibrary();
        BookIsbnTests.Epub(
            calibre.Books[7].Formats[0],
            string.Empty,
            ("copyright.xhtml", "<p>ISBN 978-0-306-40615-7</p>"));

        var site = new IsbnSite();
        var (fixer, _) = Fixer(library, calibre, [site]);

        await fixer.ScanAsync(MetadataKind.Books);

        var review = fixer.State(MetadataKind.Books).Reviews.Single();

        CollectionAssert.Contains(site.Asked, "isbn:9780306406157");
        Assert.AreEqual(MetadataMatch.Exact, review.Match);
        CollectionAssert.Contains(review.Changes.Single(change => change.Field == MetadataFields.Ids).New.ToList(), "isbn:9780306406157", "The ISBN is offered for Calibre to keep.");
    }

    [TestMethod]
    public async Task A_bundles_messy_title_and_author_are_looked_up_as_the_book_and_offered_fixed()
    {
        var (library, calibre) = CalibreLibrary();
        calibre.Books[7] = calibre.Books[7] with { Title = "Harbour Lights - Low Tide", Authors = ["Humble Bundle"] };

        var (fixer, _) = Fixer(library, calibre);

        await fixer.ScanAsync(MetadataKind.Books);

        var review = fixer.State(MetadataKind.Books).Reviews.Single();

        Assert.AreEqual(MetadataMatch.Exact, review.Match);
        Assert.AreEqual("Harbour Lights", review.Changes.Single(change => change.Field == MetadataFields.Title).New.Single());
        Assert.AreEqual("Low Tide", review.Changes.Single(change => change.Field == MetadataFields.Authors).New.Single());
        Assert.AreEqual("Humble Bundle", review.Changes.Single(change => change.Field == MetadataFields.Authors).Now.Single(), "Undo puts the old one back.");
    }

    [TestMethod]
    public async Task A_recipe_no_site_knows_says_its_a_recipe()
    {
        var (library, calibre) = CalibreLibrary();
        calibre.Books[7] = calibre.Books[7] with { Title = "Easy Pizza Dough" };
        BookIsbnTests.Epub(
            calibre.Books[7].Formats[0],
            string.Empty,
            ("recipe.xhtml", "<p>Ingredients: 4 cups flour, 2 tsp yeast, 1 tbsp salt, 400 ml water. Preheat the oven, knead, then bake.</p>"));

        var (fixer, _) = Fixer(library, calibre);

        await fixer.ScanAsync(MetadataKind.Books);

        var review = fixer.State(MetadataKind.Books).Reviews.Single();

        Assert.AreEqual(MetadataMatch.None, review.Match);
        StringAssert.Contains(review.Problem, "recipe");
    }

    [TestMethod]
    public async Task A_recipe_moves_out_of_calibre_to_the_recipes_folder_beside_the_library_and_undo_adds_it_back()
    {
        var (library, calibre) = CalibreLibrary();
        calibre.Books[7] = calibre.Books[7] with { Title = "Easy Pizza Dough" };
        BookIsbnTests.Epub(calibre.Books[7].Formats[0], string.Empty, ("recipe.xhtml", "<p>Ingredients: 4 cups flour, 2 tsp yeast, 1 tbsp salt, 400 ml water. Preheat the oven, knead, then bake.</p>"));

        var (fixer, _) = Fixer(library, calibre);

        await fixer.ScanAsync(MetadataKind.Books);

        var review = fixer.State(MetadataKind.Books).Reviews.Single();
        Assert.AreEqual(MetadataFixerService.RecipesFolder, review.MoveTo);

        calibre.IsOpen = true;
        var (refused, why) = await fixer.MoveBookOutAsync(review);
        Assert.IsFalse(refused);
        StringAssert.Contains(why, "Calibre is open");
        Assert.IsEmpty(calibre.Removed);

        calibre.IsOpen = false;
        var (done, message) = await fixer.MoveBookOutAsync(review);

        var moved = Path.Combine(Folder, "Recipes", "Harbour Lights - Low Tide.epub");
        Assert.IsTrue(done, message);
        Assert.IsTrue(File.Exists(moved), "Beside the library, not inside it.");
        CollectionAssert.AreEqual(new[] { 7 }, calibre.Removed);
        Assert.IsEmpty(fixer.State(MetadataKind.Books).Reviews);

        var (undone, undoMessage) = await fixer.UndoAsync(fixer.Undos(MetadataKind.Books).Single().Id);

        Assert.IsTrue(undone, undoMessage);
        Assert.AreEqual("Easy Pizza Dough", calibre.Added.Single().Title);
        CollectionAssert.AreEqual(new[] { "Low Tide" }, calibre.Added.Single().Authors);
        Assert.IsFalse(File.Exists(moved));
        Assert.IsFalse(Directory.Exists(Path.Combine(Folder, "Recipes")), "The emptied folder goes too.");
    }

    [TestMethod]
    public async Task A_calibre_entry_with_no_book_file_still_moves_to_sort()
    {
        var (library, calibre) = CalibreLibrary();
        var folder = Path.GetDirectoryName(calibre.Books[7].Formats[0])!;
        var script = Path.Combine(folder, "pier-tidy - Unknown.ps1");
        File.WriteAllText(script, "Get-ChildItem");
        File.WriteAllText(Path.Combine(folder, "metadata.opf"), "<package/>");
        calibre.Books[7] = calibre.Books[7] with { Title = "pier-tidy", Formats = [script] };

        var (fixer, _) = Fixer(library, calibre);

        await fixer.ScanAsync(MetadataKind.Books);

        var review = fixer.State(MetadataKind.Books).Reviews.Single();
        var (done, message) = await fixer.MoveBookOutAsync(review, MetadataFixerService.SortFolder);

        Assert.IsTrue(done, message);
        Assert.IsTrue(File.Exists(Path.Combine(Folder, "Sort", "pier-tidy - Unknown.ps1")));
        Assert.IsFalse(File.Exists(Path.Combine(Folder, "Sort", "metadata.opf")), "Calibre's own files stay with Calibre.");
        CollectionAssert.AreEqual(new[] { 7 }, calibre.Removed);
    }

    [TestMethod]
    public async Task A_loose_read_me_moves_to_sort_with_its_opf_and_undo_puts_it_back()
    {
        var library = Path.Combine(Folder, "books");
        var file = BookIsbnTests.Epub(Path.Combine(library, "Downloads", "lanternhouse.epub"), string.Empty, ("terms.xhtml", "<p>Terms of use for these printable files.</p>"));
        File.WriteAllText(BookShelf.SidecarOf(file), Opf.Write(new OpfBook { Title = "lanternhouse" }));

        var (fixer, _) = Fixer(library, new FakeCalibre());

        await fixer.ScanAsync(MetadataKind.Books);

        var review = fixer.State(MetadataKind.Books).Reviews.Single();
        Assert.AreEqual(MetadataFixerService.SortFolder, review.MoveTo);
        StringAssert.Contains(review.Problem, "words");

        var (done, message) = await fixer.MoveBookOutAsync(review);

        Assert.IsTrue(done, message);
        Assert.IsTrue(File.Exists(Path.Combine(Folder, "Sort", "lanternhouse.epub")));
        Assert.IsTrue(File.Exists(Path.Combine(Folder, "Sort", "lanternhouse.opf")));
        Assert.IsFalse(File.Exists(file));

        Assert.IsTrue((await fixer.UndoAsync(fixer.Undos(MetadataKind.Books).Single().Id)).Done);
        Assert.IsTrue(File.Exists(file));
        Assert.IsTrue(File.Exists(BookShelf.SidecarOf(file)));
    }

    [TestMethod]
    public async Task Any_book_no_site_knows_can_be_said_to_be_a_recipe_or_not_a_book()
    {
        var library = Path.Combine(Folder, "books");
        var file = BookIsbnTests.Epub(Path.Combine(library, "Downloads", "Lantern Notes.epub"), string.Empty, ("text.xhtml", $"<p>{string.Join(' ', Enumerable.Repeat("pier", 6000))}</p>"));

        var (fixer, _) = Fixer(library, new FakeCalibre(), [new FakeBookSite("Book Site", "Gulls", Found)]);

        await fixer.ScanAsync(MetadataKind.Books);

        var review = fixer.State(MetadataKind.Books).Reviews.Single();
        Assert.AreEqual(MetadataMatch.None, review.Match);
        Assert.IsNull(review.MoveTo, "Long enough to be a book: nothing guessed.");

        var (refused, why) = await fixer.MoveBookOutAsync(review, "Elsewhere");
        Assert.IsFalse(refused);
        StringAssert.Contains(why, "Recipes");

        var (done, message) = await fixer.MoveBookOutAsync(review, MetadataFixerService.RecipesFolder);
        Assert.IsTrue(done, message);
        Assert.IsTrue(File.Exists(Path.Combine(Folder, "Recipes", "Lantern Notes.epub")));
        Assert.IsFalse(File.Exists(file));
    }

    [TestMethod]
    public void The_folder_beside_the_library_is_its_parents_and_a_drive_root_has_none()
    {
        Assert.AreEqual(Path.Combine(@"D:\Media", "Recipes"), MetadataFixerService.BesideLibrary(@"D:\Media\Books\", "Recipes").Folder);
        Assert.IsNull(MetadataFixerService.BesideLibrary(@"D:\", "Recipes").Folder);
        Assert.AreEqual(345, Calibre.AddedId("Added book ids: 345"));
        Assert.IsNull(Calibre.AddedId("nothing"));
    }

    [TestMethod]
    public async Task A_series_named_in_its_title_is_offered_and_written_to_calibre_with_its_number()
    {
        var (library, calibre) = CalibreLibrary();
        calibre.Books[7] = calibre.Books[7] with { Title = "Pier Tales 2: Harbour Lights" };

        var (fixer, _) = Fixer(library, calibre);

        await fixer.ScanAsync(MetadataKind.Books);

        var review = fixer.State(MetadataKind.Books).Reviews.Single();
        var series = review.Changes.Single(change => change.Field == MetadataFields.BookSeries);

        Assert.AreEqual("Pier Tales #2", series.New.Single());
        Assert.AreEqual(1, (await fixer.ApplyAsync(MetadataKind.Books, [new MetadataApply(review, [MetadataFields.BookSeries])])).Fixed);

        var set = calibre.Sets.Single().Fields;
        CollectionAssert.Contains(set, "series:Pier Tales");
        CollectionAssert.Contains(set, "series_index:2");
    }

    [TestMethod]
    public async Task A_backup_source_is_only_asked_when_the_others_found_nothing()
    {
        var (library, calibre) = CalibreLibrary();
        var backup = new FakeBookSite("Backup", "Harbour Lights", Found, backup: true);
        var (fixer, _) = Fixer(library, calibre, [new FakeBookSite("Book Site", "Harbour Lights", Found), backup]);

        await fixer.ScanAsync(MetadataKind.Books);

        Assert.AreEqual(0, backup.Calls, "Found already: the backup's allowance is kept.");

        var missing = new FakeBookSite("Book Site", "Gulls", Found);
        backup = new FakeBookSite("Backup", "Harbour Lights", Found, backup: true);
        (fixer, _) = Fixer(library, calibre, [missing, backup]);

        await fixer.ScanAsync(MetadataKind.Books);

        Assert.AreEqual(1, backup.Calls);
        Assert.AreEqual("Backup", fixer.State(MetadataKind.Books).Reviews.Single().MatchSource);
    }

    [TestMethod]
    public async Task What_was_left_unticked_isnt_offered_by_the_next_check()
    {
        var (library, calibre) = CalibreLibrary();
        var (fixer, _) = Fixer(library, calibre);

        await fixer.ScanAsync(MetadataKind.Books);

        var review = fixer.State(MetadataKind.Books).Reviews.Single();
        var applied = review.Changes.Select(change => change.Field).Where(field => field != MetadataFields.Plot).ToList();

        Assert.AreEqual(1, (await fixer.ApplyAsync(MetadataKind.Books, [new MetadataApply(review, applied)])).Fixed);

        await fixer.ScanAsync(MetadataKind.Books);

        var state = fixer.State(MetadataKind.Books);

        Assert.IsEmpty(state.Reviews, "Its description was said no to.");
        Assert.AreEqual(1, state.Decided);
        Assert.AreEqual(MetadataFields.Plot, fixer.Decisions(MetadataKind.Books).Single(decision => decision.What == MetadataDecisionKind.Declined).Field);
    }

    [TestMethod]
    public async Task A_Calibre_books_missing_details_are_found_applied_through_Calibre_and_undone()
    {
        var (library, calibre) = CalibreLibrary();
        var (fixer, _) = Fixer(library, calibre);

        await fixer.ScanAsync(MetadataKind.Books);

        var state = fixer.State(MetadataKind.Books);
        Assert.IsNull(state.Error, state.Error);

        var review = state.Reviews.Single();

        Assert.AreEqual(MetadataMatch.Exact, review.Match);
        CollectionAssert.IsSubsetOf(new[] { MetadataFields.Plot, MetadataFields.Genres, MetadataFields.Publisher, MetadataFields.Ids }, review.Changes.Select(change => change.Field).ToList());
        Assert.IsFalse(review.Changes.Any(change => change.Field is MetadataFields.Title or MetadataFields.Authors), "What it has stays.");

        var result = await fixer.ApplyAsync(MetadataKind.Books, [new MetadataApply(review, review.Changes.Select(change => change.Field).ToList())]);

        Assert.AreEqual(1, result.Fixed, string.Join(" ", result.Problems));
        CollectionAssert.Contains(calibre.Sets.Single().Fields, "comments:A quiet book about a pier.");
        CollectionAssert.Contains(calibre.Sets.Single().Fields, "tags:Fiction,Sea");
        CollectionAssert.Contains(calibre.OpfWrites, 7, "metadata.opf is rewritten for Jellyfin.");
        Assert.AreEqual("Night Pier Press", calibre.Books[7].Publisher);

        var (done, message) = await fixer.UndoAsync(fixer.Undos(MetadataKind.Books).Single().Id);

        Assert.IsTrue(done, message);
        CollectionAssert.Contains(calibre.Sets[^1].Fields, "comments:", "The description it didn't have is taken off again.");
        Assert.IsNull(calibre.Books[7].Publisher);
        Assert.IsEmpty(calibre.Books[7].Tags);
    }

    [TestMethod]
    public async Task A_checks_results_are_still_there_after_a_restart_and_can_be_applied()
    {
        var (library, calibre) = CalibreLibrary();
        var (fixer, _) = Fixer(library, calibre);

        await fixer.ScanAsync(MetadataKind.Books);

        var before = fixer.State(MetadataKind.Books);

        // The app restarts: a new fixer on the same data folder.
        var (restarted, _) = Fixer(library, calibre);
        var after = restarted.State(MetadataKind.Books);
        var review = after.Reviews.Single();

        Assert.AreEqual(before.FinishedUtc, after.FinishedUtc);
        Assert.HasCount(before.Reviews.Single().Changes.Count, review.Changes);
        Assert.AreEqual(MetadataMatch.Exact, review.Match);
        Assert.IsFalse(after.Running);

        var result = await restarted.ApplyAsync(MetadataKind.Books, [new MetadataApply(review, review.Changes.Select(change => change.Field).ToList())]);

        Assert.AreEqual(1, result.Fixed, string.Join(" ", result.Problems));

        var (again, _) = Fixer(library, calibre);

        Assert.IsEmpty(again.State(MetadataKind.Books).Reviews, "What was applied is gone from the kept list too.");
    }

    [TestMethod]
    public async Task Nothing_is_changed_while_Calibre_is_open()
    {
        var (library, calibre) = CalibreLibrary();
        var (fixer, _) = Fixer(library, calibre);

        await fixer.ScanAsync(MetadataKind.Books);

        var review = fixer.State(MetadataKind.Books).Reviews.Single();
        calibre.IsOpen = true;

        var result = await fixer.ApplyAsync(MetadataKind.Books, [new MetadataApply(review, review.Changes.Select(change => change.Field).ToList())]);

        Assert.AreEqual(0, result.Fixed);
        StringAssert.Contains(result.Problems.Single(), "Calibre is open");
        Assert.IsEmpty(calibre.Sets);
        Assert.IsEmpty(fixer.Undos(MetadataKind.Books), "Nothing to undo.");
    }

    [TestMethod]
    public async Task A_loose_book_gets_an_opf_beside_it_and_undo_takes_it_away()
    {
        var library = Path.Combine(Folder, "books");
        var book = Path.Combine(library, "Harbour Lights - Low Tide.pdf");

        Directory.CreateDirectory(library);
        await File.WriteAllBytesAsync(book, [1, 2, 3]);

        var (fixer, _) = Fixer(library, new FakeCalibre());

        await fixer.ScanAsync(MetadataKind.Books);

        var review = fixer.State(MetadataKind.Books).Reviews.Single();

        Assert.AreEqual(book, review.Item.Path);
        Assert.AreEqual("Low Tide - Harbour Lights", review.Item.Name, "Its name says its title and author.");

        var result = await fixer.ApplyAsync(MetadataKind.Books, [new MetadataApply(review, review.Changes.Select(change => change.Field).ToList())]);

        Assert.AreEqual(1, result.Fixed, string.Join(" ", result.Problems));

        var sidecar = Path.ChangeExtension(book, ".opf");
        var written = Opf.Read(sidecar)!;

        Assert.AreEqual("Harbour Lights", written.Title);
        CollectionAssert.AreEqual(new[] { "Low Tide" }, written.Authors, "What it had goes into the .opf too.");
        Assert.AreEqual("Night Pier Press", written.Publisher);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(book), "The book itself is never rewritten.");

        var (done, message) = await fixer.UndoAsync(fixer.Undos(MetadataKind.Books).Single().Id);

        Assert.IsTrue(done, message);
        Assert.IsFalse(File.Exists(sidecar));
    }
}
