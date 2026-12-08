using System.Collections.Concurrent;
using System.Globalization;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// The Books tab. A book in a Calibre library is changed through Calibre
/// (its database is the book's real record; metadata.opf, which Jellyfin
/// reads, is Calibre's copy of it), so Calibre has to be closed to apply.
/// A loose book gets an .opf beside it, which Jellyfin reads; the book
/// file itself is never rewritten.
/// </summary>
public partial class MetadataFixerService
{
    /// <summary>The books of the last check, by their review list id, for applying.</summary>
    private readonly ConcurrentDictionary<string, BookRecord> _books = new(StringComparer.OrdinalIgnoreCase);

    private async Task<List<MetadataReview>> ScanBooksAsync(
        MetadataScanState state,
        SimplifiarrSettings settings,
        MetadataKindRules rules,
        IReadOnlyList<string> locked,
        IReadOnlyList<IMetadataSource> sources,
        CancellationToken cancellationToken)
    {
        state.Status = "Reading the book libraries";
        Changed?.Invoke();

        var books =
            (await BookShelf.ReadAsync(BookShelf.LibraryRoots(settings), _calibre, cancellationToken))
                .Where(book => !IsLocked(book.Path, locked))
                .ToList();

        _books.Clear();

        foreach (var book in books)
        {
            _books[book.Path] = book;
        }

        state.Status = null;
        state.Total = books.Count;
        Changed?.Invoke();

        var reviews = new ConcurrentBag<MetadataReview>();

        await EachAsync(state, books.Select(book => book.ToItem()).ToList(), cancellationToken, async (item, token) =>
        {
            if (MetadataPlanner.Needed(item, rules, MetadataFields.Book).Count == 0)
            {
                lock (state)
                {
                    state.Complete++;
                }

                return;
            }

            // Looked up by the ISBN inside its EPUB when its details have none.
            var local = _books.TryGetValue(item.Path, out var book) ? BookIsbn.LocalIds(book) : [];
            var (review, _) = await ReviewAsync(item, rules, MetadataFields.Book, sources, settings, null, token, local);

            if (book is not null)
            {
                review = NotABook(review, book);
            }

            if (review.Changes.Count > 0 || review.Match == MetadataMatch.None || review.Problem is not null)
            {
                reviews.Add(review);
            }
            else
            {
                lock (state)
                {
                    state.Complete++;
                }
            }
        });

        return reviews
            .OrderBy(review => review.Match)
            .ThenBy(review => review.Item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<MetadataReview> RecheckBookAsync(string path, string? chosenId)
    {
        var settings = await _settings.GetSettingsAsync();
        var rules = settings.MetadataRules.For(MetadataKind.Books);
        var book = await BookShelf.ReadOneAsync(path, _calibre, CancellationToken.None) ?? throw new InvalidOperationException("It isn't there any more.");

        _books[book.Path] = book;

        var (review, _) = await ReviewAsync(book.ToItem(), rules, MetadataFields.Book, Ready(MetadataKind.Books, settings), settings, chosenId, CancellationToken.None, BookIsbn.LocalIds(book));
        review = NotABook(review, book);
        var state = State(MetadataKind.Books);

        lock (state)
        {
            state.Reviews.RemoveAll(existing => existing.Item.Id == path);

            if ((review.Changes.Count > 0 || review.Match == MetadataMatch.None || review.Problem is not null) &&
                _decisions.Screen(MetadataKind.Books, review) is { } kept)
            {
                state.Reviews.Add(kept);
            }
        }

        Changed?.Invoke();

        return review;
    }

    /// <summary>
    /// A book no site found, that its own text says isn't one (a recipe, a
    /// read-me): the card says so instead of just "not found".
    /// </summary>
    private static MetadataReview NotABook(MetadataReview review, BookRecord book)
    {
        if (review.Match != MetadataMatch.None || review.Problem is not null)
        {
            return review;
        }

        var (nature, words) = BookContent.Of(book);

        return BookContent.Problem(nature, words) is { } problem
            ? new MetadataReview
            {
                Item = review.Item,
                Match = review.Match,
                Found = review.Found,
                Changes = review.Changes,
                Problem = problem,
                MoveTo = nature == BookNature.Recipe ? RecipesFolder : SortFolder
            }
            : review;
    }

    public const string RecipesFolder = "Recipes";

    public const string SortFolder = "Sort";

    /// <summary>
    /// The folder beside a book's library ("Media\Books" gives "Media\Recipes"),
    /// or why there's none: a library at a drive's root has nothing beside it.
    /// </summary>
    public static (string? Folder, string? Problem) BesideLibrary(string library, string name)
    {
        var root = Path.TrimEndingDirectorySeparator(library);

        return Path.GetDirectoryName(root) is { Length: > 0 } parent
            ? (Path.Combine(parent, name), null)
            : (null, $"The book library is a drive's own folder, so there's no folder beside it for {name}.");
    }

    /// <summary>A free name in a folder: "Book.epub", else "Book (2).epub".</summary>
    private static string FreePath(string folder, string name)
    {
        var path = Path.Combine(folder, name);

        for (var count = 2; File.Exists(path); count++)
        {
            path = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({count}){Path.GetExtension(name)}");
        }

        return path;
    }

    public async Task<(bool Done, string Message)> MoveBookOutAsync(MetadataReview review, string? folder = null)
    {
        if ((folder ?? review.MoveTo) is not { } name || name is not (RecipesFolder or SortFolder))
        {
            return (false, "Say where it goes: Recipes, or Sort for anything else that isn't a book.");
        }

        var settings = await _settings.GetSettingsAsync();
        var book = _books.GetValueOrDefault(review.Item.Path) ?? await BookShelf.ReadOneAsync(review.Item.Path, _calibre, CancellationToken.None);

        if (book is null)
        {
            return (false, "It isn't there any more.");
        }

        var library =
            book.Library ??
            BookShelf.LibraryRoots(settings).FirstOrDefault(root => PathContainment.IsPathUnderRoot(book.Path, root));

        if (library is null)
        {
            return (false, "Its book library couldn't be found.");
        }

        var (target, problem) = BesideLibrary(library, name);

        if (target is null)
        {
            return (false, problem!);
        }

        var undo = new MetadataUndo
        {
            Kind = MetadataKind.Books,
            ItemId = review.Item.Id,
            Name = $"{review.Item.DisplayName} (to {name})",
            Fields = [MetadataFields.Moved]
        };

        try
        {
            Directory.CreateDirectory(target);

            if (book.InCalibre)
            {
                if (CalibreNotReady() is { } why)
                {
                    return (false, why);
                }

                // Copied out first; Calibre then takes it out of the library (into its own trash).
                // Not a book may have no book file at all (a script, a spreadsheet): then whatever
                // Calibre keeps for it, without its own metadata.opf and cover.
                var all = Directory.EnumerateFiles(book.Path).ToList();
                var files = all.Where(file => BookShelf.Extensions.Contains(Path.GetExtension(file))).ToList();

                if (files.Count == 0)
                {
                    files = all.Where(file => Path.GetFileName(file) is not ("metadata.opf" or "cover.jpg")).ToList();
                }

                if (files.Count == 0)
                {
                    return (false, "Its folder has no book file to move.");
                }

                var copies = new List<string>();

                foreach (var file in files)
                {
                    var copy = FreePath(target, Path.GetFileName(file));

                    File.Copy(file, copy);
                    copies.Add(copy);
                }

                if (await _calibre.RemoveAsync(book.Library!, book.CalibreId!.Value) is { } removeProblem)
                {
                    copies.ForEach(TryDelete);
                    DeleteIfEmpty(target);

                    return (false, removeProblem);
                }

                undo.CalibreLibrary = book.Library;
                undo.CalibreId = book.CalibreId;
                undo.RemovedFromCalibre = copies;
                undo.Old[MetadataFields.Title] = [book.Title];
                undo.Old[MetadataFields.Authors] = [.. book.Authors];
            }
            else
            {
                // The book, with its .opf and cover beside it.
                var files =
                    new[] { book.Path, BookShelf.SidecarOf(book.Path), Path.ChangeExtension(book.Path, ".jpg") }
                        .Where(File.Exists)
                        .ToList();

                var stem = Path.GetFileNameWithoutExtension(FreePath(target, Path.GetFileName(book.Path)));

                foreach (var file in files)
                {
                    var to = Path.Combine(target, stem + Path.GetExtension(file));

                    File.Move(file, to);
                    undo.Moves.Add(new MetadataUndoMove { From = file, To = to });
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            foreach (var move in undo.Moves)
            {
                try
                {
                    File.Move(move.To, move.From);
                }
                catch (Exception back) when (back is IOException or UnauthorizedAccessException)
                {
                    AppLog.Warn($"Couldn't move {move.To} back to {move.From}: {back.Message}");
                }
            }

            return (false, $"It couldn't be moved ({exception.Message}), so it was left where it was.");
        }

        await SaveUndoAsync(undo);

        var state = State(MetadataKind.Books);

        lock (state)
        {
            state.Reviews.RemoveAll(existing => existing.Item.Id == review.Item.Id);
        }

        _books.TryRemove(review.Item.Path, out _);
        await TellJellyfinAsync(library);

        var message = $"Moved {review.Item.DisplayName} to {target}.";

        await _history.AddRecordAsync(
            new HistoryRecord
            {
                ActionType = HistoryActionType.MetadataFixed,
                FileName = review.Item.DisplayName,
                Success = true,
                Message = message
            });

        Changed?.Invoke();

        return (true, message);
    }

    private async Task<(MetadataUndo Undo, List<string> Problems)> ApplyBookAsync(MetadataReview review, List<MetadataChange> changes)
    {
        var item = review.Item;

        var undo = new MetadataUndo
        {
            Kind = MetadataKind.Books,
            ItemId = item.Id,
            Name = item.DisplayName,
            Fields = changes.Select(change => change.Field).ToList()
        };

        var problems = new List<string>();
        var book = _books.GetValueOrDefault(item.Path) ?? await BookShelf.ReadOneAsync(item.Path, _calibre, CancellationToken.None);

        if (book is null)
        {
            problems.Add("it isn't there any more.");

            return (undo, problems);
        }

        if (book.InCalibre)
        {
            await ApplyToCalibreAsync(book, changes, undo, problems);
        }
        else
        {
            await ApplyToLooseBookAsync(book, changes, undo, problems);
        }

        if (problems.Count == 0)
        {
            await TellJellyfinAsync(book.InCalibre ? book.Path : Path.GetDirectoryName(book.Path)!);
        }

        return (undo, problems);
    }

    private async Task ApplyToCalibreAsync(BookRecord book, List<MetadataChange> changes, MetadataUndo undo, List<string> problems)
    {
        if (CalibreNotReady() is { } why)
        {
            problems.Add(why);

            return;
        }

        var fields = new List<string>();
        string? newCover = null;

        foreach (var change in changes)
        {
            if (change.Field == MetadataFields.Poster)
            {
                try
                {
                    var (bytes, type) = await FetchPictureAsync(change.New);

                    Directory.CreateDirectory(_undoFolder);
                    newCover = Path.Combine(_undoFolder, $"{undo.Id}-new-cover{PictureExtension(type)}");
                    await File.WriteAllBytesAsync(newCover, bytes);
                    fields.Add($"cover:{newCover}");

                    // The cover it had, to put back on undo.
                    var old = Path.Combine(book.Path, "cover.jpg");

                    if (File.Exists(old))
                    {
                        undo.CoverBackup = Path.Combine(_undoFolder, $"{undo.Id}-cover.jpg");
                        File.Copy(old, undo.CoverBackup, overwrite: true);
                    }
                }
                catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException)
                {
                    problems.Add($"the cover couldn't be fetched ({exception.Message}).");
                }

                continue;
            }

            undo.Old[change.Field] = [.. change.Now];
            fields.AddRange(CalibreFields(change.Field, change.New));
        }

        undo.CalibreLibrary = book.Library;
        undo.CalibreId = book.CalibreId;

        try
        {
            if (fields.Count > 0 && await _calibre.SetAsync(book.Library!, book.CalibreId!.Value, fields) is { } problem)
            {
                problems.Add(problem);
                undo.CalibreId = null;

                return;
            }

            if (await _calibre.WriteOpfAsync(book.Library!, [book.CalibreId!.Value]) is { } opfProblem)
            {
                problems.Add(opfProblem);
            }
        }
        finally
        {
            if (newCover is not null)
            {
                TryDelete(newCover);
            }
        }
    }

    private async Task ApplyToLooseBookAsync(BookRecord book, List<MetadataChange> changes, MetadataUndo undo, List<string> problems)
    {
        var sidecar = BookShelf.SidecarOf(book.Path);
        var opf = Opf.Read(sidecar) ?? new OpfBook();

        // What's known of it so far goes into the .opf too, so the media server sees all of it.
        opf.Title = opf.Title.Length > 0 ? opf.Title : book.Title;
        opf.Authors = opf.Authors.Count > 0 ? opf.Authors : book.Authors;
        opf.Description ??= book.Description;
        opf.Genres = opf.Genres.Count > 0 ? opf.Genres : book.Genres;
        opf.Year ??= book.Year;
        opf.Publisher ??= book.Publisher;
        opf.Series ??= book.Series;
        opf.SeriesIndex ??= book.SeriesIndex;

        foreach (var (key, value) in book.Identifiers)
        {
            opf.Identifiers.TryAdd(key, value);
        }

        foreach (var change in changes)
        {
            var value = change.New.FirstOrDefault();

            switch (change.Field)
            {
                case MetadataFields.Title when value is not null:
                    opf.Title = value;
                    break;
                case MetadataFields.Authors:
                    opf.Authors = [.. change.New];
                    break;
                case MetadataFields.Plot:
                    opf.Description = value;
                    break;
                case MetadataFields.Genres:
                    opf.Genres = [.. change.New];
                    break;
                case MetadataFields.Year:
                    opf.Year = value;
                    break;
                case MetadataFields.Publisher:
                    opf.Publisher = value;
                    break;
                case MetadataFields.BookSeries:
                    (opf.Series, opf.SeriesIndex) = BookSeriesText.Parse(value);
                    break;
                case MetadataFields.Ids:
                    opf.Identifiers = change.New
                        .Select(id => id.Split(MetadataFields.IdSeparator, 2))
                        .Where(parts => parts.Length == 2)
                        .GroupBy(parts => parts[0], StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(group => group.Key, group => group.First()[1], StringComparer.OrdinalIgnoreCase);
                    break;
                case MetadataFields.Poster when value is not null:
                    await SaveLooseCoverAsync(book, value, undo, problems);
                    break;
            }
        }

        try
        {
            undo.Files.Add(new MetadataUndoFile { Path = sidecar, OldText = File.Exists(sidecar) ? await File.ReadAllTextAsync(sidecar) : null });
            await WriteTextAsync(sidecar, Opf.Write(opf));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            problems.Add($"{Path.GetFileName(sidecar)} couldn't be written ({exception.Message}).");
        }
    }

    // A loose book's cover is "Book.jpg" beside it; the media server shows it.
    private async Task SaveLooseCoverAsync(BookRecord book, string url, MetadataUndo undo, List<string> problems)
    {
        var target = Path.ChangeExtension(book.Path, ".jpg");

        if (File.Exists(target))
        {
            return;
        }

        try
        {
            var (bytes, _) = await FetchPictureAsync(url);

            await File.WriteAllBytesAsync(target, bytes);
            undo.Files.Add(new MetadataUndoFile { Path = target });
        }
        catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            problems.Add($"the cover couldn't be saved ({exception.Message}).");
        }
    }

    /// <summary>Puts a Calibre book's fields (and cover) back through Calibre.</summary>
    private async Task UndoBookAsync(MetadataUndo undo, List<string> problems)
    {
        // A book moved out of Calibre goes back in (as a new book, with its old title and authors).
        if (undo.RemovedFromCalibre.Count > 0 && undo.CalibreLibrary is { } from)
        {
            if (CalibreNotReady() is { } notReady)
            {
                problems.Add(notReady);

                return;
            }

            var files = undo.RemovedFromCalibre.Where(File.Exists).ToList();
            var (_, addProblem) = await _calibre.AddAsync(from, files, undo.Old.GetValueOrDefault(MetadataFields.Title)?.FirstOrDefault() ?? undo.Name, undo.Old.GetValueOrDefault(MetadataFields.Authors) ?? []);

            if (addProblem is not null)
            {
                problems.Add(addProblem);

                return;
            }

            files.ForEach(TryDelete);
            files.Select(file => Path.GetDirectoryName(file)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList().ForEach(DeleteIfEmpty);
            await TellJellyfinAsync(from);

            return;
        }

        if (undo.CalibreLibrary is not { } library || undo.CalibreId is not { } id)
        {
            return;
        }

        if (CalibreNotReady() is { } why)
        {
            problems.Add(why);

            return;
        }

        var fields = undo.Old.SelectMany(entry => CalibreFields(entry.Key, entry.Value)).ToList();

        if (undo.CoverBackup is { } cover && File.Exists(cover))
        {
            fields.Add($"cover:{cover}");
        }

        if (fields.Count > 0 && await _calibre.SetAsync(library, id, fields) is { } problem)
        {
            problems.Add(problem);

            return;
        }

        if (undo.CoverBackup is { } used)
        {
            TryDelete(used);
        }

        if (await _calibre.WriteOpfAsync(library, [id]) is { } opfProblem)
        {
            problems.Add(opfProblem);
        }

        await TellJellyfinAsync(undo.ItemId);
    }

    /// <summary>Why Calibre can't take changes now, or null when it can.</summary>
    private string? CalibreNotReady() =>
        _calibre.Program is null
            ? "Calibre isn't installed here, so its library can't be changed."
            : _calibre.IsOpen
                ? "Calibre is open. Close it and apply again: it keeps its own copy of the library and would undo the change."
                : null;

    /// <summary>
    /// A field as calibredb's set_metadata takes it, and the series' number
    /// beside the series ("series:Name", "series_index:2").
    /// </summary>
    public static IEnumerable<string> CalibreFields(string field, IReadOnlyList<string> values)
    {
        yield return CalibreField(field, values);

        if (field == MetadataFields.BookSeries && BookSeriesText.Parse(values.FirstOrDefault()).Index is { } index)
        {
            yield return $"series_index:{index.ToString(CultureInfo.InvariantCulture)}";
        }
    }

    /// <summary>A field as calibredb's set_metadata takes it ("tags:A,B"); no values clears it.</summary>
    public static string CalibreField(string field, IReadOnlyList<string> values)
    {
        var first = values.FirstOrDefault() ?? string.Empty;

        return field switch
        {
            MetadataFields.Title => $"title:{first}",
            MetadataFields.Authors => $"authors:{string.Join(" & ", values)}",
            MetadataFields.Plot => $"comments:{first}",

            // A comma separates tags, so one inside a genre would split it.
            MetadataFields.Genres => $"tags:{string.Join(",", values.Select(genre => genre.Replace(',', ' ')))}",

            // Midday, with its time zone: Calibre would move a bare date a day.
            MetadataFields.Year => int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var year)
                ? $"pubdate:{year:0000}-01-01T12:00:00+00:00"
                : "pubdate:0101-01-01T00:00:00+00:00",
            MetadataFields.Publisher => $"publisher:{first}",
            MetadataFields.Ids => $"identifiers:{string.Join(",", values)}",
            MetadataFields.BookSeries => $"series:{BookSeriesText.Parse(first).Name}",
            _ => throw new ArgumentOutOfRangeException(nameof(field), field, "Calibre doesn't keep this field.")
        };
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
