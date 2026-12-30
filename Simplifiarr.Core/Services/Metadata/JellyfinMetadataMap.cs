using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// Between Jellyfin's items and the fixer's fields: reading what an item
/// has now, and changing those fields on the item Jellyfin sends back.
/// </summary>
public static class JellyfinMetadataMap
{
    /// <summary>A value meaning "it has one", for pictures.</summary>
    public const string Has = "yes";

    /// <summary>Jellyfin's names for the fields it can lock, as the fixer's fields.</summary>
    private static readonly Dictionary<string, string[]> LockNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Name"] = [MetadataFields.Title],
        ["OriginalTitle"] = [MetadataFields.OriginalTitle],
        ["SortName"] = [MetadataFields.SortTitle],
        ["Overview"] = [MetadataFields.Plot, MetadataFields.Tagline],
        ["Genres"] = [MetadataFields.Genres],
        ["Studios"] = [MetadataFields.Studios],
        ["OfficialRating"] = [MetadataFields.ContentRating],
        ["Cast"] = [MetadataFields.Cast, MetadataFields.Directors, MetadataFields.Writers],
        ["ProductionYear"] = [MetadataFields.Year, MetadataFields.Aired],
        ["CommunityRating"] = [MetadataFields.Rating]
    };

    private static readonly Dictionary<string, string> PersonTypes = new()
    {
        [MetadataFields.Directors] = "Director",
        [MetadataFields.Writers] = "Writer",
        [MetadataFields.Cast] = "Actor"
    };

    public static MetadataItem FromJellyfin(JsonElement item, MetadataKind kind)
    {
        var current = new Dictionary<string, List<string>>();

        void Set(string field, IEnumerable<string> values)
        {
            var kept = values.Where(value => !string.IsNullOrWhiteSpace(value)).ToList();

            if (kept.Count > 0)
            {
                current[field] = kept;
            }
        }

        var year = Number(item, "ProductionYear") is { } number ? (int?)number : null;
        var itemType = Text(item, "Type");

        var level =
            kind != MetadataKind.Tv ? MetadataLevel.Item
            : itemType == "Episode" ? MetadataLevel.Episode
            : MetadataLevel.Series;

        Set(MetadataFields.Title, [Text(item, "Name")]);
        Set(MetadataFields.SortTitle, [Text(item, "ForcedSortName")]);
        Set(MetadataFields.OriginalTitle, [Text(item, "OriginalTitle")]);
        Set(MetadataFields.Year, year is null ? [] : [year.Value.ToString(CultureInfo.InvariantCulture)]);
        Set(MetadataFields.Plot, [Text(item, "Overview")]);
        Set(MetadataFields.Tagline, Strings(item, "Taglines").Take(1));
        Set(MetadataFields.Genres, Strings(item, "Genres"));
        Set(MetadataFields.Studios, Objects(item, "Studios").Select(studio => Text(studio, "Name")));
        Set(MetadataFields.ContentRating, [Text(item, "OfficialRating")]);
        Set(MetadataFields.Rating, Number(item, "CommunityRating") is { } rating ? [rating.ToString("0.0", CultureInfo.InvariantCulture)] : []);
        Set(MetadataFields.Aired, [DateOnlyText(Text(item, "PremiereDate"))]);

        if (level == MetadataLevel.Episode && Number(item, "ParentIndexNumber") is { } inSeason && Number(item, "IndexNumber") is { } numbered)
        {
            Set(MetadataFields.Number, [EpisodeNumbers.Code((int)inSeason, (int)numbered)]);
        }

        var people = Objects(item, "People").ToList();

        foreach (var (field, type) in PersonTypes)
        {
            Set(
                field,
                people
                    .Where(person => Text(person, "Type") == type)
                    .Select(person => field == MetadataFields.Cast && Text(person, "Role") is { Length: > 0 } role
                        ? $"{Text(person, "Name")}{MetadataFields.CastSeparator}{role}"
                        : Text(person, "Name")));
        }

        if (item.TryGetProperty("ProviderIds", out var ids) && ids.ValueKind == JsonValueKind.Object)
        {
            Set(
                MetadataFields.Ids,
                ids.EnumerateObject()
                    .Where(id => id.Value.ValueKind == JsonValueKind.String && id.Value.GetString() is { Length: > 0 })
                    .Select(id => MetadataIds.Make(id.Name.ToLowerInvariant(), id.Value.GetString()!)));
        }

        // An episode's main picture is a still from it, not a poster.
        if (item.TryGetProperty("ImageTags", out var tags) &&
            tags.ValueKind == JsonValueKind.Object &&
            tags.TryGetProperty("Primary", out _))
        {
            current[level == MetadataLevel.Episode ? MetadataFields.Thumb : MetadataFields.Poster] = [Has];
        }

        if (item.TryGetProperty("BackdropImageTags", out var backdrops) &&
            backdrops.ValueKind == JsonValueKind.Array &&
            backdrops.GetArrayLength() > 0)
        {
            current[MetadataFields.Backdrop] = [Has];
        }

        var locked =
            Strings(item, "LockedFields")
                .SelectMany(name => LockNames.GetValueOrDefault(name) ?? [])
                .ToHashSet();

        return new MetadataItem
        {
            Id = Text(item, "Id"),
            Kind = kind,
            Name = Text(item, "Name"),
            Year = year,
            Path = Text(item, "Path"),
            Level = level,
            SeriesId = Text(item, "SeriesId"),
            SeriesName = Text(item, "SeriesName"),
            Season = Number(item, "ParentIndexNumber") is { } season ? (int)season : null,
            Episode = Number(item, "IndexNumber") is { } episode ? (int)episode : null,
            EpisodeEnd = Number(item, "IndexNumberEnd") is { } end ? (int)end : null,
            DisplayOrder = Text(item, "DisplayOrder"),
            Current = current,
            LockedInServer = item.TryGetProperty("LockData", out var lockData) && lockData.ValueKind == JsonValueKind.True,
            LockedFields = locked
        };
    }

    /// <summary>
    /// The item Jellyfin sent, with these fields changed and everything
    /// else as it was. Pictures aren't part of it: they're uploaded apart.
    /// </summary>
    public static string Apply(string itemJson, IEnumerable<MetadataChange> changes)
    {
        var item = JsonNode.Parse(itemJson)!.AsObject();

        foreach (var change in changes)
        {
            var first = change.New.FirstOrDefault() ?? string.Empty;

            switch (change.Field)
            {
                case MetadataFields.Title:
                    item["Name"] = first;
                    break;
                case MetadataFields.SortTitle:
                    item["ForcedSortName"] = first;
                    break;
                case MetadataFields.OriginalTitle:
                    item["OriginalTitle"] = first;
                    break;
                case MetadataFields.Year when int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var year):
                    item["ProductionYear"] = year;
                    break;
                case MetadataFields.Plot:
                    item["Overview"] = first;
                    break;
                case MetadataFields.Aired when DateTime.TryParseExact(first, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var aired):
                    item["PremiereDate"] = aired.ToString("yyyy-MM-dd'T'00:00:00.0000000'Z'", CultureInfo.InvariantCulture);
                    item["ProductionYear"] = aired.Year;
                    break;
                case MetadataFields.Number when EpisodeNumbers.Parse(first) is { } numbers:
                    item["ParentIndexNumber"] = numbers.Season;
                    item["IndexNumber"] = numbers.Episode;
                    break;
                case MetadataFields.Tagline:
                    item["Taglines"] = new JsonArray(JsonValue.Create(first));
                    break;
                case MetadataFields.Genres:
                    item["Genres"] = new JsonArray(change.New.Select(genre => (JsonNode?)JsonValue.Create(genre)).ToArray());
                    break;
                case MetadataFields.Studios:
                    item["Studios"] = new JsonArray(change.New.Select(studio => (JsonNode?)new JsonObject { ["Name"] = studio }).ToArray());
                    break;
                case MetadataFields.ContentRating:
                    item["OfficialRating"] = first;
                    break;
                case MetadataFields.Rating when double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var rating):
                    item["CommunityRating"] = rating;
                    break;
                case MetadataFields.Directors or MetadataFields.Writers or MetadataFields.Cast:
                    SetPeople(item, PersonTypes[change.Field], change.New);
                    break;
                case MetadataFields.Ids:
                    var ids = item["ProviderIds"] as JsonObject ?? new JsonObject();

                    foreach (var id in change.New)
                    {
                        var parts = id.Split(MetadataFields.IdSeparator, 2);

                        if (parts.Length == 2)
                        {
                            // Jellyfin's names: "Tmdb", "Imdb".
                            var name = ids.Select(pair => pair.Key).FirstOrDefault(key => key.Equals(parts[0], StringComparison.OrdinalIgnoreCase))
                                       ?? char.ToUpperInvariant(parts[0][0]) + parts[0][1..];

                            ids[name] = parts[1];
                        }
                    }

                    item["ProviderIds"] = ids;
                    break;
            }
        }

        return item.ToJsonString();
    }

    /// <summary>Replaces the people of one type (actors, directors...) and keeps the rest.</summary>
    private static void SetPeople(JsonObject item, string type, IReadOnlyList<string> names)
    {
        var people = item["People"] as JsonArray ?? new JsonArray();

        var kept =
            people
                .Where(person => person is JsonObject entry && entry["Type"]?.GetValue<string>() != type)
                .Select(person => person!.DeepClone())
                .ToList();

        // A person already there keeps their id and picture.
        var existing =
            people
                .OfType<JsonObject>()
                .Where(entry => entry["Type"]?.GetValue<string>() == type)
                .GroupBy(entry => entry["Name"]?.GetValue<string>() ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var value in names)
        {
            var parts = value.Split(MetadataFields.CastSeparator, 2);
            var name = parts[0].Trim();

            var person =
                existing.TryGetValue(name, out var found)
                    ? found.DeepClone().AsObject()
                    : new JsonObject { ["Name"] = name, ["Type"] = type };

            if (parts.Length == 2)
            {
                person["Role"] = parts[1].Trim();
            }

            kept.Add(person);
        }

        item["People"] = new JsonArray(kept.ToArray());
    }

    /// <summary>"2019-04-02T00:00:00.0000000Z" -> "2019-04-02".</summary>
    private static string DateOnlyText(string date) =>
        date.Length >= 10 && DateTime.TryParseExact(date[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            ? date[..10]
            : string.Empty;

    private static IEnumerable<string> Strings(JsonElement element, string property) =>
        element.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString() ?? string.Empty).ToList()
            : [];

    private static IEnumerable<JsonElement> Objects(JsonElement element, string property) =>
        element.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.Object).ToList()
            : [];

    private static double? Number(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : null;

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
