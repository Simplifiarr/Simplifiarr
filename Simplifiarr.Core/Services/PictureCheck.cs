using System.Collections.Concurrent;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services;

/// <summary>One of an item's pictures, as Jellyfin lists it: its tag changes when the picture does.</summary>
public sealed record ListedPicture(string ItemId, string PictureType, string Tag);

/// <summary>
/// Finds the pictures Jellyfin lists but can't show: the file is gone, or
/// isn't a picture.
/// </summary>
public interface IPictureCheck
{
    /// <summary>
    /// Asks Jellyfin for each of these, telling <paramref name="done"/> how
    /// many are checked. Ones that showed a short while ago aren't asked for
    /// again; broken ones always are, so one put right (or on a drive that
    /// is back) stops being counted.
    /// </summary>
    Task CheckAsync(IEnumerable<ListedPicture> pictures, Action<int, int>? done = null, CancellationToken cancellation = default);

    /// <summary>Whether this picture could be shown when last asked for; null when that isn't known.</summary>
    bool? Shows(ListedPicture picture);

    /// <summary>These items, with the pictures found broken counted as missing.</summary>
    IReadOnlyList<JellyfinPosterItem> Marked(IEnumerable<JellyfinPosterItem> items);

    /// <summary>Forgets what is known of this picture, as it was changed.</summary>
    void Forget(string itemId, string pictureType);
}

public sealed class PictureCheck(IJellyfinClient jellyfin) : IPictureCheck
{
    private const int CheckAtOnce = 6;

    private static readonly TimeSpan ShowsKeptFor = TimeSpan.FromHours(6);

    private readonly ConcurrentDictionary<(string ItemId, string PictureType), (string Tag, bool Shows, DateTime CheckedUtc)> _checked = new();

    public async Task CheckAsync(IEnumerable<ListedPicture> pictures, Action<int, int>? done = null, CancellationToken cancellation = default)
    {
        var todo =
            pictures
                .Where(picture => picture.Tag.Length > 0)
                .Where(picture => !(Known(picture) is { Shows: true } last && DateTime.UtcNow - last.CheckedUtc < ShowsKeptFor))
                .ToList();

        var count = 0;

        await Parallel.ForEachAsync(
            todo,
            new ParallelOptions { MaxDegreeOfParallelism = CheckAtOnce, CancellationToken = cancellation },
            async (picture, token) =>
            {
                // No answer says nothing about the picture: what was known stays.
                if (await jellyfin.PosterShowsAsync(picture.ItemId, picture.PictureType, token) is { } shows)
                {
                    _checked[(picture.ItemId, picture.PictureType)] = (picture.Tag, shows, DateTime.UtcNow);
                }

                done?.Invoke(Interlocked.Increment(ref count), todo.Count);
            });
    }

    public bool? Shows(ListedPicture picture) => Known(picture)?.Shows;

    public IReadOnlyList<JellyfinPosterItem> Marked(IEnumerable<JellyfinPosterItem> items) =>
        items
            .Select(item =>
            {
                var marked = item;

                foreach (var (type, tag) in item.Tags)
                {
                    if (Shows(new ListedPicture(item.Id, type, tag)) is { } shows && shows != marked.Has(type))
                    {
                        marked = marked.With(type, shows) with
                        {
                            Tags = item.Tags,
                            Broken = shows ? marked.Broken.Where(broken => broken != type).ToList() : [.. marked.Broken, type]
                        };
                    }
                }

                return marked;
            })
            .ToList();

    public void Forget(string itemId, string pictureType) =>
        _checked.TryRemove((itemId, pictureType), out _);

    private (string Tag, bool Shows, DateTime CheckedUtc)? Known(ListedPicture picture) =>
        _checked.TryGetValue((picture.ItemId, picture.PictureType), out var last) && last.Tag == picture.Tag ? last : null;
}
