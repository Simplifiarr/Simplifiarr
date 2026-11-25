using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Turning a title as Jellyfin has it into something a cover site can
/// search for, and judging whether what comes back is the same title.
/// </summary>
public static partial class CoverNames
{
    private static readonly HashSet<string> Small =
        new(StringComparer.Ordinal) { "the", "a", "an", "and", "of" };

    /// <summary>
    /// An album name without what only describes this copy:
    /// "(Single)", "(Disc 2)", "[CD 1]"...
    /// </summary>
    public static string AlbumForSearch(string name)
    {
        var text = name.Trim();

        while (EditionTag().Match(text) is { Success: true } tag)
        {
            text = text[..tag.Index].TrimEnd();
        }

        return text.Length > 0 ? text : name.Trim();
    }

    /// <summary>
    /// A book's name without the series prefix ("[Series] - 01 - "), ids in
    /// brackets and numbers in brackets; and the author when it is only
    /// written at the end in brackets.
    /// </summary>
    public static (string Title, string Author) BookForSearch(string name)
    {
        var text = SeriesPrefix().Replace(name.Trim(), string.Empty);

        text = BracketedId().Replace(text, " ");
        text = NumberInBrackets().Replace(text, " ");

        var author = string.Empty;

        if (TrailingBrackets().Match(text) is { Success: true } end &&
            LooksLikeName(end.Groups[1].Value))
        {
            author = end.Groups[1].Value.Trim();
            text = text[..end.Index];
        }

        return (Spaces().Replace(text, " ").Trim(' ', '-', '_'), author);
    }

    /// <summary>An album name as a store lists it, without " - Single" or " - EP" on the end.</summary>
    public static string StoreTitle(string name) =>
        StoreTag().Replace(name.Trim(), string.Empty);

    /// <summary>An audiobook title without "(Unabridged)" and the like.</summary>
    public static string AudiobookForSearch(string name) =>
        Spaces().Replace(AudioTag().Replace(name, " "), " ").Trim(' ', ':', '-');

    /// <summary>
    /// An author or artist that is fine to send to a cover site: not an
    /// email address (some ebooks carry their owner's), not "Unknown" or
    /// "Various Artists".
    /// </summary>
    public static string UsableCreator(string? creator)
    {
        var text = creator?.Trim() ?? string.Empty;

        if (text.Contains('@') ||
            text.Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("unknown artist", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("various artists", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("various", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return text;
    }

    /// <summary>Search text with anything that looks like an email address taken out.</summary>
    public static string Safe(string text) =>
        Spaces().Replace(string.Join(' ', text.Split(' ').Where(word => !word.Contains('@'))), " ").Trim();

    /// <summary>
    /// The Audible id written in brackets in a folder or file name
    /// ("Title [B00D8ELVTO]", or a 10-digit one like "[0525633723]").
    /// </summary>
    public static string AsinIn(string path)
    {
        foreach (var part in path.Replace('/', '\\').Split('\\').Reverse())
        {
            if (AsinInBrackets().Match(part) is { Success: true } match)
            {
                return match.Groups[1].Value.ToUpperInvariant();
            }
        }

        return string.Empty;
    }

    /// <summary>An ISBN written in brackets in a name, when its check digit is right.</summary>
    public static string IsbnIn(string text)
    {
        foreach (Match match in IsbnInBrackets().Matches(text))
        {
            if (IsIsbn(match.Groups[1].Value))
            {
                return match.Groups[1].Value.ToUpperInvariant();
            }
        }

        return string.Empty;
    }

    public static bool IsIsbn(string text)
    {
        var digits = text.Replace("-", string.Empty).ToUpperInvariant();

        if (digits.Length == 10 && digits[..9].All(char.IsAsciiDigit) && (char.IsAsciiDigit(digits[9]) || digits[9] == 'X'))
        {
            var sum = 0;

            for (var index = 0; index < 10; index++)
            {
                sum += (10 - index) * (digits[index] == 'X' ? 10 : digits[index] - '0');
            }

            return sum % 11 == 0;
        }

        if (digits.Length == 13 && digits.All(char.IsAsciiDigit))
        {
            var sum = 0;

            for (var index = 0; index < 13; index++)
            {
                sum += (index % 2 == 0 ? 1 : 3) * (digits[index] - '0');
            }

            return sum % 10 == 0;
        }

        return false;
    }

    /// <summary>
    /// How well a found title matches ours, 0 to 1: how many of our words
    /// it has, less a little for each word it has that ours doesn't (a
    /// subtitle costs only a little). Plain numbers count half.
    /// </summary>
    public static double TitleScore(string ours, string theirs)
    {
        var mine = Words(ours);
        var found = Words(theirs);

        if (mine.Count == 0 || found.Count == 0)
        {
            return 0;
        }

        double Weight(string word) => word.All(char.IsAsciiDigit) ? 0.5 : 1;

        var total = mine.Sum(Weight);
        var shared = mine.Where(found.Contains).Sum(Weight);
        var extra = found.Count(word => !mine.Contains(word));

        return Math.Max(0, shared / total - 0.25 * extra / found.Count);
    }

    /// <summary>
    /// True when the found author or artist has our one's last name, false
    /// when it doesn't, null when we don't know ours.
    /// </summary>
    public static bool? SameCreator(string ours, IEnumerable<string> theirs)
    {
        var mine = Words(ours);

        if (mine.Count == 0)
        {
            return null;
        }

        var last = Normalize(ours).Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(word => !Small.Contains(word));

        if (last is null)
        {
            return null;
        }

        return theirs.Any(name => Words(name).Contains(last));
    }

    /// <summary>
    /// Close, or unsure; null when it is too far off to show. A name alone,
    /// with no author or artist to compare, is never more than unsure:
    /// plenty of albums and books share one.
    /// </summary>
    public static CoverMatch? Judge(double titleScore, bool? sameCreator)
    {
        if (titleScore >= 0.8 && sameCreator == true)
        {
            return CoverMatch.Close;
        }

        if (titleScore >= 0.5)
        {
            return CoverMatch.Unsure;
        }

        return null;
    }

    public static string Normalize(string text)
    {
        var decomposed = text.Replace("&", " and ").Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);

        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            builder.Append(char.IsLetterOrDigit(character) ? char.ToLowerInvariant(character) : character == '\'' ? '\0' : ' ');
        }

        return Spaces().Replace(builder.ToString().Replace("\0", string.Empty), " ").Trim();
    }

    private static HashSet<string> Words(string text) =>
        Normalize(text)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(word => !Small.Contains(word))
            .ToHashSet(StringComparer.Ordinal);

    private static bool LooksLikeName(string text)
    {
        var words = text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return words.Length is >= 2 and <= 4 &&
               words.All(word => word.Length > 0 && char.IsUpper(word[0]) && word.All(character => char.IsLetter(character) || character is '.' or '-' or '\'')) &&
               !text.Contains("Edition", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"\s*[\(\[]\s*(single(\s+cd)?|ep|cd\s*\d+|dis[ck]\s*\d+(\s+of\s+\d+)?)\s*[\)\]]\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex EditionTag();

    [GeneratedRegex(@"\s+-\s+(single|ep)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex StoreTag();

    [GeneratedRegex(@"^\[[^\]]*\]\s*-\s*\d+(\.\d+)?\s*-\s*")]
    private static partial Regex SeriesPrefix();

    [GeneratedRegex(@"\[[^\]]*\]")]
    private static partial Regex BracketedId();

    [GeneratedRegex(@"\(\s*\d+\s*\)")]
    private static partial Regex NumberInBrackets();

    [GeneratedRegex(@"\s*\(([^()]+)\)\s*$")]
    private static partial Regex TrailingBrackets();

    [GeneratedRegex(@"\s*[\(\[]\s*(unabridged|abridged|dramati[sz]ed)\s*[\)\]]|:\s*an audible original\b", RegexOptions.IgnoreCase)]
    private static partial Regex AudioTag();

    [GeneratedRegex(@"\[\s*(B0[0-9A-Z]{8}|\d{9}[\dX])\s*\]", RegexOptions.IgnoreCase)]
    private static partial Regex AsinInBrackets();

    [GeneratedRegex(@"\[\s*(\d{9}[\dX]|\d{13})\s*\]", RegexOptions.IgnoreCase)]
    private static partial Regex IsbnInBrackets();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
