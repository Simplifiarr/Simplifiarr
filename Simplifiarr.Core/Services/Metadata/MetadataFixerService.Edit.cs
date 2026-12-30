using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// Editing by hand: a show, episode, film or book's details typed in,
/// applied like a found change (with an undo), then looked up again so
/// what was typed (an id, a year, an author) leads to the right match.
/// </summary>
public partial class MetadataFixerService
{
    private static readonly TimeSpan EditListKept = TimeSpan.FromMinutes(10);

    private readonly Dictionary<MetadataKind, (DateTime At, List<MetadataItem> Items)> _editLists = [];
    private readonly SemaphoreSlim _editListLock = new(1, 1);

    public async Task<IReadOnlyList<MetadataItem>> FindToEditAsync(MetadataKind kind, string query, bool fresh = false)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (words.Length == 0)
        {
            return [];
        }

        var items = await EditListAsync(kind, fresh);

        return items
            .Where(item => words.All(word =>
                item.Name.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                item.Get(MetadataFields.Authors).Any(author => author.Contains(word, StringComparison.OrdinalIgnoreCase)) ||
                item.Year?.ToString(System.Globalization.CultureInfo.InvariantCulture) == word))
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(50)
            .ToList();
    }

    public async Task<IReadOnlyList<MetadataItem>> EpisodesToEditAsync(string seriesId) =>
        (await _jellyfin.GetMetadataItemsAsync("Episode", seriesId))
            .Select(element => JellyfinMetadataMap.FromJellyfin(element, MetadataKind.Tv))
            .Where(item => item.Id.Length > 0 && item.Path.Length > 0)
            .OrderBy(item => item.Season ?? int.MaxValue)
            .ThenBy(item => item.Episode ?? int.MaxValue)
            .ToList();

    public async Task<MetadataItem?> ItemToEditAsync(MetadataKind kind, string itemId)
    {
        if (kind == MetadataKind.Books)
        {
            if (await BookShelf.ReadOneAsync(itemId, _calibre, CancellationToken.None) is not { } book)
            {
                return null;
            }

            _books[book.Path] = book;

            return book.ToItem();
        }

        return kind is MetadataKind.Tv or MetadataKind.Movies ? await ItemAsync(itemId, kind) : null;
    }

    public async Task<MetadataEditResult> EditAsync(MetadataKind kind, MetadataItem item, IReadOnlyList<MetadataChange> changes)
    {
        if (changes.Count == 0)
        {
            return new MetadataEditResult(false, "Nothing was changed.", null);
        }

        // Its details are saved beside it, so there's nowhere to save them.
        // Said before its id is remembered or it's looked up again.
        if (NotOnDisk(kind, item) is { } missing)
        {
            return new MetadataEditResult(false, $"Nothing was saved. {missing}", null);
        }

        // A film's or show's id typed in is the one it's looked up by from now on.
        if (kind is MetadataKind.Tv or MetadataKind.Movies &&
            item.Level != MetadataLevel.Episode &&
            changes.FirstOrDefault(change => change.Field == MetadataFields.Ids) is { } ids &&
            ids.New.Except(ids.Now, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(id => id.StartsWith("tvdb:", StringComparison.OrdinalIgnoreCase) || id.StartsWith("tmdb:", StringComparison.OrdinalIgnoreCase) || id.StartsWith("imdb:", StringComparison.OrdinalIgnoreCase)) is { } typedId)
        {
            Choose(kind, item.Path, typedId);
        }

        var review = new MetadataReview
        {
            Item = item,
            Match = MetadataMatch.Exact,
            FoundAs = item.DisplayName,
            MatchSource = MetadataEdit.ByHand,
            Changes = [.. changes]
        };

        var result = await ApplyAsync(kind, [new MetadataApply(review, changes.Select(change => change.Field).ToHashSet())]);
        var saved = result.Fixed > 0;

        // A season and episode typed in stand, whatever the file is called.
        if (saved && changes.FirstOrDefault(change => change.Field == MetadataFields.Number) is { } number)
        {
            _decisions.RecordTyped(kind, item.Id, item.DisplayName, MetadataFields.Number, number.New);
        }

        var message = saved
            ? "Saved. Undo it under Recent changes."
            : $"Not all of it went through: {string.Join(" ", result.Problems)}";

        if (saved && result.Problems.Count > 0)
        {
            message = $"Saved, but {string.Join(" ", result.Problems)}";
        }

        // Looked up again by what was typed: what it finds now is offered as usual.
        MetadataReview? again = null;

        try
        {
            again = await RecheckAsync(kind, item.Id, null, edited: true);

            if (StillNotFound(again))
            {
                message += " It still isn't found, so it's left as you made it: it won't be listed again until its files change.";
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or TaskCanceledException or IOException)
        {
            message += $" It couldn't be looked up again ({exception.Message}).";
        }

        return new MetadataEditResult(saved, message, again);
    }

    /// <summary>
    /// Why a film, show or episode can't be changed when its file (a show's
    /// folder) isn't where Jellyfin says: moved or deleted since, or on a
    /// drive that isn't plugged in. Null when it's there.
    /// </summary>
    public static string? NotOnDisk(MetadataKind kind, MetadataItem item)
    {
        if (kind is not (MetadataKind.Tv or MetadataKind.Movies) || item.Path.Length == 0 ||
            (item.Level == MetadataLevel.Series ? Directory.Exists(item.Path) : File.Exists(item.Path)))
        {
            return null;
        }

        var what = item.Level == MetadataLevel.Series ? "folder" : "file";

        return $"Jellyfin lists its {what} at {item.Path}, but it isn't there. It was moved or deleted, or its drive isn't connected. " +
               "Details are saved beside it, so they can't be changed until Jellyfin has the right place: check the library's folders in Jellyfin, then scan it.";
    }

    /// <summary>Nothing safe to offer for it: not found, or a match that needs a look.</summary>
    public static bool StillNotFound(MetadataReview? review) =>
        review is { Changes.Count: 0, Film: null } && (review.Match == MetadataMatch.None || review.Problem is not null);

    public async Task<bool> LockByIdAsync(MetadataKind kind, string itemId)
    {
        if (await ItemToEditAsync(kind, itemId) is not { Path.Length: > 0 } item)
        {
            return false;
        }

        Lock(kind, item.Path);

        return true;
    }

    private async Task<List<MetadataItem>> EditListAsync(MetadataKind kind, bool fresh)
    {
        await _editListLock.WaitAsync();

        try
        {
            if (!fresh && _editLists.TryGetValue(kind, out var kept) && DateTime.UtcNow - kept.At < EditListKept)
            {
                return kept.Items;
            }

            List<MetadataItem> items =
                kind switch
                {
                    MetadataKind.Tv => await JellyfinListAsync("Series", kind),
                    MetadataKind.Movies => await JellyfinListAsync("Movie", kind),
                    MetadataKind.Books =>
                        (await BookShelf.ReadAsync(BookShelf.LibraryRoots(await _settings.GetSettingsAsync()), _calibre, CancellationToken.None))
                            .Select(book => book.ToItem())
                            .ToList(),
                    _ => []
                };

            _editLists[kind] = (DateTime.UtcNow, items);

            return items;
        }
        finally
        {
            _editListLock.Release();
        }
    }

    private async Task<List<MetadataItem>> JellyfinListAsync(string type, MetadataKind kind) =>
        (await _jellyfin.GetMetadataItemsAsync(type))
            .Select(element => JellyfinMetadataMap.FromJellyfin(element, kind))
            .Where(item => item.Id.Length > 0 && item.Path.Length > 0 && !GameFiles.IsGame(item.Path))
            .ToList();
}
