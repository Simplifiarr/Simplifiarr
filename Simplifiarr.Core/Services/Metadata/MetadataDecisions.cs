using System.Security.Cryptography;
using System.Text;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>What was decided about something the fixer offered.</summary>
public enum MetadataDecisionKind
{
    /// <summary>A change was applied. Offered again, it didn't stick.</summary>
    Applied,

    /// <summary>A change was left unticked when the rest was applied.</summary>
    Declined,

    /// <summary>A change was applied, but the next check found it the same as before.</summary>
    DidntStick,

    /// <summary>Edited by hand, and still not found (or still needing a look).</summary>
    Edited,

    /// <summary>The field was typed in by hand: no other value is offered while it has that one.</summary>
    Typed
}

/// <summary>
/// One decision: a change (its field, what it was and what it would be), or
/// a whole item that wasn't found. Its key holds the values, so the same
/// offer is recognised; once the files change, the values do, and it's
/// offered again.
/// </summary>
public sealed class MetadataDecision
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public MetadataKind Kind { get; set; }

    public string ItemId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>The field; empty for a whole item.</summary>
    public string Field { get; set; } = string.Empty;

    public string Key { get; set; } = string.Empty;

    public MetadataDecisionKind What { get; set; }

    public DateTime WhenUtc { get; set; } = DateTime.UtcNow;

    /// <summary>What it would have been, to show; for a whole item, why it was listed.</summary>
    public string Summary { get; set; } = string.Empty;
}

/// <summary>
/// The decisions made in the Metadata Fixer, kept on disk, so a check never
/// asks about the same thing twice.
/// </summary>
public sealed class MetadataDecisions
{
    private const int Kept = 5000;

    private readonly string _file;
    private readonly object _sync = new();
    private List<MetadataDecision>? _all;

    public MetadataDecisions(string folder) =>
        _file = Path.Combine(folder, "metadata-decisions.json");

    /// <summary>A change's key: the item, its field, and both values, however they're spaced or cased.</summary>
    public static string ChangeKey(string itemId, MetadataChange change) =>
        Hash($"{itemId}\n{change.Field}\n{Values(change.Now)}\n{Values(change.New)}");

    /// <summary>
    /// A whole item's key, when nothing (or nothing safe) was found: the item
    /// and what's in it now, so editing it asks again.
    /// </summary>
    public static string ItemKey(MetadataReview review) =>
        Hash($"{review.Item.Id}\n{review.Match}\n" + string.Join("\n", review.Item.Current.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={Values(pair.Value)}")));

    public IReadOnlyList<MetadataDecision> For(MetadataKind kind)
    {
        lock (_sync)
        {
            return Load().Where(decision => decision.Kind == kind).OrderByDescending(decision => decision.WhenUtc).ToList();
        }
    }

    public void Record(MetadataKind kind, MetadataItem item, MetadataChange change, MetadataDecisionKind what) =>
        Save(kind, item, change.Field, ChangeKey(item.Id, change), what,
            string.Join(", ", change.New.Take(3).Select(value => value.Replace(MetadataFields.CastSeparator.ToString(), " as "))) + (change.New.Count > 3 ? $" and {change.New.Count - 3} more" : string.Empty));

    /// <summary>
    /// A field typed in by hand: while it still has that value, a check
    /// doesn't offer another one for it.
    /// </summary>
    public void RecordTyped(MetadataKind kind, string itemId, string name, string field, IReadOnlyList<string> value) =>
        Save(kind, new MetadataItem { Id = itemId, Kind = kind, Name = name, Path = itemId }, field, TypedKey(itemId, field, value), MetadataDecisionKind.Typed, string.Join("; ", value));

    /// <summary>Whether this value of a field was typed in by hand.</summary>
    public bool IsTyped(MetadataKind kind, string itemId, string field, IReadOnlyList<string> value)
    {
        lock (_sync)
        {
            var key = TypedKey(itemId, field, value);

            return Load().Any(decision => decision.Kind == kind && decision.What == MetadataDecisionKind.Typed && decision.Key == key);
        }
    }

    private static string TypedKey(string itemId, string field, IEnumerable<string> value) =>
        Hash($"typed\n{Path.TrimEndingDirectorySeparator(itemId).ToLowerInvariant()}\n{field}\n{Values(value)}");

    public void RecordItem(MetadataKind kind, MetadataReview review, MetadataDecisionKind what) =>
        Save(kind, review.Item, string.Empty, ItemKey(review), what, review.Problem ?? (review.Match == MetadataMatch.None ? "Not found" : string.Empty));

    public bool Forget(string id)
    {
        lock (_sync)
        {
            var removed = Load().RemoveAll(decision => decision.Id == id) > 0;

            if (removed)
            {
                JsonFileStore.Save(_file, _all!, indented: true);
            }

            return removed;
        }
    }

    /// <summary>Forgets every decision about a kind. Returns how many there were.</summary>
    public int ForgetAll(MetadataKind kind)
    {
        lock (_sync)
        {
            var removed = Load().RemoveAll(decision => decision.Kind == kind);

            if (removed > 0)
            {
                JsonFileStore.Save(_file, _all!, indented: true);
            }

            return removed;
        }
    }

    /// <summary>
    /// What's left to offer of a review: changes decided about are dropped,
    /// and a whole item decided about is dropped altogether (null). A
    /// change applied before and offered again is written down as not
    /// sticking, once.
    /// </summary>
    public MetadataReview? Screen(MetadataKind kind, MetadataReview review)
    {
        lock (_sync)
        {
            var all = Load();
            var byKey = all.Where(decision => decision.Kind == kind).GroupBy(decision => decision.Key).ToDictionary(group => group.Key, group => group.First());

            if (review.Changes.Count == 0)
            {
                return review.Film is null && byKey.ContainsKey(ItemKey(review)) ? null : review;
            }

            var left = new List<MetadataChange>();
            var changed = false;

            foreach (var change in review.Changes)
            {
                if (byKey.ContainsKey(TypedKey(review.Item.Id, change.Field, change.Now)))
                {
                    continue;
                }

                if (!byKey.TryGetValue(ChangeKey(review.Item.Id, change), out var decision))
                {
                    left.Add(change);

                    continue;
                }

                if (decision.What == MetadataDecisionKind.Applied)
                {
                    decision.What = MetadataDecisionKind.DidntStick;
                    decision.WhenUtc = DateTime.UtcNow;
                    changed = true;
                }
            }

            if (changed)
            {
                JsonFileStore.Save(_file, all, indented: true);
            }

            if (left.Count == review.Changes.Count)
            {
                return review;
            }

            // Every change decided, but a track sounds like another song: that's still to look at.
            if (left.Count == 0 && review.SoundMismatches.Count == 0)
            {
                return null;
            }

            return new MetadataReview
            {
                Item = review.Item,
                Match = review.Match,
                FoundAs = review.FoundAs,
                Link = review.Link,
                MatchSource = review.MatchSource,
                MatchId = review.MatchId,
                Changes = left,
                Problem = review.Problem,
                Found = review.Found,
                Film = review.Film,
                Album = review.Album,
                Questions = review.Questions,
                SoundMismatches = review.SoundMismatches
            };
        }
    }

    private void Save(MetadataKind kind, MetadataItem item, string field, string key, MetadataDecisionKind what, string summary)
    {
        lock (_sync)
        {
            var all = Load();

            all.RemoveAll(decision => decision.Kind == kind && decision.Key == key);
            all.Add(new MetadataDecision
            {
                Kind = kind,
                ItemId = item.Id,
                Name = item.DisplayName,
                Field = field,
                Key = key,
                What = what,
                Summary = summary.Length > 200 ? summary[..200] + "..." : summary
            });

            if (all.Count > Kept)
            {
                all.RemoveRange(0, all.Count - Kept);
            }

            JsonFileStore.Save(_file, all, indented: true);
        }
    }

    private List<MetadataDecision> Load() =>
        _all ??= JsonFileStore.Load<List<MetadataDecision>>(_file) ?? [];

    private static string Values(IEnumerable<string>? values) =>
        string.Join("\u001f", (values ?? []).Select(MetadataPlanner.Normal).Where(value => value.Length > 0).Order(StringComparer.Ordinal));

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..24];
}
