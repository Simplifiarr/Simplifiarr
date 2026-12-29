using System.Text.RegularExpressions;

namespace Simplifiarr.Core.Services;

/// <summary>Putting an artist's name right: what to offer, and where in a tag it goes.</summary>
public static partial class ArtistNames
{
    /// <summary>
    /// Names the artist could have instead, for one click: the artists in a
    /// joined credit ("One &amp; Two"), one already in the library with much
    /// the same name, and the names pictures were found under. Five at most.
    /// </summary>
    public static IReadOnlyList<FieldSuggestion> Suggest(string name, IEnumerable<string> foundAs, IEnumerable<string> library)
    {
        var suggestions = new List<FieldSuggestion>();
        var known = library.Where(other => !string.Equals(other, name, StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).ToList();

        void Add(string value, string from, double score, string? label = null)
        {
            if (value.Length > 0 && value != name.Trim() && suggestions.All(had => had.Value != value))
            {
                suggestions.Add(new FieldSuggestion(value, from, score) { Label = label });
            }
        }

        var parts = Joined().Split(name).Select(part => part.Trim()).Where(part => part.Length > 0).ToList();

        if (parts.Count > 1)
        {
            // The first one is who the album is usually filed under.
            var first = known.FirstOrDefault(other => CoverNames.Normalize(other) == CoverNames.Normalize(parts[0]));

            Add(first ?? parts[0], first is null ? "its first name" : "your library", first is null ? 0.6 : 0.8);
            Add(string.Join("; ", parts), "its names, kept apart", 0.5, $"{string.Join(" + ", parts)} (separate artists)");
        }

        foreach (var other in known.Where(other => CoverNames.Normalize(other) == CoverNames.Normalize(name)))
        {
            Add(other, "your library", 0.8);
        }

        foreach (var found in foundAs.Select(found => found.Trim()).Distinct(StringComparer.Ordinal))
        {
            Add(found, "a picture found online", CoverNames.Normalize(found) == CoverNames.Normalize(name) ? 0.7 : 0.4);
        }

        return suggestions.Take(5).ToList();
    }

    /// <summary>
    /// A tag with one artist renamed: the whole tag when it's only them, or
    /// just their part of a list ("One; Two"). Null when they aren't in it;
    /// "One feat. Two" is a credit of its own, so it's left.
    /// </summary>
    public static string? Replace(string? tag, string from, string to)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return null;
        }

        bool Is(string text) => string.Equals(text.Trim(), from.Trim(), StringComparison.OrdinalIgnoreCase);

        if (Is(tag))
        {
            return to;
        }

        var parts = tag.Split([';', '\0'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return parts.Any(Is)
            ? string.Join("; ", parts.SelectMany(part => Is(part) ? Split(to) : [part]).Distinct(StringComparer.OrdinalIgnoreCase))
            : null;
    }

    /// <summary>"One; Two" as its names.</summary>
    public static IReadOnlyList<string> Split(string names) =>
        names.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // Not "and": it's in too many bands' own names.
    [GeneratedRegex(@"\s+(?:&|\+|with|feat\.?|ft\.?|featuring|vs\.?)\s+|\s*[;,]\s*|\s+/\s+", RegexOptions.IgnoreCase)]
    private static partial Regex Joined();
}
