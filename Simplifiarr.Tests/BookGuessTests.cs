using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services.Metadata;

namespace Simplifiarr.Tests;

[TestClass]
public class BookGuessTests
{
    private static MetadataItem Book(string title, params string[] authors) =>
        new BookRecord { Path = "x", Title = title, Authors = [.. authors] }.ToItem();

    private static void Guessed(string title, string author, string expectedTitle, params string[] expectedAuthors)
    {
        var guess = BookGuess.Guess(Book(title, author));

        Assert.IsNotNull(guess, title);
        Assert.AreEqual(expectedTitle, guess.Value.Title);
        CollectionAssert.AreEqual(expectedAuthors, guess.Value.Authors, title);
    }

    [TestMethod]
    public void A_title_with_its_author_in_it_is_split_when_the_author_is_a_placeholder()
    {
        Guessed("Quiet Harbour - Ada Moss", "Humble Bundle", "Quiet Harbour", "Ada Moss");
        Guessed("Ada Moss - quiet harbour", "Unknown", "quiet harbour", "Ada Moss");
        Guessed("Harbour Tales 1_ The Way of the Pi - Ann Tide", "Ann Tide", "Harbour Tales 1: The Way of the Pi", "Ann Tide");
    }

    [TestMethod]
    public void A_file_name_for_a_title_gives_the_title_and_the_authors_surnames()
    {
        Guessed("QuietPier_Tide", "Humble Bundle", "Quiet Pier", "Tide");
        Guessed("Lantern101_MossGrey", "Humble Bundle", "Lantern 101", "Moss", "Grey");
        Guessed("pierlight_moss", "Humble Bundle", "pierlight", "moss");
        Guessed("The_Lighthouse", "J. R. Tide", "The Lighthouse", "J. R. Tide");
        Guessed("TheQuietPier", "Ann Tide", "The Quiet Pier", "Ann Tide");
    }

    [TestMethod]
    public void Fine_details_are_left_alone()
    {
        Assert.IsNull(BookGuess.Guess(Book("Low Water", "Ada Moss")));
        Assert.IsNull(BookGuess.Guess(Book("iPhone Basics", "Ann Tide")));
        Assert.IsNull(BookGuess.Guess(Book("McCarthy", "Ann Tide")));
        Assert.IsNull(BookGuess.Guess(Book("Harbour - Lights", "Low Tide")), "Neither side is its author.");
        Assert.IsFalse(BookGuess.HasMessyTitle(Book("Low Water", "Ada Moss")));
        Assert.IsTrue(BookGuess.HasMessyTitle(Book("QuietPier_Tide", "Humble Bundle")));
    }

    [TestMethod]
    public void A_placeholder_author_is_looked_up_as_no_author()
    {
        var item = Book("lanternhouse", "Unknown");
        var asked = BookGuess.ForLookup(item);

        Assert.IsEmpty(asked.Get(MetadataFields.Authors));
        Assert.AreEqual("lanternhouse", asked.Get(MetadataFields.Title).Single());
        CollectionAssert.AreEqual(new[] { "Unknown" }, item.Get(MetadataFields.Authors).ToList(), "The book itself is unchanged.");
        Assert.IsTrue(BookGuess.IsPlaceholderAuthor("Humble Bundle"));
        Assert.IsFalse(BookGuess.IsPlaceholderAuthor("Ada Moss"));
    }
}

[TestClass]
public class BookContentTests
{
    private static string Words(int count) => string.Join(' ', Enumerable.Repeat("pier", count));

    [TestMethod]
    public void A_recipe_a_short_document_and_a_book_are_told_apart()
    {
        var recipe = "Ingredients: 2 cups flour, 1 tbsp salt, 3 tsp yeast, 250 ml water. Preheat the oven. Knead, then bake. Serves 4. " + Words(300);

        Assert.AreEqual(BookNature.Recipe, BookContent.Judge(recipe).Nature);
        Assert.AreEqual(BookNature.Short, BookContent.Judge("Terms of use for these files. " + Words(900)).Nature);
        Assert.AreEqual(BookNature.Book, BookContent.Judge(recipe + Words(BookContent.ShortWords)).Nature, "A cookbook is a book.");
    }

    [TestMethod]
    public void A_food_name_sounds_like_a_recipe()
    {
        Assert.IsTrue(BookContent.SoundsLikeFood("Easy Pizza Dough"));
        Assert.IsTrue(BookContent.SoundsLikeFood("recipesite.com_Recipe-To...ervings=18"));
        Assert.IsFalse(BookContent.SoundsLikeFood("Quiet Harbour"));
    }

    [TestMethod]
    public void The_card_says_why()
    {
        StringAssert.Contains(BookContent.Problem(BookNature.Recipe, 2031), "recipe");
        StringAssert.Contains(BookContent.Problem(BookNature.Short, 935), "935 words");
        Assert.IsNull(BookContent.Problem(BookNature.Book, 90000));
    }
}

[TestClass]
public class BookMatchTests
{
    private static MetadataItem Book(string title, params string[] authors) =>
        new BookRecord { Path = "x", Title = title, Authors = [.. authors] }.ToItem();

    [TestMethod]
    public void An_email_for_an_author_is_none_and_a_name_in_brackets_is_the_author()
    {
        var guess = BookGuess.Guess(Book("[Pier Tales] - 01 - The Rising Tide (Ann Tide)", "someone@example.com"));

        Assert.IsNotNull(guess);
        Assert.AreEqual("[Pier Tales] - 01 - The Rising Tide", guess.Value.Title);
        CollectionAssert.AreEqual(new[] { "Ann Tide" }, guess.Value.Authors);
        Assert.IsNull(BookGuess.Guess(Book("The Rising Tide (Pier Tales 1)", "Ann Tide")), "With a real author, brackets are left alone.");
    }

    [TestMethod]
    public void A_book_found_by_isbn_needs_only_its_author_or_part_of_its_title_to_agree()
    {
        var cut = Book("Pier Tales 2: The Trail of the", "Ann Tide");

        Assert.AreEqual(MetadataMatch.Exact, BookSource.IsbnFit(cut, "Something Else Entirely", ["Ann Tide"]), "The same author.");
        Assert.AreEqual(MetadataMatch.Exact, BookSource.IsbnFit(cut, "The Trail of the Lantern", ["Someone Else"]), "Its title, cut short.");
        Assert.AreEqual(MetadataMatch.None, BookSource.IsbnFit(cut, "Gulls", ["Someone Else"]));
        Assert.AreEqual(MetadataMatch.Exact, BookSource.IsbnFit(Book("Harbour Academy 0: Origins", "Ann Tide"), "Harbour Academy", ["Low Moss,Ann Tide"]), "\"A Name,B Name\" is two people.");
    }

    [TestMethod]
    public void A_title_cut_short_by_a_file_name_still_fits_by_the_same_author()
    {
        Assert.IsTrue(BookSource.StartsTheOther("The Dangerous Gam", "The Dangerous Games"));
        Assert.IsTrue(BookSource.StartsTheOther("The Way of the Ap", "The Way of the Apprentice"));
        Assert.IsFalse(BookSource.StartsTheOther("The Way of the Ap", "The Way of the Gulls"));
        Assert.AreEqual(MetadataMatch.Unsure, BookSource.Fit(Book("Pier Tales 10: The Final Showdo", "Ann Tide"), "Pier Tales - The Final Showdown", ["Ann Tide"]));
    }

    [TestMethod]
    public void A_title_is_also_searched_without_its_edition_or_a_leading_the()
    {
        CollectionAssert.Contains(BookSource.TitleForms("Sewing Basics, 3rd Edition"), "Sewing Basics");
        CollectionAssert.Contains(BookSource.TitleForms("The Guide to Piers"), "Guide to Piers");
        Assert.AreEqual("The Guide to Piers", BookSource.TitleForms("The Guide to Piers")[0], "As it is, first.");
        Assert.IsTrue(BookSource.SameTitle("The Guide to Piers", "Guide to Piers"));
    }
}

[TestClass]
public class BookSeriesTests
{
    [TestMethod]
    public void A_sites_series_listing_is_read_with_its_number()
    {
        Assert.AreEqual(("Pier Tales", (double?)2), BookSeriesText.FromListing("Pier Tales, Book 2"));
        Assert.AreEqual(("Pier tales", (double?)10), BookSeriesText.FromListing("Pier tales ; 10"));
        Assert.AreEqual(("Pier Tales", (double?)3), BookSeriesText.FromListing("Pier Tales #3"));
        Assert.AreEqual(("Harbour, Pier tales", (double?)null), BookSeriesText.FromListing("Harbour, Pier tales ;"));
        Assert.IsNull(BookSeriesText.FromListing("  "));
    }

    [TestMethod]
    public void A_title_names_its_series_only_with_a_clear_number()
    {
        Assert.AreEqual(("Pier Tales", 2.0), BookSeriesText.FromTitle("Pier Tales 2: The Trail of the Lantern"));
        Assert.AreEqual(("Harbour Academy", 8.6), BookSeriesText.FromTitle("Harbour Academy 8.6: Live and Let Gulls"));
        Assert.AreEqual(("The Lantern", 3.0), BookSeriesText.FromTitle("Quiet Pier (The Lantern #3)"));
        Assert.AreEqual(("Pier Apprentice", 1.0), BookSeriesText.FromTitle("[Pier Apprentice] - 01 - The Rising Tide"));
        Assert.AreEqual(("Pier Tales", 4.0), BookSeriesText.FromTitle("Pier Tales Book 4"));
        Assert.IsNull(BookSeriesText.FromTitle("Catch 22"));
        Assert.IsNull(BookSeriesText.FromTitle("1984"));
        Assert.IsNull(BookSeriesText.FromTitle("The Quiet Harbour"));
    }

    [TestMethod]
    public void The_series_field_goes_to_calibre_as_its_name_and_number()
    {
        CollectionAssert.AreEqual(new[] { "series:Pier Tales", "series_index:2.5" }, MetadataFixerService.CalibreFields(MetadataFields.BookSeries, ["Pier Tales #2.5"]).ToList());
        CollectionAssert.AreEqual(new[] { "series:" }, MetadataFixerService.CalibreFields(MetadataFields.BookSeries, []).ToList(), "No series clears it.");
        Assert.AreEqual(("Pier Tales", (double?)2), BookSeriesText.Parse("Pier Tales #2"));
        Assert.AreEqual(("Pier Tales", (double?)null), BookSeriesText.Parse("Pier Tales"));
    }
}
