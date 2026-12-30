using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// Details typed in by hand: one box per field, a list one entry per line.
/// What differs from what the item has becomes a change, applied like any
/// other (with an undo), so a later check finds it by what was typed.
/// </summary>
public static class MetadataEdit
{
    /// <summary>Where a change typed in by hand says it's from.</summary>
    public const string ByHand = "typed in";

    /// <summary>What a field's box starts with: its value, or a list's entries one per line.</summary>
    public static string Text(MetadataField field, IReadOnlyList<string> values) =>
        field.IsArtwork
            ? string.Empty
            : string.Join("\n", field.IsList ? values : values.Take(1));

    /// <summary>
    /// A box's text as the field's values: a list split into lines, an id
    /// as "source:id" (an IMDb id or a page's address works too).
    /// </summary>
    public static List<string> Values(MetadataField field, string? text, string bareSource)
    {
        var trimmed = (text ?? string.Empty).Replace("\r", string.Empty).Trim();

        if (!field.IsList)
        {
            return trimmed.Length == 0 ? [] : [field.Key == MetadataFields.Plot ? trimmed : trimmed.ReplaceLineEndings(" ")];
        }

        var lines =
            trimmed.Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.Length > 0);

        if (field.Key == MetadataFields.Ids)
        {
            lines = lines.Select(line => Id(line, bareSource)).OfType<string>();
        }

        return lines.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The ids that can't be read, to say so instead of dropping them.</summary>
    public static List<string> UnreadIds(string? text, string bareSource) =>
        (text ?? string.Empty).Replace("\r", string.Empty).Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && Id(line, bareSource) is null)
            .ToList();

    /// <summary>
    /// The changes the typed boxes make: only fields whose text differs
    /// from what the item has. A picture's box takes a new picture's address.
    /// </summary>
    public static List<MetadataChange> Changes(
        MetadataItem item,
        IReadOnlyList<MetadataField> fields,
        IReadOnlyDictionary<string, string> typed,
        string bareSource)
    {
        var changes = new List<MetadataChange>();

        foreach (var field in fields)
        {
            if (!typed.TryGetValue(field.Key, out var text))
            {
                continue;
            }

            var now = item.Get(field.Key);

            if (field.IsArtwork)
            {
                var address = text.Trim();

                if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                {
                    changes.Add(new MetadataChange(field.Key, now, [address], ByHand));
                }

                continue;
            }

            // Untouched boxes aren't changes, even where the text reads them differently.
            if (text.Replace("\r", string.Empty).Trim() == Text(field, now).Trim())
            {
                continue;
            }

            var values = Values(field, text, bareSource);

            // "3x11" is written as S03E11, and what can't be read isn't a change.
            if (field.Key == MetadataFields.Number)
            {
                if (EpisodeNumbers.Parse(text) is not { } numbers)
                {
                    continue;
                }

                values = [EpisodeNumbers.Code(numbers.Season, numbers.Episode)];
            }

            // Ids are only ever added or replaced, so a box emptied of one isn't a change.
            if (field.Key == MetadataFields.Ids)
            {
                values = values.Where(id => !now.Contains(id, StringComparer.OrdinalIgnoreCase)).ToList();

                if (values.Count == 0)
                {
                    continue;
                }

                values = [.. now.Where(id => values.All(other => !SameSource(id, other))), .. values];
            }

            if (!values.SequenceEqual(now))
            {
                changes.Add(new MetadataChange(field.Key, now, values, ByHand));
            }
        }

        return changes;
    }

    private static string? Id(string line, string bareSource)
    {
        // "isbn:978...", "tmdb:603": already an id.
        if (System.Text.RegularExpressions.Regex.IsMatch(line, @"^[A-Za-z][A-Za-z0-9]*:[^/\s]+$"))
        {
            var parts = line.Split(MetadataFields.IdSeparator, 2);

            return MetadataIds.Make(parts[0].ToLowerInvariant(), parts[1].Trim());
        }

        return MetadataIds.Parse(line, bareSource) is { } id && !id.StartsWith("tvdbslug:", StringComparison.Ordinal) ? id : null;
    }

    private static bool SameSource(string one, string other) =>
        string.Equals(one.Split(MetadataFields.IdSeparator)[0], other.Split(MetadataFields.IdSeparator)[0], StringComparison.OrdinalIgnoreCase);
}
