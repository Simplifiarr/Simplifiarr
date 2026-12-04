using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// What a book's messy details most likely mean, for looking it up: an
/// author that's only a placeholder ("Unknown", the store it came from),
/// and a title that's really a file name ("Quiet Harbour - Ada Moss",
/// "QuietPier_Tide").
/// </summary>
public static partial class BookGuess
{
    private static readonly HashSet<string> Placeholders =
        new(["unknown", "unknownauthor", "humblebundle", "various", "variousauthors", "anonymous", "calibre", "author", "none"], StringComparer.Ordinal);

    /// <summary>An author that names nobody: "Unknown", or the bundle the book came in.</summary>
    public static bool IsPlaceholderAuthor(string author) => Placeholders.Contains(MusicAnalyzer.Key(author)) || author.Contains('@');

    /// <summary>The authors that name somebody.</summary>
    public static List<string> RealAuthors(MetadataItem item) =>
        item.Get(MetadataFields.Authors).Where(author => !IsPlaceholderAuthor(author)).ToList();

    /// <summary>
    /// The title and authors it most likely has; null when its details look
    /// fine as they are. Authors may be surnames only ("Tide").
    /// </summary>
    public static (string Title, List<string> Authors)? Guess(MetadataItem item)
    {
        var own = item.Get(MetadataFields.Title).FirstOrDefault()?.Trim() ?? string.Empty;

        // Calibre writes a colon in a file name as "_": "Harbour Tales 1_ The Way".
        var title = own.Replace("_ ", ": ");
        var authors = RealAuthors(item);
        var placeholder = authors.Count < item.Get(MetadataFields.Authors).Count;

        if (title.Length == 0)
        {
            return null;
        }

        // "Title (Author Name)", with no real author: the name in brackets is it.
        if (authors.Count == 0 && TrailingName().Match(title) is { Success: true } bracketed && LooksLikePerson(bracketed.Groups[2].Value))
        {
            return (bracketed.Groups[1].Value.Trim(), [bracketed.Groups[2].Value.Trim()]);
        }

        // "Title - Author": the side that's one of its authors, or (with no
        // real author) the side that reads as a person's name.
        if (title.Split(" - ", 2, StringSplitOptions.TrimEntries) is [{ Length: > 0 } first, { Length: > 0 } second])
        {
            if (authors.Count > 0)
            {
                if (authors.Any(author => BookSource.SamePerson(author, second)))
                {
                    return (first, authors);
                }

                if (authors.Any(author => BookSource.SamePerson(author, first)))
                {
                    return (second, authors);
                }
            }
            else
            {
                if (LooksLikePerson(second) && !LooksLikePerson(first))
                {
                    return (first, [second]);
                }

                if (LooksLikePerson(first) && !LooksLikePerson(second))
                {
                    return (second, [first]);
                }

                if (LooksLikePerson(second))
                {
                    return (first, [second]);
                }
            }
        }

        // A file name: "QuietPier_Tide", "Lantern101_MossGrey".
        // With a real author already, it's all title: "The_Lighthouse".
        if (!title.Contains(' ') && title.Contains('_') && authors.Count > 0)
        {
            return (Spaced(title), authors);
        }

        if (!title.Contains(' ') && title.LastIndexOf('_') is > 0 and var underscore && underscore < title.Length - 1)
        {
            var named = Spaced(title[..underscore]);
            var surnames = Spaced(title[(underscore + 1)..]).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(part => part.Any(char.IsLetter)).ToList();

            return (named, authors.Count > 0 ? authors : surnames);
        }

        // Whole words run together: "QuietPier" (not "iPhone" or "McCoy").
        if (RunTogether().IsMatch(title))
        {
            return (Spaced(title), authors);
        }

        return placeholder || title != own ? (title, authors) : null;
    }

    /// <summary>The title is really a file name, or holds its author: as good as none.</summary>
    public static bool HasMessyTitle(MetadataItem item) =>
        item.Kind == MetadataKind.Books &&
        Guess(item) is { } guess &&
        !string.Equals(guess.Title, item.Get(MetadataFields.Title).FirstOrDefault()?.Trim(), StringComparison.Ordinal);

    /// <summary>The book as it's looked up: its likely title and authors in place of messy ones.</summary>
    public static MetadataItem ForLookup(MetadataItem item)
    {
        if (item.Kind != MetadataKind.Books || Guess(item) is not { } guess)
        {
            return item;
        }

        var current = item.Current.ToDictionary(entry => entry.Key, entry => entry.Value);
        current[MetadataFields.Title] = [guess.Title];

        if (guess.Authors.Count > 0)
        {
            current[MetadataFields.Authors] = guess.Authors;
        }
        else
        {
            current.Remove(MetadataFields.Authors);
        }

        return new MetadataItem
        {
            Id = item.Id,
            Kind = item.Kind,
            Level = item.Level,
            Name = item.Name,
            Year = item.Year,
            Path = item.Path,
            Current = current
        };
    }

    /// <summary>"QuietPier" as "Quiet Pier", "Lantern101" as "Lantern 101", underscores as spaces.</summary>
    public static string Spaced(string text) =>
        Regex.Replace(CamelBreak().Replace(text.Replace('_', ' '), " "), @"\s+", " ").Trim();

    [GeneratedRegex(@"^(.+?)\s*\(([^()]+)\)\s*$")]
    private static partial Regex TrailingName();

    [GeneratedRegex(@"^\p{Lu}\p{Ll}{2,}(?:\p{Lu}\p{Ll}{2,})+\d*$")]
    private static partial Regex RunTogether();

    // Between a lower-case letter and a capital, and between letters and digits.
    [GeneratedRegex(@"(?<=\p{Ll})(?=\p{Lu})|(?<=\p{L})(?=\d)|(?<=\d)(?=\p{L})")]
    private static partial Regex CamelBreak();

    /// <summary>"Ada Moss", "J. R. Tide", "Tide, Low": two to four capitalised words, no digits.</summary>
    public static bool LooksLikePerson(string text)
    {
        var words = text.Replace(",", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return words.Length is >= 2 and <= 4 &&
               words.All(word => char.IsUpper(word[0]) && word.All(character => char.IsLetter(character) || character is '.' or '\'' or '-'));
    }
}
