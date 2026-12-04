using System.Globalization;
using System.Text.RegularExpressions;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// Decides what would change on one item: for each field the tab's rules
/// leave on, the first source (in the chosen order) that has a value, kept
/// only when the field is empty now - or, when the tab overwrites, when
/// the value is different.
/// </summary>
public static partial class MetadataPlanner
{
    /// <summary>
    /// The fields worth looking up for an item: on, not locked, and empty
    /// (or any of them, when the tab overwrites). None: nothing to ask.
    /// <paramref name="chosen"/>: it's being looked up by an id picked by
    /// hand, so what it has may be another title's: every field is.
    /// </summary>
    public static IReadOnlyList<MetadataField> Needed(
        MetadataItem item,
        MetadataKindRules rules,
        IReadOnlyList<MetadataField> fields,
        bool chosen = false)
    {
        if (item.LockedInServer)
        {
            return [];
        }

        return fields
            .Where(field => rules.IsOn(field.Key) && !item.LockedFields.Contains(field.Key))
            .Where(field => chosen || Blank(item, field.Key) || (rules.Overwrite && !field.IsArtwork) || field.Key == MetadataFields.Ids && MissingIds(item))
            .ToList();
    }

    public static MetadataReview Plan(
        MetadataItem item,
        MetadataKindRules rules,
        IReadOnlyList<MetadataField> fields,
        IReadOnlyList<string> sourceOrder,
        IReadOnlyList<MetadataFound> found)
    {
        // The first source (in order) that found it decides the match; with
        // several matchers (TVDB, TMDB), a later one can find what the first didn't.
        var matcher =
            sourceOrder
                .Select(name => found.FirstOrDefault(result => result.Source == name))
                .FirstOrDefault(result => result is not null && result.Match != MetadataMatch.None)
            ?? found.FirstOrDefault(result => result.Source == sourceOrder.FirstOrDefault());
        var changes = new List<MetadataChange>();
        var byHand = matcher?.Chosen == true;

        if (matcher is not null && matcher.Match != MetadataMatch.None)
        {
            foreach (var field in Needed(item, rules, fields, byHand))
            {
                var order =
                    rules.SourceOrder.TryGetValue(field.Key, out var chosen) && chosen.Count > 0
                        ? chosen.Concat(sourceOrder.Except(chosen)).ToList()
                        : sourceOrder;

                var now = item.Get(field.Key);

                var (source, value) =
                    order
                        .Select(name => found.FirstOrDefault(result => result.Source == name && result.Match != MetadataMatch.None))
                        .Where(result => result is not null)
                        .Select(result => (result!.Source, Value: Clean(result.Values.GetValueOrDefault(field.Key))))
                        .FirstOrDefault(pair => pair.Value.Count > 0);

                if (source is null)
                {
                    continue;
                }

                if (field.Key == MetadataFields.Ids && byHand)
                {
                    // The ids of the title picked, from every source that
                    // found it, in place of the old ones; others kept (Sonarr's...).
                    var picked = found.Where(result => result.Chosen).SelectMany(result => Clean(result.Values.GetValueOrDefault(field.Key))).ToList();
                    value = MergeIds([], picked, overwrite: false);
                    value.AddRange(Clean(now).Where(id => !value.Any(kept => SameSource(kept, id)) && !ReplacedSources.Contains(id.Split(MetadataFields.IdSeparator)[0])));
                }
                else if (field.Key == MetadataFields.Ids)
                {
                    value = MergeIds(now, value, rules.Overwrite);
                }
                else if (field.Key == MetadataFields.Studios && !byHand)
                {
                    // The server keeps networks and production companies in
                    // one list, and a source gives only some of them (TVDB
                    // just the network): add what's missing, never drop any.
                    value = Clean(now).Concat(value).DistinctBy(Normal).ToList();
                }

                if (!Same(field, now, value))
                {
                    changes.Add(new MetadataChange(field.Key, now, value, source));
                }
            }
        }

        return new MetadataReview
        {
            Item = item,
            Match = matcher?.Match ?? MetadataMatch.None,
            FoundAs = matcher?.FoundAs ?? string.Empty,
            Link = matcher?.Link ?? string.Empty,
            MatchSource = matcher?.Source ?? string.Empty,
            Changes = changes,
            Found = found
        };
    }

    public static bool IsBlank(IReadOnlyList<string>? values) =>
        values is null || values.All(string.IsNullOrWhiteSpace);

    /// <summary>
    /// The episode's file name says which episode it is (S01E11, 1x11,
    /// "Episode 11", " - 11"). One that doesn't, like a film called
    /// "Something 1.11" kept in the show's folder, may have been numbered
    /// wrongly by the server.
    /// </summary>
    public static bool FileNameHasEpisode(MetadataItem item)
    {
        var name = Path.GetFileNameWithoutExtension(item.Path);

        // A daily show's episode is named by its air date: that says which one it is.
        if (AirDateIn(name) is not null)
        {
            return true;
        }

        if (item.Season is not { } season || item.Episode is not { } episode)
        {
            return false;
        }

        var s = $"0*{season}";
        var e = $"0*{episode}";

        return Regex.IsMatch(name, $@"S{s}\s*E{e}(?!\d)", RegexOptions.IgnoreCase) ||
               Regex.IsMatch(name, $@"(?<!\d){s}x{e}(?!\d)", RegexOptions.IgnoreCase) ||
               Regex.IsMatch(name, $@"(?<![A-Za-z])E(p|pisode)?[\s.]*{e}(?!\d)", RegexOptions.IgnoreCase) ||
               Regex.IsMatch(name, $@"\s-\s*{e}(?=$|[\s\[\(_v])", RegexOptions.IgnoreCase);
    }

    /// <summary>The air date in a daily show's file name ("Show.2026.11.30", "Show 2026-11-30"), or null.</summary>
    public static DateOnly? AirDateIn(string name) =>
        Regex.Match(name, @"(?<!\d)((?:19|20)\d{2})[.\-_ ](0[1-9]|1[0-2])[.\-_ ](0[1-9]|[12]\d|3[01])(?!\d)") is { Success: true } match &&
        DateOnly.TryParseExact($"{match.Groups[1].Value}-{match.Groups[2].Value}-{match.Groups[3].Value}", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var aired)
            ? aired
            : null;

    /// <summary>
    /// Why the episode found may not be this one: when both air dates are
    /// known they're more than 3 days apart, otherwise the titles differ.
    /// Null when nothing says so.
    /// </summary>
    public static string? EpisodeDoubt(MetadataItem item, MetadataFound found)
    {
        var code = item.EpisodeCode;

        if (DateOnly.TryParse(item.Get(MetadataFields.Aired).FirstOrDefault(), CultureInfo.InvariantCulture, out var here) &&
            DateOnly.TryParse(found.Values.GetValueOrDefault(MetadataFields.Aired)?.FirstOrDefault(), CultureInfo.InvariantCulture, out var there))
        {
            return Math.Abs(here.DayNumber - there.DayNumber) > 3
                ? $"It aired {here:yyyy-MM-dd} by what it has now, but {found.Source}'s {code} aired {there:yyyy-MM-dd}: the numbering may differ."
                : null;
        }

        if (!HasPlaceholderTitle(item) &&
            item.Get(MetadataFields.Title).FirstOrDefault() is { Length: > 0 } title &&
            found.Values.GetValueOrDefault(MetadataFields.Title)?.FirstOrDefault() is { Length: > 0 } other)
        {
            var a = TmdbMovieSource.Normal(title);
            var b = TmdbMovieSource.Normal(other);

            if (a.Length > 0 && b.Length > 0 && !a.Contains(b, StringComparison.Ordinal) && !b.Contains(a, StringComparison.Ordinal))
            {
                return $"It's called \"{title}\" now, but {found.Source}'s {code} is \"{other}\": the numbering may differ.";
            }
        }

        return null;
    }

    private static bool Blank(MetadataItem item, string field) =>
        IsBlank(item.Get(field)) ||
        field == MetadataFields.Title && (HasPlaceholderTitle(item) || BookGuess.HasMessyTitle(item)) ||
        field == MetadataFields.Authors && item.Kind == MetadataKind.Books && BookGuess.RealAuthors(item).Count == 0;

    /// <summary>
    /// An episode the server named after its file ("Show.S01E02.1080p") or
    /// just "Episode 2": as good as no title, so filling blanks fixes it.
    /// </summary>
    public static bool HasPlaceholderTitle(MetadataItem item)
    {
        if (item.Level != MetadataLevel.Episode || item.Get(MetadataFields.Title).FirstOrDefault() is not { Length: > 0 } title)
        {
            return false;
        }

        return Normal(title) == Normal(Path.GetFileNameWithoutExtension(item.Path)) ||
               PlaceholderEpisode().IsMatch(title) ||
               EpisodeCode().IsMatch(title);
    }

    /// <summary>
    /// The same value, ignoring case, spacing and (for lists) order. A
    /// rating counts as the same to one decimal place.
    /// </summary>
    public static bool Same(MetadataField field, IReadOnlyList<string> now, IReadOnlyList<string> proposed)
    {
        if (field.Key == MetadataFields.Rating)
        {
            return Rounded(now) == Rounded(proposed);
        }

        if (field.Key == MetadataFields.Cast)
        {
            return SameCast(now, proposed);
        }

        var a = Clean(now).Select(Normal);
        var b = Clean(proposed).Select(Normal);

        return field.IsList
            ? a.Order(StringComparer.Ordinal).SequenceEqual(b.Order(StringComparer.Ordinal))
            : a.SequenceEqual(b);
    }

    /// <summary>
    /// The same people, in any order. Spaces around the "|" don't count, and
    /// a person found without a part matches them with any part: Jellyfin
    /// keeps the part it has, so saving them without one changes nothing.
    /// </summary>
    private static bool SameCast(IReadOnlyList<string> now, IReadOnlyList<string> proposed)
    {
        static (string Name, string Role) Split(string value)
        {
            var parts = value.Split(MetadataFields.CastSeparator, 2);

            return (Normal(parts[0]), parts.Length == 2 ? Normal(parts[1]) : string.Empty);
        }

        var have = Clean(now).Select(Split).ToList();
        var found = Clean(proposed).Select(Split).ToList();

        if (have.Count != found.Count)
        {
            return false;
        }

        foreach (var person in found)
        {
            var index = have.FindIndex(entry => entry.Name == person.Name && (person.Role.Length == 0 || entry.Role == person.Role));

            if (index < 0)
            {
                return false;
            }

            have.RemoveAt(index);
        }

        return true;
    }

    /// <summary>
    /// The ids worth having: a film's TMDB and IMDb, a show's TVDB and TMDB.
    /// An episode isn't looked up for ids alone.
    /// </summary>
    private static bool MissingIds(MetadataItem item) =>
        item.Kind == MetadataKind.Books
            ? Missing(item, "isbn")
            : item.Level switch
        {
            MetadataLevel.Episode => false,
            MetadataLevel.Series => Missing(item, "tvdb") || Missing(item, "tmdb"),
            _ => Missing(item, "tmdb") || Missing(item, "imdb")
        };

    private static bool Missing(MetadataItem item, string source) =>
        MetadataIds.Get(item.Get(MetadataFields.Ids), source).Length == 0;

    /// <summary>The ids it has, plus any it was missing; replaced too when the tab overwrites.</summary>
    private static List<string> MergeIds(IReadOnlyList<string> now, IReadOnlyList<string> found, bool overwrite)
    {
        var merged = Clean(now).ToList();

        foreach (var id in found)
        {
            var source = id.Split(MetadataFields.IdSeparator)[0];
            var existing = merged.FindIndex(entry => entry.StartsWith(source + MetadataFields.IdSeparator, StringComparison.OrdinalIgnoreCase));

            if (existing < 0)
            {
                merged.Add(id);
            }
            else if (overwrite)
            {
                merged[existing] = id;
            }
        }

        return merged;
    }

    private static readonly HashSet<string> ReplacedSources = new(StringComparer.OrdinalIgnoreCase) { "tvdb", "tmdb", "imdb", "tvrage", "tvmaze", "anidb" };

    private static bool SameSource(string a, string b) =>
        string.Equals(a.Split(MetadataFields.IdSeparator)[0], b.Split(MetadataFields.IdSeparator)[0], StringComparison.OrdinalIgnoreCase);

    private static List<string> Clean(IReadOnlyList<string>? values) =>
        values?.Select(value => value?.Trim() ?? string.Empty).Where(value => value.Length > 0).ToList() ?? [];

    /// <summary>
    /// A value as it's compared: case, spacing, curly quotes, long dashes and
    /// invisible characters don't count.
    /// </summary>
    public static string Normal(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);

        foreach (var character in value)
        {
            switch (character)
            {
                case '‘' or '’' or '‛' or '′' or '`' or '´':
                    builder.Append('\'');
                    break;
                case '“' or '”' or '‟' or '″':
                    builder.Append('"');
                    break;
                case '‐' or '‑' or '‒' or '–' or '—' or '−':
                    builder.Append('-');
                    break;
                case '…':
                    builder.Append("...");
                    break;
                case ' ' or ' ' or ' ':
                    builder.Append(' ');
                    break;
                case '​' or '‌' or '‍' or '﻿':
                    break;
                default:
                    builder.Append(character);
                    break;
            }
        }

        return Spaces().Replace(builder.ToString(), " ").Trim().ToLowerInvariant();
    }

    private static string Rounded(IReadOnlyList<string> values) =>
        values.FirstOrDefault() is { } text &&
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? Math.Round(number, 1).ToString("0.0", CultureInfo.InvariantCulture)
            : string.Empty;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^\s*(episode|ep\.?)\s*\d+\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaceholderEpisode();

    [GeneratedRegex(@"\bS\d{1,2}\s*E\d{1,3}\b", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeCode();
}
