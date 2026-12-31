using System.Collections.Concurrent;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>Where one tab's check is up to, and what it found.</summary>
public sealed class MetadataScanState
{
    public bool Running { get; set; }

    public int Done { get; set; }

    public int Total { get; set; }

    /// <summary>Items that need nothing: every field they should have, they have.</summary>
    public int Complete { get; set; }

    /// <summary>Albums whose tracks are all seeding: their tags can't change without breaking the torrent.</summary>
    public int Seeding { get; set; }

    /// <summary>Music: the tracks of the albums checked so far, and of them all.</summary>
    public int TracksDone { get; set; }

    public int TracksTotal { get; set; }

    /// <summary>What it's doing before it starts counting ("Reading tags: 1,200 of 8,000").</summary>
    public string? Status { get; set; }

    public List<MetadataReview> Reviews { get; set; } = [];

    public string? Error { get; set; }

    public DateTime? FinishedUtc { get; set; }

    /// <summary>Albums MusicBrainz is still being asked about after the check (Music only).</summary>
    public int MusicBrainzLeft { get; set; }

    /// <summary>What going back to MusicBrainz after the check couldn't finish.</summary>
    public string? CatchUpNote { get; set; }

    /// <summary>Left off the list: decided about before, and unchanged since.</summary>
    public int Decided { get; set; }

    /// <summary>The sources' counts when this check started; what they answer after it is shown live.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, int>? SourcesAtStart { get; set; }

    /// <summary>What each source answered during the check (and going back to MusicBrainz after it).</summary>
    public IReadOnlyList<SourceCount> Sources() =>
        SourcesAtStart is null ? [] : SourceTally.Since(SourcesAtStart);
}

/// <summary>One item to apply, and which of its changes.</summary>
public sealed record MetadataApply(
    MetadataReview Review,
    IReadOnlyCollection<string> Fields);

public sealed record MetadataApplyResult(
    int Fixed,
    IReadOnlyList<string> Problems);

/// <summary>What saving details typed in did, and what looking it up again found.</summary>
public sealed record MetadataEditResult(
    bool Saved,
    string Message,
    MetadataReview? Again);

public interface IMetadataFixerService
{
    event Action? Changed;

    IReadOnlyList<IMetadataSource> Sources(MetadataKind kind);

    /// <summary>The Music tab's other sources, in the order they're asked when MusicBrainz misses.</summary>
    IReadOnlyList<string> MusicBackups { get; }

    MetadataScanState State(MetadataKind kind);

    /// <summary>Looks every item of this kind up and keeps what would change.</summary>
    Task ScanAsync(MetadataKind kind, CancellationToken cancellationToken = default);

    /// <summary>Looks one item up again, by an id someone picked when given.</summary>
    Task<MetadataReview> RecheckAsync(MetadataKind kind, string itemId, string? chosenId, bool edited = false);

    /// <summary>
    /// Checks one item again now, asking its sites afresh rather than using
    /// what they answered before. The rest of the list stays as it is.
    /// </summary>
    Task<MetadataReview> CheckAgainAsync(MetadataKind kind, string itemId);

    /// <summary>These albums' artist was typed in by hand: a check doesn't offer another while they have it.</summary>
    void KeepAlbumArtist(IReadOnlyList<string> folders, string artist);

    /// <summary>What was decided about a tab's items, newest first.</summary>
    IReadOnlyList<MetadataDecision> Decisions(MetadataKind kind);

    /// <summary>Forgets a decision: the next check may offer it again.</summary>
    void Forget(MetadataKind kind, string decisionId);

    /// <summary>
    /// Starts the Music tab over: forgets every decision, answer and the
    /// last check, so the next check offers everything again and looks each
    /// album up as if it were new. Files, what can be undone and (unless
    /// <paramref name="unlock"/>) the albums left as they are stay. False
    /// while a check is running.
    /// </summary>
    bool ResetMusicHistory(bool unlock = false);

    /// <summary>
    /// Says whether an album's track, lined up with the release by its
    /// number only, is the release's track there; the album is then
    /// looked at again with that answer.
    /// </summary>
    Task<MetadataReview> AnswerTrackAsync(MetadataReview review, string trackPath, bool same);

    Task<MetadataApplyResult> ApplyAsync(MetadataKind kind, IReadOnlyList<MetadataApply> items);

    IReadOnlyList<string> Locked(MetadataKind kind);

    void Lock(MetadataKind kind, string path);

    /// <summary>Leaves a show (and its episodes), film or book as it is, by its id.</summary>
    Task<bool> LockByIdAsync(MetadataKind kind, string itemId);

    /// <summary>Shows, films or books whose name (or a book's author, or the year) has every word typed.</summary>
    Task<IReadOnlyList<MetadataItem>> FindToEditAsync(MetadataKind kind, string query, bool fresh = false);

    /// <summary>A show's episodes, in order, to edit one.</summary>
    Task<IReadOnlyList<MetadataItem>> EpisodesToEditAsync(string seriesId);

    /// <summary>One show, episode, film or book with its details as they are now; null when it's gone.</summary>
    Task<MetadataItem?> ItemToEditAsync(MetadataKind kind, string itemId);

    /// <summary>
    /// Applies details typed in by hand (with an undo), then looks the
    /// item up again: an id or year typed in leads to the right match.
    /// </summary>
    Task<MetadataEditResult> EditAsync(MetadataKind kind, MetadataItem item, IReadOnlyList<MetadataChange> changes);

    /// <summary>Stops going back to MusicBrainz for the albums it didn't answer for.</summary>
    void StopMusicCatchUp();

    void Unlock(MetadataKind kind, string path);

    IReadOnlyList<MetadataUndo> Undos(MetadataKind kind);

    /// <summary>Puts an applied change back as it was. Returns what happened, in a sentence.</summary>
    Task<(bool Done, string Message)> UndoAsync(string undoId);

    /// <summary>
    /// What splitting an album folder into the releases its tracks are on
    /// would do (Music only). Looks things up, but changes nothing.
    /// </summary>
    Task<MusicSplit> PlanSplitAsync(MetadataReview review, CancellationToken cancellationToken = default);

    /// <summary>Moves and tags the tracks as the split says; it can be undone like any change.</summary>
    Task<MetadataApplyResult> ApplySplitAsync(MetadataReview review, MusicSplit split);

    /// <summary>
    /// Moves a film that was kept among a show's episodes (and the files
    /// named after it) into the Movies library on the same drive.
    /// </summary>
    Task<(bool Done, string Message)> MoveToMoviesAsync(MetadataReview review);

    /// <summary>
    /// A "book" that isn't one (a recipe, a read-me) moved to a folder beside
    /// its library: <paramref name="folder"/> (Recipes or Sort), else the one its card suggests.
    /// </summary>
    Task<(bool Done, string Message)> MoveBookOutAsync(MetadataReview review, string? folder = null);

    /// <summary>
    /// An "episode" taken for a film is an episode after all: it's never
    /// taken for a film again, and it's looked up as an episode straight
    /// away, so it can be tagged like the rest of its show.
    /// </summary>
    Task<MetadataReview> NotAFilmAsync(MetadataReview review);

    /// <summary>
    /// Music fixes sent to Jellyfin that aren't in the files, by folder.
    /// None while Settings says fixes go to Jellyfin only.
    /// </summary>
    Task<IReadOnlyList<SavedMusicFolder>> SavedMusicFixesAsync();

    /// <summary>Writes these folders' saved fixes into the files, each folder with its own undo.</summary>
    Task WriteSavedMusicFixesAsync(IReadOnlyCollection<string> folders);

    /// <summary>Stops after the folder being written.</summary>
    void StopSavedMusicFixes();

    /// <summary>How the last write of saved fixes is going or went; null before the first.</summary>
    SavedMusicProgress? SavedMusicProgress { get; }
}

public partial class MetadataFixerService : IMetadataFixerService
{
    private const int LookupsAtOnce = 4;
    /// <summary>Changes kept to undo, per tab: a big TV batch doesn't push out the films'.</summary>
    private const int UndosKept = 500;

    private readonly IJellyfinClient _jellyfin;
    private readonly ISettingsService _settings;
    private readonly IHistoryService _history;
    private readonly HttpClient _httpClient;
    private readonly IReadOnlyList<IMetadataSource> _sources;
    private readonly ITorrentClient? _torrents;
    private readonly IMusicBrainzClient? _musicBrainz;
    private readonly IReadOnlyList<IMusicAlbumSource> _musicBackups;

    /// <summary>Knows tracks by their sound (AcoustID), when a key is set.</summary>
    private readonly MusicListener? _listener;
    private readonly ICalibre _calibre;

    /// <summary>Knows which episode each file is, when Sonarr is set up.</summary>
    private readonly ISonarrEpisodeLists? _sonarrLists;
    private readonly string _musicTagCache;
    private readonly MusicTagTarget _tagTarget;
    private readonly string _lockedFile;
    private readonly string _undoFile;
    private readonly string _undoFolder;
    private readonly ConcurrentDictionary<MetadataKind, MetadataScanState> _states = new();
    private readonly SemaphoreSlim _storeLock = new(1, 1);
    private readonly object _undoSync = new();
    private readonly MetadataDecisions _decisions;
    private readonly MusicFreshStart _freshStart;

    // Read from disk once, then kept: the page asks for it on every update.
    private List<MetadataUndo>? _undos;

    public MetadataFixerService(
        IJellyfinClient jellyfin,
        ISettingsService settings,
        IHistoryService history,
        HttpClient httpClient,
        IEnumerable<IMetadataSource> sources,
        string? dataFolder = null,
        ITorrentClient? torrents = null,
        IMusicBrainzClient? musicBrainz = null,
        IEnumerable<IMusicAlbumSource>? musicBackups = null,
        ICalibre? calibre = null,
        MusicListener? listener = null,
        ISonarrEpisodeLists? sonarrLists = null)
    {
        _sonarrLists = sonarrLists;
        _listener = listener;
        _calibre = calibre ?? new Calibre();
        _torrents = torrents;
        _musicBrainz = musicBrainz;
        _musicBackups = musicBackups?.ToList() ?? [];
        _jellyfin = jellyfin;
        _settings = settings;
        _history = history;
        _httpClient = httpClient;
        _sources = sources.ToList();

        var folder = dataFolder ?? AppPaths.DataDirectory;

        _lockedFile = Path.Combine(folder, "metadata-locked.json");

        // Shared with Music cleanup, so a track is read once for both.
        _musicTagCache = Path.Combine(folder, "music-tags.json");
        _tagTarget = new MusicTagTarget(settings, jellyfin, folder);
        _undoFile = Path.Combine(folder, "metadata-undo.json");
        _undoFolder = Path.Combine(folder, "metadata-undo");
        _resultsFolder = folder;
        _decisions = new MetadataDecisions(folder);
        _freshStart = new MusicFreshStart(folder);

        LoadResults();
    }

    public event Action? Changed;

    /// <summary>A kind's sources, the matching one first.</summary>
    public IReadOnlyList<IMetadataSource> Sources(MetadataKind kind) =>
        _sources.Where(source => source.Kind == kind).OrderBy(source => source.IsMatcher ? 0 : 1).ToList();

    public IReadOnlyList<string> MusicBackups => _musicBackups.Select(source => source.Name).ToList();

    /// <summary>The music sources asked besides MusicBrainz: those the tab hasn't turned off.</summary>
    private IReadOnlyList<IMusicAlbumSource> MusicBackupsFor(MetadataKindRules rules) =>
        _musicBackups.Where(source => rules.IsUsed(source.Name)).ToList();

    public MetadataScanState State(MetadataKind kind) =>
        _states.GetOrAdd(kind, _ => new MetadataScanState());

    private readonly object _resultsSync = new();
    private readonly string _resultsFolder;

    private string ResultsFile(MetadataKind kind) => Path.Combine(_resultsFolder, $"metadata-results-{kind.ToString().ToLowerInvariant()}.json");

    /// <summary>
    /// Keeps a tab's last check (its review list and counts) on disk, so a
    /// restart or an update doesn't lose it. Called whenever the list
    /// changes: a check ends, something is applied, looked at again or locked.
    /// </summary>
    private void Remember(MetadataKind kind)
    {
        var state = State(kind);
        MetadataScanState copy;

        lock (state)
        {
            if (state.Running || state.FinishedUtc is null)
            {
                return;
            }

            copy = new MetadataScanState
            {
                Total = state.Total,
                Done = state.Done,
                TracksDone = state.TracksDone,
                TracksTotal = state.TracksTotal,
                Complete = state.Complete,
                Seeding = state.Seeding,
                Error = state.Error,
                FinishedUtc = state.FinishedUtc,
                CatchUpNote = state.CatchUpNote,
                Decided = state.Decided,
                Reviews = [.. state.Reviews]
            };
        }

        lock (_resultsSync)
        {
            JsonFileStore.Save(ResultsFile(kind), copy);
        }
    }

    /// <summary>The checks kept from before the app last stopped.</summary>
    private void LoadResults()
    {
        foreach (var kind in Enum.GetValues<MetadataKind>())
        {
            if (JsonFileStore.Load<MetadataScanState>(ResultsFile(kind)) is { } kept)
            {
                kept.Running = false;
                kept.MusicBrainzLeft = 0;
                _states[kind] = kept;
            }
        }
    }

    public async Task ScanAsync(MetadataKind kind, CancellationToken cancellationToken = default)
    {
        var state = State(kind);

        if (state.Running)
        {
            return;
        }

        if (kind == MetadataKind.Music)
        {
            StopMusicCatchUp();
            state.CatchUpNote = null;
        }

        state.Running = true;
        state.SourcesAtStart = SourceTally.Snapshot();
        state.Error = null;
        state.Done = 0;
        state.Total = 0;
        state.TracksDone = 0;
        state.TracksTotal = 0;
        state.Complete = 0;
        state.Seeding = 0;
        state.Decided = 0;
        state.Status = null;
        state.Reviews = [];
        Changed?.Invoke();

        try
        {
            var settings = await _settings.GetSettingsAsync();
            var sources = Ready(kind, settings);

            if (sources.Count == 0 || !sources[0].IsMatcher)
            {
                var matchers = Sources(kind).Where(source => source.IsMatcher).ToList();

                throw new InvalidOperationException(
                    matchers.Count switch
                    {
                        0 => "This tab has no sources yet.",
                        1 => matchers[0].NotReady(settings) ?? "This tab's source isn't ready.",
                        _ => $"Add a {string.Join(" or ", matchers.Select(source => source.Name))} API key in Settings, under Connections."
                    });
            }

            var rules = settings.MetadataRules.For(kind);
            var locked = Locked(kind);

            if (kind == MetadataKind.Music)
            {
                var (albums, later) = await ScanMusicAsync(state, settings, rules, locked, cancellationToken);

                state.Reviews = Screened(kind, albums, state);
                state.FinishedUtc = DateTime.UtcNow;

                // MusicBrainz is asked again for what it didn't answer, after the check, so its results can be used meanwhile.
                _ = CatchUpMusicAsync(later, rules);

                return;
            }

            if (kind == MetadataKind.Books)
            {
                state.Reviews = Screened(kind, await ScanBooksAsync(state, settings, rules, locked, sources, cancellationToken), state);
                state.FinishedUtc = DateTime.UtcNow;

                return;
            }

            var items =
                (await ItemsAsync(kind))
                    .Where(item => item.Path.Length > 0 && !IsLocked(item.Path, locked))
                    .ToList();

            // Shows first: their episodes are looked up by the ids found for them.
            var parents = items.Where(item => item.Level != MetadataLevel.Episode).ToList();
            var episodes = items.Where(item => item.Level == MetadataLevel.Episode).ToList();
            var shows = parents.Where(item => item.Level == MetadataLevel.Series).ToDictionary(item => item.Id);
            var contexts = new ConcurrentDictionary<string, Task<SeriesContext>>();
            var files = episodes.ToLookup(item => item.SeriesId, item => item.Path);
            var numbering = new NumberingRun(this, settings, cancellationToken);

            state.Total = items.Count;
            Changed?.Invoke();

            var reviews = new ConcurrentBag<MetadataReview>();

            void Complete()
            {
                lock (state)
                {
                    state.Complete++;
                }
            }

            await EachAsync(state, parents, cancellationToken, async (item, token) =>
            {
                var fields = MetadataFields.For(kind, item.Level);
                // An id picked by hand, else the folder's own when the server's disagrees.
                var picked = ChosenFor(kind, item.Path) ?? FolderIds.Disagreeing(item);

                if (picked is null && MetadataPlanner.Needed(item, rules, fields).Count == 0)
                {
                    Complete();

                    return;
                }

                var (review, ids) = await ReviewAsync(item, rules, fields, sources, settings, picked, token);

                if (item.Level == MetadataLevel.Series)
                {
                    contexts[item.Id] = Task.FromResult(new SeriesContext(ids, review.Match));
                }

                if (review.Changes.Count > 0 || review.Match == MetadataMatch.None || review.Problem is not null)
                {
                    reviews.Add(review);
                }
                else
                {
                    Complete();
                }
            });

            await EachAsync(state, episodes, cancellationToken, async (episode, token) =>
            {
                NumberedEpisode? numbered = null;

                if (shows.TryGetValue(episode.SeriesId, out var show))
                {
                    (episode, numbered) = await NumberAsync(episode, show, numbering, () => ContextOf(show), () => Task.FromResult<IReadOnlyList<string>>([.. files[show.Id]]));
                }

                // One file with several episodes has one set of details for
                // all of them, so it's left alone unless they're another's.
                if (numbered?.IsSeveral == true || episode.IsMultiEpisode && numbered is null)
                {
                    Complete();

                    return;
                }

                // A film kept among the episodes: offered a move to Movies instead.
                if (numbered?.Episode is null && await FilmReviewAsync(episode, settings, token) is { } film)
                {
                    reviews.Add(film);

                    return;
                }

                if (!IsWanted(episode, numbered, rules))
                {
                    Complete();

                    return;
                }

                // An episode of a show that isn't found (or isn't listed) is left
                // out: the show's own card says it wasn't found.
                if (show is null)
                {
                    return;
                }

                var context = await ContextOf(show);

                if (context.Match == MetadataMatch.None)
                {
                    return;
                }

                if (await EpisodeReviewAsync(episode, numbered, context, rules, sources, settings, token) is { } review)
                {
                    reviews.Add(review);
                }
                else
                {
                    Complete();
                }

                Task<SeriesContext> ContextOf(MetadataItem of) =>
                    contexts.GetOrAdd(of.Id, _ => ContextAsync(of, rules, sources, settings, ChosenFor(kind, of.Path) ?? FolderIds.Disagreeing(of), token));
            });

            state.Reviews = Screened(
                kind,
                reviews
                    .Select(Blocked)
                    .OrderBy(review => review.Match)
                    .ThenBy(review => review.Item.Level == MetadataLevel.Episode ? review.Item.SeriesName : review.Item.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(review => review.Item.Season)
                    .ThenBy(review => review.Item.Episode),
                state);

            state.FinishedUtc = DateTime.UtcNow;
        }
        catch (OperationCanceledException)
        {
            state.Error = "Stopped.";
        }
        catch (InvalidOperationException exception)
        {
            state.Error = exception.Message;
        }
        catch (Exception exception)
        {
            AppLog.Warn("Metadata check failed.", exception);
            state.Error = $"The check failed: {exception.Message}";
        }
        finally
        {
            state.Running = false;
            state.Status = null;
            Remember(kind);
            Changed?.Invoke();
        }
    }

    /// <summary>A show's ids for looking its episodes up, and how sure the show's match is.</summary>
    private sealed record SeriesContext(List<string> Ids, MetadataMatch Match);

    private async Task EachAsync(
        MetadataScanState state,
        IReadOnlyList<MetadataItem> items,
        CancellationToken cancellationToken,
        Func<MetadataItem, CancellationToken, Task> look)
    {
        await Parallel.ForEachAsync(
            items,
            new ParallelOptions { MaxDegreeOfParallelism = LookupsAtOnce, CancellationToken = cancellationToken },
            async (item, token) =>
            {
                await look(item, token);

                lock (state)
                {
                    state.Done++;
                }

                if (state.Done % 10 == 0)
                {
                    Changed?.Invoke();
                }
            });
    }

    /// <summary>
    /// A show the scan didn't look up (it had everything): its own ids do,
    /// when it has TVDB's or TMDB's; otherwise it's looked up for them.
    /// </summary>
    private static async Task<SeriesContext> ContextAsync(
        MetadataItem show,
        MetadataKindRules rules,
        IReadOnlyList<IMetadataSource> sources,
        SimplifiarrSettings settings,
        string? chosenId,
        CancellationToken cancellationToken)
    {
        var ids = show.Get(MetadataFields.Ids).ToList();

        if (chosenId is null && (MetadataIds.Get(ids, "tvdb").Length > 0 || MetadataIds.Get(ids, "tmdb").Length > 0))
        {
            return new SeriesContext(ids, MetadataMatch.Exact);
        }

        var (review, found) = await ReviewAsync(show, rules, MetadataFields.Series, sources, settings, chosenId, cancellationToken);

        return new SeriesContext(found, review.Match);
    }

    /// <summary>What would change on one episode; null when nothing would. Never surer than its show.</summary>
    private static async Task<MetadataReview?> EpisodeReviewAsync(
        MetadataItem episode,
        NumberedEpisode? numbered,
        SeriesContext context,
        MetadataKindRules rules,
        IReadOnlyList<IMetadataSource> sources,
        SimplifiarrSettings settings,
        CancellationToken cancellationToken)
    {
        episode.SeriesIds = context.Ids;

        var (review, _) = await ReviewAsync(episode, rules, MetadataFields.Episode, sources, settings, null, cancellationToken);

        if (numbered?.All.Count > 1)
        {
            review = await SeveralAsync(review, numbered, rules, sources, settings, cancellationToken);
        }

        if (numbered?.Episode is not null)
        {
            review = Numbered(review, numbered, rules);
        }

        // Specials are often missing from the sources: not worth listing.
        if (review.Changes.Count == 0 && review.Problem is null && (review.Match != MetadataMatch.None || episode.Season == 0))
        {
            return null;
        }

        if (review.Problem is not null)
        {
            // Never surer than its show, whatever else needs a look.
            return context.Match == MetadataMatch.Unsure && review.Match != MetadataMatch.None ? With(review, MetadataMatch.Unsure, $"Its show's match is a guess. {review.Problem}") : review;
        }

        if (review.Match == MetadataMatch.None)
        {
            if (episode.EpisodeCode.Length == 0)
            {
                return With(
                    review,
                    MetadataMatch.None,
                    numbered is { Why.Length: > 0 }
                        ? $"{numbered.Why} Type its season and episode in with Edit..."
                        : "Jellyfin has no season and episode for it, and its file name doesn't say which it is. Type them in with Edit...");
            }

            var names = string.Join(" or ", sources.Where(source => source.IsMatcher).Select(source => source.Name));

            return With(
                review,
                MetadataMatch.None,
                $"{names} has no {episode.EpisodeCode} for this show." +
                (sources.Any(source => source.Name == TvdbSource.SourceName)
                    ? string.Empty
                    : " TMDB sometimes numbers seasons differently from Sonarr; with a TVDB key (Settings, Connections) episodes are matched the way Sonarr numbers them."));
        }

        // Never surer than its show, nor than its own file name and details say.
        var doubts = new List<string>();

        if (context.Match == MetadataMatch.Unsure)
        {
            doubts.Add("Its show's match is a guess.");
        }

        if (numbered is { Episode: null, Why.Length: > 0 })
        {
            doubts.Add(numbered.Why);
        }
        else if (numbered is null && !MetadataPlanner.FileNameHasEpisode(episode))
        {
            doubts.Add($"Its file name doesn't say it's {episode.EpisodeCode}, so check Jellyfin numbered it right (a film kept in the show's folder gets numbered this way).");
        }

        // Once it's worked out which episode it is (or it was found by the day
        // it aired, having no number), what it has now proves nothing.
        if (numbered?.Episode is null &&
            episode.EpisodeCode.Length > 0 &&
            review.Found.FirstOrDefault(found => found.Source == review.MatchSource) is { } matched &&
            MetadataPlanner.EpisodeDoubt(episode, matched) is { } doubt)
        {
            doubts.Add(doubt);
        }

        return doubts.Count == 0 ? review : With(review, MetadataMatch.Unsure, string.Join(" ", doubts));

        static MetadataReview With(MetadataReview review, MetadataMatch match, string problem) =>
            new()
            {
                Item = review.Item,
                Match = match,
                FoundAs = review.FoundAs,
                Link = review.Link,
                MatchSource = review.MatchSource,
                Changes = review.Changes,
                Problem = problem,
                Found = review.Found
            };
    }

    /// <summary>
    /// An episode whose file name doesn't say which episode it is, and that
    /// TMDB knows as a film (or that has a year in its name): a film kept in
    /// the show's folder. Null when it doesn't look like one.
    /// </summary>
    /// <summary>
    /// A film or episode whose .nfo name is taken by something that isn't
    /// details (a release's notes) can't be changed at all, so it isn't
    /// offered as a sure fix: it's held back with why, and the nightly run
    /// stops trying it again and again.
    /// </summary>
    public static MetadataReview Blocked(MetadataReview review)
    {
        if (review.Changes.Count == 0 || review.Film is not null || review.Item.Kind is not (MetadataKind.Movies or MetadataKind.Tv) || review.Item.Path.Length == 0)
        {
            return review;
        }

        string? problem;

        _ = review.Item.Level switch
        {
            MetadataLevel.Series => TvNfoWriter.SeriesNfoPath(review.Item.Path, out problem),
            MetadataLevel.Episode => TvNfoWriter.EpisodeNfoPath(review.Item.Path, out problem),
            _ => MovieNfoWriter.PathFor(review.Item.Path, out problem)
        };

        if (problem is null)
        {
            return review;
        }

        return new MetadataReview
        {
            Item = review.Item,
            Match = MetadataMatch.Unsure,
            FoundAs = review.FoundAs,
            Link = review.Link,
            MatchSource = review.MatchSource,
            Changes = review.Changes,
            Problem = $"Can't be fixed yet. {problem.Replace(", so it was left alone", string.Empty)} Then check again.",
            Found = review.Found,
            MatchId = review.MatchId
        };
    }

    private async Task<MetadataReview?> FilmReviewAsync(MetadataItem episode, SimplifiarrSettings settings, CancellationToken cancellationToken)
    {
        if (MetadataPlanner.FileNameHasEpisode(episode) || IsNotAFilm(episode.Path))
        {
            return null;
        }

        var (title, year, alternative) = FilmInShowFolder.Guess(Path.GetFileNameWithoutExtension(episode.Path));
        var films = _sources.FirstOrDefault(source => source.Kind == MetadataKind.Movies && source.IsMatcher && source.NotReady(settings) is null);
        MetadataFound? found = null;

        if (films is not null)
        {
            foreach (var query in new[] { title, alternative }.OfType<string>().Where(query => query.Length > 0).Distinct())
            {
                MetadataFound? result;

                try
                {
                    result = await films.LookupAsync(
                        new MetadataItem { Id = episode.Id, Kind = MetadataKind.Movies, Name = query, Year = year, Path = string.Empty },
                        [],
                        settings,
                        null,
                        cancellationToken);
                }
                catch (InvalidOperationException)
                {
                    break;
                }

                if (result is { Match: not MetadataMatch.None })
                {
                    found = result;

                    break;
                }
            }
        }

        // Not a film TMDB knows, and nothing in the name says film: an odd episode.
        if (found is null && year is null)
        {
            return null;
        }

        var folder =
            found?.Values.GetValueOrDefault(MetadataFields.Title)?.FirstOrDefault() is { } foundTitle
                ? FilmInShowFolder.FolderName(foundTitle, int.TryParse(found.Values.GetValueOrDefault(MetadataFields.Year)?.FirstOrDefault(), out var foundYear) ? foundYear : year)
                : FilmInShowFolder.FolderName(title, year);

        var (target, problem) = FilmInShowFolder.Target(episode.Path, folder, settings.DriveProfiles);

        return new MetadataReview
        {
            Item = episode,
            Match = found?.Match ?? MetadataMatch.Unsure,
            FoundAs = found?.FoundAs ?? string.Empty,
            Link = found?.Link ?? string.Empty,
            MatchSource = found?.Source ?? string.Empty,
            Film = new MetadataFilm(folder, target, problem)
        };
    }

    public async Task<(bool Done, string Message)> MoveToMoviesAsync(MetadataReview review)
    {
        var film = review.Film;
        var source = review.Item.Path;

        if (film?.Target is not { } target)
        {
            return (false, film?.Problem ?? "It isn't a film to move.");
        }

        if (!File.Exists(source))
        {
            return (false, "Its file isn't where Jellyfin says it is any more.");
        }

        if (File.Exists(target))
        {
            return (false, $"{target} is already there.");
        }

        if (!string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase))
        {
            return (false, "The Movies library is on another drive; moving there would mean copying, so it was left where it is.");
        }

        // Moving on one drive keeps hardlinks (and the torrent's own name for
        // it), but a torrent that uses this very path would lose its file.
        var seeding = await SeedingCheck.CreateAsync(_torrents);

        if (seeding.TorrentAt(source) is { } torrent)
        {
            return (false, $"The torrent \"{torrent}\" seeds from this very file, so moving it would stop the seeding. It was left where it is.");
        }

        var folder = Path.GetDirectoryName(target)!;
        var moves = FilmInShowFolder.FilesOf(source).Select(file => new MetadataUndoMove { From = file, To = Path.Combine(folder, Path.GetFileName(file)) }).ToList();

        if (moves.FirstOrDefault(move => File.Exists(move.To)) is { } taken)
        {
            return (false, $"{taken.To} is already there.");
        }

        var done = new List<MetadataUndoMove>();

        try
        {
            Directory.CreateDirectory(folder);

            foreach (var move in moves)
            {
                File.Move(move.From, move.To);
                done.Add(move);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Half a move is worse than none: put back what went.
            foreach (var move in done)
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

            DeleteIfEmpty(folder);

            return (false, $"It couldn't be moved ({exception.Message}), so it was left where it was.");
        }

        var undo = new MetadataUndo
        {
            Kind = review.Item.Kind,
            ItemId = review.Item.Id,
            Name = $"{film.FolderName} (from {review.Item.SeriesName})",
            Fields = [MetadataFields.Moved],
            Moves = done
        };

        await SaveUndoAsync(undo);

        var note = string.Empty;

        try
        {
            await _jellyfin.ReportMovedAsync(done.Select(move => (move.From, move.To)).ToList());
        }
        catch (InvalidOperationException)
        {
            note = " Jellyfin will see it at its next library scan.";
        }

        var message = $"Moved {Path.GetFileName(source)} to {folder}.{note}";

        await _history.AddRecordAsync(
            new HistoryRecord
            {
                ActionType = HistoryActionType.MetadataFixed,
                FileName = Path.GetFileName(source),
                DownloadPath = source,
                LibraryPath = target,
                Success = true,
                Message = message
            });

        var state = State(review.Item.Kind);

        lock (state)
        {
            state.Reviews.RemoveAll(existing => existing.Item.Id == review.Item.Id);
        }

        Changed?.Invoke();

        return (true, message);
    }

    private static void DeleteIfEmpty(string folder)
    {
        try
        {
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string ChosenFile => Path.Combine(_resultsFolder, "metadata-chosen.json");

    private readonly object _chosenSync = new();

    /// <summary>The id picked by hand for a film or show ("tvdb:12345"), or null.</summary>
    private string? ChosenFor(MetadataKind kind, string path)
    {
        if (kind is not (MetadataKind.Tv or MetadataKind.Movies) || path.Length == 0)
        {
            return null;
        }

        lock (_chosenSync)
        {
            return (JsonFileStore.Load<Dictionary<string, string>>(ChosenFile) ?? []).GetValueOrDefault($"{kind}|{path.ToLowerInvariant()}");
        }
    }

    private void Choose(MetadataKind kind, string path, string id)
    {
        lock (_chosenSync)
        {
            var chosen = JsonFileStore.Load<Dictionary<string, string>>(ChosenFile) ?? [];
            chosen[$"{kind}|{path.ToLowerInvariant()}"] = id;
            JsonFileStore.Save(ChosenFile, chosen, indented: true);
        }
    }

    private string NotFilmsFile => Path.Combine(_resultsFolder, "metadata-not-films.json");

    private readonly object _notFilmsSync = new();

    private bool IsNotAFilm(string path)
    {
        lock (_notFilmsSync)
        {
            return (JsonFileStore.Load<List<string>>(NotFilmsFile) ?? []).Contains(path, StringComparer.OrdinalIgnoreCase);
        }
    }

    public async Task<MetadataReview> NotAFilmAsync(MetadataReview review)
    {
        lock (_notFilmsSync)
        {
            var list = JsonFileStore.Load<List<string>>(NotFilmsFile) ?? [];

            if (!list.Contains(review.Item.Path, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(review.Item.Path);
                JsonFileStore.Save(NotFilmsFile, list, indented: true);
            }
        }

        return await RecheckAsync(MetadataKind.Tv, review.Item.Id, null);
    }

    public async Task<MetadataReview> RecheckAsync(MetadataKind kind, string itemId, string? chosenId, bool edited = false)
    {
        // Matched or edited by hand: that's what it goes by from now on.
        if (kind == MetadataKind.Music && (edited || chosenId is not null))
        {
            _freshStart.Settle(itemId);
        }

        try
        {
            var review = await RecheckOneAsync(kind, itemId, chosenId);

            // Edited by hand and still not found: it's yours now, and isn't
            // listed again until its files change.
            if (edited && StillNotFound(review))
            {
                _decisions.RecordItem(kind, review, MetadataDecisionKind.Edited);

                var state = State(kind);

                lock (state)
                {
                    state.Reviews.RemoveAll(existing => existing.Item.Id == itemId);
                }

                Changed?.Invoke();
            }

            return review;
        }
        finally
        {
            Remember(kind);
        }
    }

    public async Task<MetadataReview> CheckAgainAsync(MetadataKind kind, string itemId)
    {
        FreshLookups.Begin();

        return await RecheckAsync(kind, itemId, null);
    }

    /// <summary>Puts an item's new review where its old one was on the list; null takes it off.</summary>
    private static void Relist(MetadataScanState state, string itemId, MetadataReview? review)
    {
        var index = state.Reviews.FindIndex(existing => existing.Item.Id == itemId);

        state.Reviews.RemoveAll(existing => existing.Item.Id == itemId);

        if (review is not null)
        {
            state.Reviews.Insert(index >= 0 ? index : state.Reviews.Count, review);
        }
    }

    private async Task<MetadataReview> RecheckOneAsync(MetadataKind kind, string itemId, string? chosenId)
    {
        if (kind == MetadataKind.Music)
        {
            return await RecheckMusicAsync(itemId, chosenId);
        }

        if (kind == MetadataKind.Books)
        {
            return await RecheckBookAsync(itemId, chosenId);
        }

        var settings = await _settings.GetSettingsAsync();
        var item = await ItemAsync(itemId, kind) ?? throw new InvalidOperationException("Jellyfin doesn't have this item any more.");
        var rules = settings.MetadataRules.For(kind);
        var sources = Ready(kind, settings);

        MetadataReview review;
        var episodes = new List<MetadataReview>();

        if (item.Level == MetadataLevel.Episode)
        {
            var show = await ItemAsync(item.SeriesId, kind) ?? throw new InvalidOperationException("Jellyfin doesn't have this episode's show any more.");
            var context = await ContextAsync(show, rules, sources, settings, ChosenFor(kind, show.Path) ?? FolderIds.Disagreeing(show), CancellationToken.None);

            (item, var numbered) = await NumberAsync(item, show, new NumberingRun(this, settings, CancellationToken.None), () => Task.FromResult(context), async () => [.. (await EpisodesToEditAsync(show.Id)).Select(other => other.Path)]);

            item.SeriesIds = context.Ids;

            review =
                (numbered?.Episode is null ? null : await EpisodeReviewAsync(item, numbered, context, rules, sources, settings, CancellationToken.None))
                ?? (await ReviewAsync(item, rules, MetadataFields.Episode, sources, settings, null, CancellationToken.None)).Review;
        }
        else
        {
            // An id picked by hand is remembered: later checks use it too.
            if (chosenId?.Contains(MetadataFields.IdSeparator) == true)
            {
                Choose(kind, item.Path, chosenId);
            }

            chosenId ??= ChosenFor(kind, item.Path) ?? FolderIds.Disagreeing(item);

            (review, var ids) = await ReviewAsync(item, rules, MetadataFields.For(kind, item.Level), sources, settings, chosenId, CancellationToken.None);

            // A show matched again: its episodes are looked up again by the new match.
            if (item.Level == MetadataLevel.Series && review.Match != MetadataMatch.None)
            {
                var context = new SeriesContext(ids, review.Match);
                var locked = Locked(kind);
                var numbering = new NumberingRun(this, settings, CancellationToken.None);
                var all = (await _jellyfin.GetMetadataItemsAsync("Episode", item.Id)).Select(element => JellyfinMetadataMap.FromJellyfin(element, kind)).ToList();

                foreach (var entry in all)
                {
                    var episode = entry;

                    if (episode.Id.Length == 0 ||
                        episode.Path.Length == 0 ||
                        IsLocked(episode.Path, locked))
                    {
                        continue;
                    }

                    (episode, var numbered) = await NumberAsync(episode, item, numbering, () => Task.FromResult(context), () => Task.FromResult<IReadOnlyList<string>>([.. all.Select(other => other.Path)]));

                    if (numbered?.IsSeveral == true || episode.IsMultiEpisode && numbered is null)
                    {
                        continue;
                    }

                    if (numbered?.Episode is null && await FilmReviewAsync(episode, settings, CancellationToken.None) is { } film)
                    {
                        episodes.Add(film);

                        continue;
                    }

                    if (!IsWanted(episode, numbered, rules))
                    {
                        continue;
                    }

                    if (await EpisodeReviewAsync(episode, numbered, context, rules, sources, settings, CancellationToken.None) is { } found)
                    {
                        episodes.Add(found);
                    }
                }
            }
        }

        review = Blocked(review);

        var state = State(kind);

        // Found, with nothing left to change: off the list, as in a whole check.
        var listed = review.Changes.Count > 0 || review.Match == MetadataMatch.None || review.Problem is not null || review.Film is not null;

        lock (state)
        {
            Relist(state, itemId, listed ? _decisions.Screen(kind, review) : null);

            if (item.Level == MetadataLevel.Series && review.Match != MetadataMatch.None)
            {
                state.Reviews.RemoveAll(existing => existing.Item.Level == MetadataLevel.Episode && existing.Item.SeriesId == itemId);
                state.Reviews.AddRange(episodes.Select(Blocked).Select(episode => _decisions.Screen(kind, episode)).OfType<MetadataReview>());
            }
        }

        Changed?.Invoke();

        return review;
    }

    private async Task<MetadataItem?> ItemAsync(string itemId, MetadataKind kind)
    {
        if (string.IsNullOrWhiteSpace(itemId) || await _jellyfin.GetItemJsonAsync(itemId) is not { } json)
        {
            return null;
        }

        using var document = System.Text.Json.JsonDocument.Parse(json);

        return JellyfinMetadataMap.FromJellyfin(document.RootElement, kind);
    }

    private static bool IsLocked(string path, IReadOnlyList<string> locked) =>
        locked.Any(entry => string.Equals(entry, path, StringComparison.OrdinalIgnoreCase) || PathContainment.IsPathUnderRoot(path, entry));

    private List<IMetadataSource> Ready(MetadataKind kind, SimplifiarrSettings settings) =>
        Sources(kind).Where(source => source.NotReady(settings) is null).ToList();

    private async Task<List<MetadataItem>> ItemsAsync(MetadataKind kind)
    {
        string[] types =
            kind switch
            {
                MetadataKind.Movies => ["Movie"],
                MetadataKind.Tv => ["Series", "Episode"],
                _ => throw new InvalidOperationException("This tab isn't ready yet.")
            };

        var items = new List<MetadataItem>();

        foreach (var type in types)
        {
            items.AddRange(
                (await _jellyfin.GetMetadataItemsAsync(type))
                    .Select(element => JellyfinMetadataMap.FromJellyfin(element, kind))
                    .Where(item => item.Id.Length > 0 && !GameFiles.IsGame(item.Path)));
        }

        return items;
    }

    /// <summary>What would change on one item, and every id known for it by the end.</summary>
    private static async Task<(MetadataReview Review, List<string> Ids)> ReviewAsync(
        MetadataItem item,
        MetadataKindRules rules,
        IReadOnlyList<MetadataField> fields,
        IReadOnlyList<IMetadataSource> sources,
        SimplifiarrSettings settings,
        string? chosenId,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? localIds = null)
    {
        // A film's or show's id picked by hand ("tvdb:12345") stands in for
        // the ids it has, which may be another title's: the site it's from
        // is asked first, and the others only by the ids that one gives.
        var byId = item.Kind is MetadataKind.Tv or MetadataKind.Movies && item.Level != MetadataLevel.Episode && chosenId?.Contains(MetadataFields.IdSeparator) == true;
        // An episode whose details are another's has every field looked up anew, by none of the ids it has.
        var replace = item.Known?.Replace == true;
        var needed = MetadataPlanner.Needed(item, rules, fields, chosen: byId || replace).Select(field => field.Key).ToHashSet();
        var found = new List<MetadataFound>();
        var ids = byId ? [chosenId!] : replace ? [] : item.Get(MetadataFields.Ids).ToList();

        if (item.Known is { TvdbId.Length: > 0 } known && MetadataIds.Get(ids, "tvdb").Length == 0)
        {
            ids.Add(MetadataIds.Make("tvdb", known.TvdbId));
        }

        // Its own ids, found locally, fill in any it hasn't, so it's looked
        // up by id rather than by name: a folder's "[tvdbid-81189]", the
        // ISBN inside a book's EPUB.
        if (!byId)
        {
            foreach (var id in localIds ?? FolderIds.For(item))
            {
                if (MetadataIds.Get(ids, id.Split(MetadataFields.IdSeparator)[0]).Length == 0)
                {
                    ids.Add(id);
                }
            }
        }

        // A book is asked about by its likely title and author, when its own are messy.
        var asked = BookGuess.ForLookup(item);
        var matched = false;
        var firstMatcher = true;

        if (byId)
        {
            var site = chosenId!.Split(MetadataFields.IdSeparator)[0].Replace("slug", string.Empty);

            sources = sources.OrderBy(source => source.IsMatcher && string.Equals(source.Name, site, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();
            chosenId = null;
        }

        try
        {
            foreach (var source in sources)
            {
                // Other sources look the title up by the ids a matcher found,
                // and a picture-only one only when a picture is wanted.
                if (!source.IsMatcher && (!matched || !source.Provides.Any(needed.Contains)))
                {
                    continue;
                }

                // A backup is asked only when nothing before it found the title.
                if (source.IsBackup && matched)
                {
                    continue;
                }

                // With an id picked by hand, a later matcher only looks it up
                // by an id of its own (or IMDb's), never by name.
                if (byId && source.IsMatcher && !firstMatcher &&
                    MetadataIds.Get(ids, source.Name.ToLowerInvariant()).Length == 0 &&
                    MetadataIds.Get(ids, "imdb").Length == 0)
                {
                    continue;
                }

                // An id picked by hand is the first matcher's.
                // A book's sources each take the ids that are theirs (an ISBN is everyone's).
                var chosen = source.IsMatcher && (firstMatcher || item.Kind == MetadataKind.Books) ? chosenId : null;

                if (source.IsMatcher)
                {
                    firstMatcher = false;
                }

                var result = await source.LookupAsync(asked, ids, settings, chosen, cancellationToken);

                if (result is null)
                {
                    continue;
                }

                found.Add(result);

                if (result.Match != MetadataMatch.None)
                {
                    matched = true;
                    result.Chosen = byId || replace;

                    // Later sources look the title up by the ids found so far.
                    ids.AddRange(result.Values.GetValueOrDefault(MetadataFields.Ids) ?? []);
                }
            }
        }
        catch (InvalidOperationException exception)
        {
            return (new MetadataReview { Item = item, Match = MetadataMatch.None, Problem = exception.Message }, ids);
        }

        // A book's own title often names its series ("Pier Tales 2: Title"):
        // that stands in when the site that found it gives none, or no number.
        if (item.Kind == MetadataKind.Books &&
            found.FirstOrDefault(result => result.Match != MetadataMatch.None) is { } first &&
            (BookSeriesText.FromTitle(asked.Get(MetadataFields.Title).FirstOrDefault()) ?? BookSeriesText.FromTitle(item.Get(MetadataFields.Title).FirstOrDefault())) is { } own &&
            !found.Any(result => result.Match != MetadataMatch.None && BookSeriesText.Parse(result.Values.GetValueOrDefault(MetadataFields.BookSeries)?.FirstOrDefault()).Index is not null))
        {
            first.Values[MetadataFields.BookSeries] = [BookSeriesText.Field(own.Name, own.Index)!];
        }

        return (MetadataPlanner.Plan(item, rules, fields, sources.Select(source => source.Name).ToList(), found), ids);
    }

    public async Task<MetadataApplyResult> ApplyAsync(MetadataKind kind, IReadOnlyList<MetadataApply> items)
    {
        var fixedCount = 0;
        var problems = new List<string>();
        var state = State(kind);

        foreach (var (review, fields) in items)
        {
            var changes = review.Changes.Where(change => fields.Contains(change.Field)).ToList();

            if (changes.Count == 0)
            {
                continue;
            }

            if (review.Questions.Count > 0)
            {
                problems.Add($"{review.Item.DisplayName}: say whether its tracks lined up by number are the same tracks first.");

                continue;
            }

            var (undo, itemProblems) =
                kind switch
                {
                    MetadataKind.Music => await ApplyMusicAsync(review, changes),
                    MetadataKind.Books => await ApplyBookAsync(review, changes),
                    _ => await ApplyOneAsync(kind, review.Item, changes)
                };

            if (undo.Files.Count > 0 || undo.ServerItemJson is not null || undo.ServerImages.Count > 0 || undo.Tags.Count > 0 || undo.Moves.Count > 0 || undo.CalibreId is not null)
            {
                await SaveUndoAsync(undo);
            }

            problems.AddRange(itemProblems.Select(problem => $"{review.Item.DisplayName}: {problem}"));

            if (itemProblems.Count == 0)
            {
                fixedCount++;

                if (kind == MetadataKind.Music)
                {
                    _freshStart.Settle(review.Item.Path);
                }

                // Remembered: offered again, it didn't stick. What was left
                // unticked was said no to.
                foreach (var change in review.Changes)
                {
                    _decisions.Record(kind, review.Item, change, fields.Contains(change.Field) ? MetadataDecisionKind.Applied : MetadataDecisionKind.Declined);
                }
            }

            await _history.AddRecordAsync(
                new HistoryRecord
                {
                    ActionType = HistoryActionType.MetadataFixed,
                    FileName = review.Item.DisplayName,
                    LibraryPath = review.Item.Path,
                    Success = itemProblems.Count == 0,
                    Message =
                        $"{review.Item.DisplayName}: {string.Join(", ", changes.Select(change => Label(kind, change.Field)))} from {string.Join(", ", changes.Select(change => change.Source).Distinct())}" +
                        (itemProblems.Count > 0 ? $". {string.Join(" ", itemProblems)}" : ".")
                });

            // What was applied is no longer waiting.
            lock (state)
            {
                var left = review.Changes.Where(change => !fields.Contains(change.Field) || itemProblems.Count > 0).ToList();

                state.Reviews.RemoveAll(existing => existing.Item.Id == review.Item.Id);

                // Gone from disk (moved or removed since): offering it again would fail again, every night.
                var gone = review.Item.Path.Length > 0 && !File.Exists(review.Item.Path) && !Directory.Exists(review.Item.Path);

                // An album whose discs were put in one folder isn't where its card says: the next check finds it there.
                if (left.Count > 0 && !gone && (review.DiscMoves.Count == 0 || Directory.Exists(review.Item.Path)))
                {
                    state.Reviews.Add(new MetadataReview
                    {
                        Item = review.Item,
                        Match = review.Match,
                        FoundAs = review.FoundAs,
                        Link = review.Link,
                        MatchSource = review.MatchSource,
                        Changes = left,
                        Problem = review.Problem,
                        Found = review.Found,
                        Album = review.Album
                    });
                }
            }
        }

        Remember(kind);
        Changed?.Invoke();

        return new MetadataApplyResult(fixedCount, problems);
    }

    private async Task<(MetadataUndo Undo, List<string> Problems)> ApplyOneAsync(MetadataKind kind, MetadataItem item, List<MetadataChange> changes)
    {
        var undo = new MetadataUndo
        {
            Kind = kind,
            ItemId = item.Id,
            Name = item.DisplayName,
            Fields = changes.Select(change => change.Field).ToList()
        };

        var problems = new List<string>();

        if (item.Level == MetadataLevel.Series ? !Directory.Exists(item.Path) : !File.Exists(item.Path))
        {
            problems.Add(item.Level == MetadataLevel.Series ? "its folder isn't where Jellyfin says it is." : "its file isn't where Jellyfin says it is.");

            return (undo, problems);
        }

        var text = changes.Where(change => !IsPicture(change.Field)).ToList();

        // Where its .nfo goes. When that can't be written (the name is taken
        // by a release's notes), nothing is changed at all: the files and
        // Jellyfin would otherwise disagree.
        string? problem;

        var nfo =
            item.Level switch
            {
                MetadataLevel.Series => TvNfoWriter.SeriesNfoPath(item.Path, out problem),
                MetadataLevel.Episode => TvNfoWriter.EpisodeNfoPath(item.Path, out problem),
                _ => MovieNfoWriter.PathFor(item.Path, out problem)
            };

        if (nfo is null)
        {
            problems.Add($"{problem} Nothing was changed.");

            return (undo, problems);
        }

        // 1. The .nfo beside it.
        if (text.Count > 0)
        {
            try
            {
                var old = File.Exists(nfo) ? await File.ReadAllTextAsync(nfo) : null;

                var written =
                    item.Level switch
                    {
                        MetadataLevel.Series => TvNfoWriter.WriteSeries(old, text),
                        MetadataLevel.Episode => TvNfoWriter.WriteEpisode(old, text, item),
                        _ => MovieNfoWriter.Write(old, text)
                    };

                undo.Files.Add(new MetadataUndoFile { Path = nfo, OldText = old });

                await WriteTextAsync(nfo, written);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                problems.Add($"the .nfo couldn't be written ({exception.Message}). Nothing was changed.");

                return (undo, problems);
            }
        }

        // 2. Pictures: saved beside it, then given to Jellyfin.
        foreach (var change in changes.Where(change => IsPicture(change.Field)))
        {
            var url = change.New.FirstOrDefault();

            if (url is null)
            {
                continue;
            }

            try
            {
                var (bytes, type) = await FetchPictureAsync(change.New);
                var extension = PictureExtension(type);
                var name = change.Field == MetadataFields.Backdrop ? "fanart" : "poster";

                var path =
                    item.Level switch
                    {
                        MetadataLevel.Series => TvNfoWriter.SeriesPicturePath(item.Path, name, extension),
                        MetadataLevel.Episode => TvNfoWriter.EpisodeThumbPath(item.Path, extension),
                        _ => MovieNfoWriter.PicturePath(item.Path, name, extension)
                    };

                var record = new MetadataUndoFile { Path = path };

                if (File.Exists(path))
                {
                    Directory.CreateDirectory(_undoFolder);
                    record.Backup = Path.Combine(_undoFolder, $"{undo.Id}-{Path.GetFileName(path)}");
                    File.Copy(path, record.Backup, overwrite: true);
                }

                undo.Files.Add(record);
                await File.WriteAllBytesAsync(path, bytes);

                var imageType = change.Field == MetadataFields.Backdrop ? "Backdrop" : "Primary";

                await _jellyfin.SetPosterAsync(item.Id, bytes, type, imageType);
                undo.ServerImages.Add(imageType);
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException or HttpRequestException or TaskCanceledException)
            {
                problems.Add($"the {Label(kind, change.Field).ToLowerInvariant()} couldn't be saved ({exception.Message}).");
            }
        }

        // 3. Jellyfin's own copy, so it shows now.
        if (text.Count > 0)
        {
            try
            {
                var json = await _jellyfin.GetItemJsonAsync(item.Id);

                if (json is null)
                {
                    problems.Add("Jellyfin doesn't have it any more.");
                }
                else
                {
                    undo.ServerItemJson = json;
                    await _jellyfin.UpdateItemAsync(item.Id, JellyfinMetadataMap.Apply(json, text));
                }
            }
            catch (InvalidOperationException exception)
            {
                problems.Add($"Jellyfin wasn't updated ({exception.Message}). It reads the .nfo at its next library scan.");
            }
        }

        return (undo, problems);
    }

    /// <summary>The file extension (with its dot) for a picture's type, such as "image/jpeg".</summary>
    public static string PictureExtension(string type) =>
        type switch { "image/png" => ".png", "image/webp" => ".webp", _ => ".jpg" };

    /// <summary>The first of a picture's addresses that can be fetched: the others are what to fall back on.</summary>
    private async Task<(byte[] Bytes, string Type)> FetchPictureAsync(IEnumerable<string> urls)
    {
        Exception? last = null;

        foreach (var url in urls.Where(url => !string.IsNullOrWhiteSpace(url)))
        {
            try
            {
                return await FetchPictureAsync(url);
            }
            catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or TaskCanceledException)
            {
                last = exception;
            }
        }

        throw last is InvalidOperationException ? last : new InvalidOperationException(last?.Message ?? "there's no picture to fetch", last);
    }

    private async Task<(byte[] Bytes, string Type)> FetchPictureAsync(string url)
    {
        // OMDb's Poster API is saved without its key; it's added only here.
        if (OmdbSource.IsPosterApi(url))
        {
            url = OmdbSource.WithKey(url, (await _settings.GetSettingsAsync()).OmdbApiKey);
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        {
            throw new InvalidOperationException("its address isn't a web address");
        }

        using var response = await _httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"{uri.Host} answered {(int)response.StatusCode}");
        }

        var bytes = await PosterService.ReadLimitedAsync(await response.Content.ReadAsStreamAsync());

        return (bytes, PosterService.ImageType(bytes) ?? throw new InvalidOperationException("what came back isn't a picture"));
    }

    public async Task<(bool Done, string Message)> UndoAsync(string undoId)
    {
        MetadataUndo? undo;

        lock (_undoSync)
        {
            undo = LoadUndos().FirstOrDefault(entry => entry.Id == undoId);
        }

        if (undo is null)
        {
            return (false, "That change isn't in the list any more.");
        }

        var problems = new List<string>();

        await UndoTagsAsync(undo, problems);
        await UndoBookAsync(undo, problems);

        // A film moved to Movies goes back into the show's folder.
        foreach (var move in undo.Moves)
        {
            try
            {
                if (File.Exists(move.From))
                {
                    problems.Add($"{Path.GetFileName(move.From)} is back in its old place already, so it was left.");
                }
                else if (File.Exists(move.To))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(move.From)!);
                    File.Move(move.To, move.From);
                    _tagTarget.Moved([(move.To, move.From)]);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{Path.GetFileName(move.To)} couldn't be moved back ({exception.Message}).");
            }
        }

        if (undo.Moves.Count > 0)
        {
            // The folders they were moved into, a disc folder before its album's.
            // and the artist and Sort folders above them, when nothing else is in them.
            foreach (var folder in undo.Moves.Select(move => Path.GetDirectoryName(move.To)!).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(folder => folder.Length))
            {
                var emptied = folder;

                for (var up = 0; up < 3 && emptied is not null && Directory.Exists(emptied) && !Directory.EnumerateFileSystemEntries(emptied).Any(); up++)
                {
                    DeleteIfEmpty(emptied);
                    emptied = Path.GetDirectoryName(emptied);

                    // Never a drive's own folder.
                    if (emptied is null || Path.GetPathRoot(emptied) == emptied)
                    {
                        break;
                    }
                }
            }

            try
            {
                await _jellyfin.ReportMovedAsync(undo.Moves.Select(move => (move.To, move.From)).ToList());
            }
            catch (InvalidOperationException)
            {
            }
        }

        foreach (var file in undo.Files)
        {
            try
            {
                if (file.OldText is not null)
                {
                    await WriteTextAsync(file.Path, file.OldText);
                }
                else if (file.Backup is not null)
                {
                    File.Copy(file.Backup, file.Path, overwrite: true);
                    File.Delete(file.Backup);
                }
                else if (File.Exists(file.Path))
                {
                    File.Delete(file.Path);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{Path.GetFileName(file.Path)} couldn't be put back ({exception.Message}).");
            }
        }

        try
        {
            if (undo.ServerItemJson is not null)
            {
                await _jellyfin.UpdateItemAsync(undo.ItemId, undo.ServerItemJson);
            }

            // A picture that was added where there was none is taken away again.
            foreach (var imageType in undo.ServerImages)
            {
                var file =
                    undo.Files.FirstOrDefault(entry =>
                        imageType == "Primary"
                            ? Path.GetFileNameWithoutExtension(entry.Path).EndsWith("poster", StringComparison.OrdinalIgnoreCase) ||
                              Path.GetFileNameWithoutExtension(entry.Path).EndsWith("-thumb", StringComparison.OrdinalIgnoreCase)
                            : Path.GetFileNameWithoutExtension(entry.Path).EndsWith("fanart", StringComparison.OrdinalIgnoreCase));

                if (file?.Backup is null)
                {
                    await _jellyfin.DeleteImageAsync(undo.ItemId, imageType, imageType == "Backdrop" ? await LastBackdropAsync(undo.ItemId) : 0);
                }
            }
        }
        catch (InvalidOperationException exception)
        {
            problems.Add($"Jellyfin wasn't put back ({exception.Message}).");
        }

        await _storeLock.WaitAsync();

        try
        {
            lock (_undoSync)
            {
                var kept = LoadUndos();
                kept.RemoveAll(entry => entry.Id == undoId);
                JsonFileStore.Save(_undoFile, kept);
            }
        }
        finally
        {
            _storeLock.Release();
        }

        var message =
            problems.Count == 0
                ? $"{undo.Name} is back as it was."
                : $"{undo.Name} is partly back: {string.Join(" ", problems)}";

        await _history.AddRecordAsync(
            new HistoryRecord
            {
                ActionType = HistoryActionType.MetadataUndone,
                FileName = undo.Name,
                Success = problems.Count == 0,
                Message = message
            });

        Changed?.Invoke();

        return (problems.Count == 0, message);
    }

    private async Task<int> LastBackdropAsync(string itemId)
    {
        using var document = System.Text.Json.JsonDocument.Parse(await _jellyfin.GetItemJsonAsync(itemId) ?? "{}");

        return document.RootElement.TryGetProperty("BackdropImageTags", out var tags) && tags.ValueKind == System.Text.Json.JsonValueKind.Array
            ? Math.Max(0, tags.GetArrayLength() - 1)
            : 0;
    }

    public IReadOnlyList<MetadataDecision> Decisions(MetadataKind kind) =>
        _decisions.For(kind);

    public void KeepAlbumArtist(IReadOnlyList<string> folders, string artist)
    {
        foreach (var folder in folders)
        {
            _decisions.RecordTyped(MetadataKind.Music, folder, Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)), MetadataFields.AlbumArtist, [artist]);
        }

        Changed?.Invoke();
    }

    public void Forget(MetadataKind kind, string decisionId)
    {
        if (_decisions.Forget(decisionId))
        {
            Changed?.Invoke();
        }
    }

    public bool ResetMusicHistory(bool unlock = false)
    {
        var state = State(MetadataKind.Music);

        lock (state)
        {
            if (state.Running)
            {
                return false;
            }

            StopMusicCatchUp();

            state.Reviews = [];
            state.FinishedUtc = null;
            state.Error = null;
            state.CatchUpNote = null;
            state.Complete = 0;
            state.Seeding = 0;
            state.Decided = 0;
        }

        var forgotten = _decisions.ForgetAll(MetadataKind.Music);
        _trackAnswers.Clear();
        _freshStart.Begin();

        if (unlock)
        {
            var all = LoadLocked();

            if (all.Remove(MetadataKind.Music.ToString()))
            {
                JsonFileStore.Save(_lockedFile, all, indented: true);
            }
        }

        lock (_resultsSync)
        {
            FileRemoval.Delete(ResultsFile(MetadataKind.Music));
        }

        AppLog.Info($"Music metadata history reset: {forgotten:N0} decision(s) forgotten.");
        Changed?.Invoke();

        return true;
    }

    /// <summary>The reviews still worth offering; the rest are counted as decided.</summary>
    private List<MetadataReview> Screened(MetadataKind kind, IEnumerable<MetadataReview> reviews, MetadataScanState state)
    {
        var kept = new List<MetadataReview>();

        foreach (var review in reviews)
        {
            if (_decisions.Screen(kind, review) is { } left)
            {
                kept.Add(left);
            }
            else
            {
                lock (state)
                {
                    state.Decided++;
                }
            }
        }

        return kept;
    }

    public IReadOnlyList<string> Locked(MetadataKind kind) =>
        LoadLocked().GetValueOrDefault(kind.ToString()) ?? [];

    public void Lock(MetadataKind kind, string path)
    {
        var all = LoadLocked();
        var list = all.GetValueOrDefault(kind.ToString()) ?? [];

        if (!list.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(path);
        }

        all[kind.ToString()] = list;
        JsonFileStore.Save(_lockedFile, all, indented: true);

        var state = State(kind);

        lock (state)
        {
            state.Reviews.RemoveAll(review => IsLocked(review.Item.Path, [path]));
        }

        Remember(kind);
        Changed?.Invoke();
    }

    public void Unlock(MetadataKind kind, string path)
    {
        var all = LoadLocked();

        if (all.TryGetValue(kind.ToString(), out var list))
        {
            list.RemoveAll(entry => string.Equals(entry, path, StringComparison.OrdinalIgnoreCase));
            JsonFileStore.Save(_lockedFile, all, indented: true);
        }

        Changed?.Invoke();
    }

    public IReadOnlyList<MetadataUndo> Undos(MetadataKind kind)
    {
        lock (_undoSync)
        {
            return LoadUndos().Where(undo => undo.Kind == kind).OrderByDescending(undo => undo.AppliedUtc).ToList();
        }
    }

    private Dictionary<string, List<string>> LoadLocked() =>
        JsonFileStore.Load<Dictionary<string, List<string>>>(_lockedFile) ?? [];

    /// <summary>The undo list; only used under <see cref="_undoSync"/>.</summary>
    private List<MetadataUndo> LoadUndos() =>
        _undos ??= JsonFileStore.Load<List<MetadataUndo>>(_undoFile) ?? [];

    private async Task SaveUndoAsync(MetadataUndo undo)
    {
        await _storeLock.WaitAsync();

        try
        {
            lock (_undoSync)
            {
                var undos = LoadUndos();
                undos.Add(undo);

                // The oldest of this tab's go, with any pictures kept for them.
                var sameTab = undos.Where(entry => entry.Kind == undo.Kind && !entry.SavedFixes).OrderBy(entry => entry.AppliedUtc).ToList();

                foreach (var old in sameTab.Take(Math.Max(0, sameTab.Count - UndosKept)))
                {
                    foreach (var backup in old.Files.Select(file => file.Backup).OfType<string>())
                    {
                        FileRemoval.Delete(backup);
                    }

                    undos.Remove(old);
                }

                JsonFileStore.Save(_undoFile, undos);
            }
        }
        finally
        {
            _storeLock.Release();
        }
    }

    private static async Task WriteTextAsync(string path, string text) =>
        await File.WriteAllTextAsync(path, text, new System.Text.UTF8Encoding(false));

    private static bool IsPicture(string field) =>
        field is MetadataFields.Poster or MetadataFields.Backdrop or MetadataFields.Thumb;

    public static string Label(MetadataKind kind, string field) =>
        field == MetadataFields.Moved
            ? "Moved to Movies"
            : field == MetadataFields.DiscFolders
            ? "Discs in one folder"
            : MetadataFields.For(kind).FirstOrDefault(entry => entry.Key == field)?.Label ?? field;
}
