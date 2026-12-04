using System.IO.Compression;
using System.Text.RegularExpressions;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>What a book file turned out to be when no book site knows it.</summary>
public enum BookNature
{
    /// <summary>Long enough to be a book, or unreadable: nothing to say.</summary>
    Book,

    /// <summary>A recipe (ingredients, measures, an oven), not a book.</summary>
    Recipe,

    /// <summary>A few pages: a read-me, an article, a leaflet.</summary>
    Short
}

/// <summary>
/// Reads a book's own text to tell a book from something that isn't one:
/// a saved recipe, a read-me that came with a download, a short article.
/// </summary>
public static partial class BookContent
{
    /// <summary>Fewer words than this isn't a book (a short story collection has more).</summary>
    public const int ShortWords = 5000;

    [GeneratedRegex(@"\b\d+(?:[/.]\d+)?\s*(?:cups?|tbsp|tablespoons?|tsp|teaspoons?|grams?|g|kg|oz|ounces?|ml|lbs?|pounds?|pinch)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Measure();

    [GeneratedRegex(@"\b(?:ingredients|preheat(?:ed)?|bake|knead|simmer|whisk|serves|yield|oven|recipe)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Cooking();

    [GeneratedRegex(@"recipe|\b(?:dough|pizza|cookies?|cake|bread|sauce|soup|salad|muffins?|brownies?|pancakes?|cocktails?|smoothies?|casserole|lasagna|chili|curry)\b", RegexOptions.IgnoreCase)]
    private static partial Regex FoodWord();

    /// <summary>What these words are: a recipe, a short document, or a book.</summary>
    public static (BookNature Nature, int Words) Judge(string text)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

        if (words >= ShortWords)
        {
            return (BookNature.Book, words);
        }

        var recipe = Measure().Count(text) >= 4 && Cooking().Count(text) >= 3;

        return (recipe ? BookNature.Recipe : BookNature.Short, words);
    }

    /// <summary>A title that sounds like food: "Easy Pizza Dough".</summary>
    public static bool SoundsLikeFood(string title) => FoodWord().IsMatch(title);

    /// <summary>The text of an EPUB's pages, tags left out; null when it can't be read.</summary>
    public static string? EpubText(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var text = new System.Text.StringBuilder();

            foreach (var page in zip.Entries.Where(entry =>
                         entry.FullName.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase) ||
                         entry.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                         entry.FullName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)))
            {
                using var reader = new StreamReader(page.Open());

                text.Append(Tags().Replace(reader.ReadToEnd(), " ")).Append(' ');

                // Long enough to be a book: no need to read the rest.
                if (text.Length > ShortWords * 12)
                {
                    break;
                }
            }

            return System.Net.WebUtility.HtmlDecode(text.ToString());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"<(?:script|style)[^>]*>.*?</(?:script|style)>|<[^>]+>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Tags();

    /// <summary>
    /// What a book (a loose file, or a Calibre book's folder) is, by its
    /// EPUB's text. A book with no EPUB is judged by its title alone: only a
    /// food name says recipe.
    /// </summary>
    public static (BookNature Nature, int Words) Of(BookRecord book)
    {
        string? epub = null;

        try
        {
            epub = File.Exists(book.Path)
                ? Path.GetExtension(book.Path).Equals(".epub", StringComparison.OrdinalIgnoreCase) ? book.Path : null
                : Directory.Exists(book.Path) ? Directory.EnumerateFiles(book.Path, "*.epub").FirstOrDefault() : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        if (epub is not null && EpubText(epub) is { } text)
        {
            var judged = Judge(text);

            // A short one named for food is a recipe even without measures in it.
            return judged.Nature == BookNature.Short && SoundsLikeFood(book.Title) ? (BookNature.Recipe, judged.Words) : judged;
        }

        return SoundsLikeFood(book.Title) ? (BookNature.Recipe, 0) : (BookNature.Book, 0);
    }

    /// <summary>What the card says about it; null for a book.</summary>
    public static string? Problem(BookNature nature, int words) =>
        nature switch
        {
            BookNature.Recipe when words > 0 => $"This looks like a recipe, not a book ({words:N0} words, with ingredients and steps), so no book site lists it.",
            BookNature.Recipe => "Its name sounds like a recipe, not a book, so no book site lists it.",
            BookNature.Short => $"Only {words:N0} words: likely a read-me, an article or a leaflet, not a book, so no book site lists it.",
            _ => null
        };
}
