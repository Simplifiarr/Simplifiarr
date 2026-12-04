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
