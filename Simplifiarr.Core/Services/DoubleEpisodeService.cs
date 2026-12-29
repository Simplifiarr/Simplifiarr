using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Double episodes: a video that holds two episodes while its name, and so
/// Sonarr, says one. Every later file of the season is then often one off
/// as well, and Jellyfin shows the wrong titles.
///
/// Looking goes by length and changes nothing. A fix corrects the matches
/// in Sonarr for the one file you confirmed and those that move up with it,
/// then has Sonarr rename them when its Rename Episodes is on. That setting
/// is never changed here, and nothing is ever deleted or downloaded.
/// </summary>
public interface IDoubleEpisodeService
{
    /// <summary>What the last look found; null before the first.</summary>
    DoubleEpisodesResult? Last { get; }

    /// <summary>Looks at every show in Sonarr. Changes nothing.</summary>
    Task<DoubleEpisodesResult> FindAsync();

    /// <summary>
    /// Makes the changes of this option, provided they are still exactly
    /// what it would take. Otherwise nothing is changed.
    /// </summary>
    /// <param name="along">
    /// By version id, whether that copy's files are renamed along. One not
    /// named here goes by what was worked out for it; where nothing could
    /// be, the fix isn't made.
    /// </param>
    Task<DoubleEpisodeOutcome> FixAsync(DoubleEpisode file, DoubleEpisodeOption option, IReadOnlyDictionary<string, bool>? along = null);

    /// <summary>Has Sonarr rename a season's files whose names give other episodes than it has.</summary>
    Task<DoubleEpisodeOutcome> RenameAsync(OldEpisodeNames season);

    /// <summary>Remembers that a long file is one episode, or forgets it again.</summary>
    void Keep(DoubleEpisode file, bool one);

    /// <summary>Undoes the fix with this History record.</summary>
    Task<DoubleEpisodeOutcome> UndoAsync(Guid recordId);
}

public sealed class DoubleEpisodeService : IDoubleEpisodeService
{
    private const string RenamesAreOff =
        "Rename Episodes is off in Sonarr, so the files keep their names and Jellyfin, which goes by those, doesn't show the change yet. " +
        "Once you've turned it on there, press Rename files on the Double episodes page.";

    private readonly ISonarrMatchClient _sonarr;
    private readonly ISettingsService _settings;
    private readonly ITorrentClient _torrents;
    private readonly IJellyfinClient _jellyfin;
    private readonly IHistoryService _history;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _cachePath = AppPaths.DataFile("double-episodes.json");
    private readonly string _keptPath = AppPaths.DataFile("double-episodes-kept.json");
    private readonly HashSet<string> _kept;

    public DoubleEpisodeService(
        ISonarrMatchClient sonarr,
        ISettingsService settings,
        ITorrentClient torrents,
        IJellyfinClient jellyfin,
        IHistoryService history)
    {
        _sonarr = sonarr;
        _settings = settings;
        _torrents = torrents;
        _jellyfin = jellyfin;
        _history = history;

        Last = JsonFileStore.Load<DoubleEpisodesResult>(_cachePath);
        _kept = JsonFileStore.Load<HashSet<string>>(_keptPath) ?? [];
    }

    public DoubleEpisodesResult? Last { get; private set; }

    public Func<string, bool> FileExists { get; set; } = File.Exists;

    public Func<string, Task<TimeSpan?>> LengthOf { get; set; } = VideoLength.ReadAsync;

    // ---------------------------------------------------------------- find

    public async Task<DoubleEpisodesResult> FindAsync()
    {
        await _gate.WaitAsync();

        try
        {
            var result = await LookAsync();

            Show(result);

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<DoubleEpisodesResult> LookAsync()
    {
        var result = new DoubleEpisodesResult { SonarrIsSetUp = await _sonarr.IsSetUpAsync() };

        if (!result.SonarrIsSetUp)
        {
            return result;
        }

        try
        {
            result.SonarrRenames = await _sonarr.RenamesEpisodesAsync();

            foreach (var (id, _, _) in await _sonarr.GetShowsAsync())
            {
                if (await _sonarr.GetShowAsync(id) is not { } show)
                {
                    continue;
                }

                result.ShowsChecked++;

                if (show.Files.All(file => file.Length is null))
                {
                    result.NoLengths.Add(show.Title);
                }

                await AddShowAsync(result, show);
            }
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            // What was read so far still counts; the rest waits for the next look.
            result.Problems.Add($"Sonarr stopped answering after {result.ShowsChecked} show(s): {exception.Message}");
        }

        return result;
    }

    private async Task AddShowAsync(DoubleEpisodesResult result, SonarrMatchShow show)
    {
        foreach (var file in DoubleEpisodePlanner.Find(show))
        {
            var options = new List<DoubleEpisodeOption>();

            foreach (var option in file.Options)
            {
                options.Add(await WithVersionsAsync(show, file, option));
            }

            result.Found.Add(file with { Kept = _kept.Contains(file.Key), Options = options });
        }

        result.OldNames.AddRange(DoubleEpisodePlanner.FindOldNames(show));
    }

    private async Task<DoubleEpisodeOption> WithVersionsAsync(SonarrMatchShow show, DoubleEpisode file, DoubleEpisodeOption option)
    {
        var settings = await _settings.GetSettingsAsync();

        FfprobeLocator.Configure(settings.FfprobePath);

        var libraries =
            settings.ProfilesFor(null)
                .Select(profile => profile.TvLibraryPath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        return await EpisodeVersionFinder.AddVersionsAsync(show, file, option, libraries, LengthOf);
    }

    private void Show(DoubleEpisodesResult result)
    {
        Last = result;
        JsonFileStore.Save(_cachePath, result);
    }

    // After a change only its own show needs another look.
    private async Task LookAgainAsync(int seriesId)
    {
        if (Last is not { } last)
        {
            return;
        }

        try
        {
            var result = new DoubleEpisodesResult
            {
                CheckedUtc = last.CheckedUtc,
                SonarrIsSetUp = last.SonarrIsSetUp,
                SonarrRenames = await _sonarr.RenamesEpisodesAsync(),
                ShowsChecked = last.ShowsChecked,
                NoLengths = last.NoLengths,
                Problems = last.Problems,
                Found = last.Found.Where(file => file.SeriesId != seriesId).ToList(),
                OldNames = last.OldNames.Where(season => season.SeriesId != seriesId).ToList()
            };

            if (await _sonarr.GetShowAsync(seriesId) is { } show)
            {
                await AddShowAsync(result, show);
            }

            result.Found = [.. result.Found.OrderBy(file => file.Show, StringComparer.OrdinalIgnoreCase)];
            result.OldNames = [.. result.OldNames.OrderBy(season => season.Show, StringComparer.OrdinalIgnoreCase)];

            Show(result);
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            AppLog.Warn("Couldn't look at a show again after changing it; the next look does.", exception);
        }
    }

    public void Keep(DoubleEpisode file, bool one)
    {
        lock (_kept)
        {
            _ = one ? _kept.Add(file.Key) : _kept.Remove(file.Key);
            JsonFileStore.Save(_keptPath, _kept);
        }

        if (Last is { } last)
        {
            last.Found = last.Found.Select(other => other.Key == file.Key ? other with { Kept = one } : other).ToList();
            JsonFileStore.Save(_cachePath, last);
        }
    }

    // ----------------------------------------------------------------- fix

    public async Task<DoubleEpisodeOutcome> FixAsync(DoubleEpisode file, DoubleEpisodeOption option, IReadOnlyDictionary<string, bool>? along = null)
    {
        await _gate.WaitAsync();

        try
        {
            var show = await _sonarr.GetShowAsync(file.SeriesId);

            var planned =
                show is null
                    ? null
                    : DoubleEpisodePlanner.Find(show)
                        .Where(other => other.RelativePath == file.RelativePath && other.SizeBytes == file.SizeBytes)
                        .SelectMany(other => other.Options)
                        .FirstOrDefault(other => other.Key == option.Key);

            if (show is not null && planned is not null)
            {
                planned = await WithVersionsAsync(show, file, planned);
            }

            if (show is null || planned is null || planned.VersionsKey != option.VersionsKey)
            {
                await LookAgainAsync(file.SeriesId);

                return new(false, $"{file.Show} has changed since this was worked out, so nothing was changed. The list is up to date again.");
            }

            var moving = new List<EpisodeRename>();

            foreach (var version in planned.Versions)
            {
                var moves = along is not null && along.TryGetValue(version.Id, out var chosen) ? chosen : version.State switch
                {
                    EpisodeVersionState.Moves => true,
                    EpisodeVersionState.Stays => false,
                    _ => (bool?)null
                };

                if (moves is null || (moves == true && version.Renames.Count == 0))
                {
                    return new(false, $"Nothing was changed: first say what to do with the copy {version.Example} belongs to.");
                }

                if (moves == true)
                {
                    moving.AddRange(version.Renames);
                }
            }

            var outcome =
                await ChangeAsync(
                    show,
                    file.Season,
                    planned.Changes,
                    EpisodeVersionFinder.WithExtras(moving),
                    $"{file.Show}: {option.Label} are now matched to one file" +
                    (planned.Changes.Count > 1 ? $", and {planned.Changes.Count - 1} later file(s) moved up by one." : ".") +
                    (moving.Count > 0 ? $" {moving.Count} file(s) of its other copies got the same numbers." : string.Empty),
                    HistoryActionType.DoubleEpisodeFixed,
                    undoOf: null);

            await LookAgainAsync(file.SeriesId);

            return outcome;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<DoubleEpisodeOutcome> ChangeAsync(
        SonarrMatchShow show,
        int season,
        IReadOnlyList<DoubleEpisodeChange> changes,
        IReadOnlyList<EpisodeRename> copies,
        string done,
        HistoryActionType action,
        Guid? undoOf)
    {
        // Sonarr would take a file it can't see for deleted.
        if (show.Files.Where(file => changes.Any(change => change.RelativePath == file.RelativePath)).Select(file => file.Path).FirstOrDefault(path => !FileExists(path)) is { } gone)
        {
            return new(false, $"{gone} isn't there, so nothing was changed. Is its drive on?");
        }

        if (await WhyNotCopiesAsync(show, changes, copies) is { } why)
        {
            return new(false, $"Nothing was changed: {why}");
        }

        // The other copies first: they can be put back for certain if one
        // of them, or Sonarr, doesn't go along.
        if (EpisodeVersionFinder.Rename(copies) is { } refused)
        {
            return new(false, $"Nothing was changed in Sonarr, because of the other copies: {refused}");
        }

        var problem = await MatchOrThrowAsync();

        if (problem is not null && copies.Count > 0)
        {
            problem += EpisodeVersionFinder.Rename(EpisodeVersionFinder.Backwards(copies)) is { } stuck
                ? $" The other copies couldn't get their names back: {stuck}"
                : " The other copies have their old names again.";
        }

        await _history.AddRecordAsync(
            new HistoryRecord
            {
                ActionType = action,
                FileName = show.Title,
                LibraryPath = show.Folder,
                Success = problem is null,
                Message =
                    (problem ?? done) +
                    (problem is null ? " " + string.Join(" ", changes.Select(change => $"{change.RelativePath}: {change.Before} became {change.After}.")) +
                                        string.Concat(copies.Select(copy => $" {copy.Path} became {Path.GetFileName(copy.NewPath)}.")) : string.Empty),
                DoubleEpisode = problem is null && undoOf is null ? new DoubleEpisodeFix(show.Id, show.Title, season, changes) { Renamed = copies } : null,
                UndoOf = problem is null ? undoOf : null
            });

        if (problem is not null)
        {
            return new(false, problem);
        }

        var renamed = await RenameFilesAsync(show.Id, show.Folder, season, changes.Select(change => change.RelativePath).ToList());

        if (copies.Count > 0)
        {
            await TellJellyfinAsync([.. copies.Select(copy => Path.GetDirectoryName(copy.Path)!).Distinct(StringComparer.OrdinalIgnoreCase)]);
        }

        return new(renamed.Succeeded, $"{done} {renamed.Message}");

        // Copies already have their new names by now, so this may not throw.
        async Task<string?> MatchOrThrowAsync()
        {
            try
            {
                return await MatchAsync(show, season, changes);
            }
            catch (Exception exception) when (IsConnectionProblem(exception))
            {
                return $"Sonarr stopped answering while {show.Title} was being changed. Look at the show there before you try again: {exception.Message}";
            }
        }
    }

    /// <summary>Copies only change together with Sonarr's own, or the season would be split in Jellyfin.</summary>
    private async Task<string?> WhyNotCopiesAsync(SonarrMatchShow show, IReadOnlyList<DoubleEpisodeChange> changes, IReadOnlyList<EpisodeRename> copies)
    {
        if (copies.Count == 0)
        {
            return null;
        }

        return !await _sonarr.RenamesEpisodesAsync()
            ? "this show has other copies that have to be renamed along, and Rename Episodes is off in Sonarr. Turn it on there under Settings > Media Management, then try again."
            : await WhyNotRenameAsync(
                [.. copies.Select(copy => copy.Path), .. show.Files.Where(file => changes.Any(change => change.RelativePath == file.RelativePath)).Select(file => file.Path)]);
    }

    /// <summary>Null when Sonarr has every file at its new episodes; otherwise what happened instead.</summary>
    private async Task<string?> MatchAsync(SonarrMatchShow show, int season, IReadOnlyList<DoubleEpisodeChange> changes)
    {
        var wanted = changes.ToDictionary(change => change.RelativePath, change => change.AfterIds, StringComparer.OrdinalIgnoreCase);

        var answer = await SetAsync(show, season, wanted);

        try
        {
            return answer == SonarrChange.Unknown ? NotSure() : await CheckAsync(answer == SonarrChange.Done);
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            AppLog.Warn("Sonarr stopped answering while its matches were being changed.", exception);

            return NotSure();
        }

        string NotSure() =>
            $"Sonarr hasn't said whether it finished changing {show.Title}. Look at the show there, then look for double episodes again. Nothing was renamed.";

        // Sonarr calls the job completed even when it couldn't do a file.
        async Task<string?> CheckAsync(bool done)
        {
            var now = await _sonarr.GetShowAsync(show.Id);

            if (done && now is not null && IsMatched(now, wanted))
            {
                return null;
            }

            var before = changes.ToDictionary(change => change.RelativePath, change => change.BeforeIds, StringComparer.OrdinalIgnoreCase);

            if (now is not null && IsMatched(now, before))
            {
                return $"Sonarr didn't make the change to {show.Title}, so everything is as it was. This needs Sonarr 4; its log says more.";
            }

            // Half done would leave episodes without their file: put it all back.
            if (now is not null)
            {
                await SetAsync(now, season, before);
                now = await _sonarr.GetShowAsync(show.Id);
            }

            return now is not null && IsMatched(now, before)
                ? $"Sonarr couldn't change every file of {show.Title}, so the matches were put back as they were. Its log says why."
                : $"Sonarr changed only some files of {show.Title} and couldn't put them back. Check season {season} there, under Manage Episodes. No file was renamed or deleted.";
        }
    }

    private async Task<SonarrChange> SetAsync(SonarrMatchShow show, int season, IReadOnlyDictionary<string, IReadOnlyList<int>> episodesByPath)
    {
        var files =
            show.Files
                .Where(file => episodesByPath.ContainsKey(file.RelativePath))
                .ToDictionary(file => file.Id, file => episodesByPath[file.RelativePath]);

        return files.Count == episodesByPath.Count ? await _sonarr.SetMatchesAsync(show.Id, season, files) : SonarrChange.Failed;
    }

    private static bool IsMatched(SonarrMatchShow show, IReadOnlyDictionary<string, IReadOnlyList<int>> episodesByPath)
    {
        var held = show.Episodes.ToLookup(episode => episode.FileId, episode => episode.Id);

        return episodesByPath.All(entry =>
            show.Files.FirstOrDefault(file => string.Equals(file.RelativePath, entry.Key, StringComparison.OrdinalIgnoreCase)) is { } file &&
            held[file.Id].ToHashSet().SetEquals(entry.Value));
    }

    // -------------------------------------------------------------- rename

    public async Task<DoubleEpisodeOutcome> RenameAsync(OldEpisodeNames season)
    {
        await _gate.WaitAsync();

        try
        {
            if (await _sonarr.GetShowAsync(season.SeriesId) is not { } show)
            {
                return new(false, $"{season.Show} is no longer in Sonarr.");
            }

            // Only what still is out of step, and was shown.
            var shown = season.Files.ToHashSet();

            var files =
                DoubleEpisodePlanner.FindOldNames(show)
                    .Where(other => other.Season == season.Season)
                    .SelectMany(other => other.Files)
                    .Where(shown.Contains)
                    .Select(file => file.RelativePath)
                    .ToList();

            var outcome =
                files.Count == 0
                    ? new DoubleEpisodeOutcome(false, "These files have changed in Sonarr since. The list is up to date again.")
                    : await RenameFilesAsync(show.Id, show.Folder, season.Season, files);

            await LookAgainAsync(season.SeriesId);

            return outcome with { Message = $"{season.Show}: {outcome.Message}" };
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<DoubleEpisodeOutcome> RenameFilesAsync(int seriesId, string folder, int season, IReadOnlyCollection<string> relativePaths)
    {
        try
        {
            // The new ids: a changed match gives a file another one.
            var show = await _sonarr.GetShowAsync(seriesId);
            var files = (show?.Files ?? []).Where(file => relativePaths.Contains(file.RelativePath, StringComparer.OrdinalIgnoreCase)).ToList();

            if (!await _sonarr.RenamesEpisodesAsync())
            {
                // After an undo the old names fit again.
                return new(true, files.Any(file => DoubleEpisodePlanner.HasOldName(show!, file)) ? RenamesAreOff : "The file names already fit.");
            }

            if (await WhyNotRenameAsync([.. files.Select(file => file.Path)]) is { } why)
            {
                return new(false, $"The files weren't renamed: {why}");
            }

            var ids = files.Select(file => file.Id).ToHashSet();
            var first = await LeftAsync();
            var left = first;

            // A file can't take a name another still has, so Sonarr skips
            // it. Each round frees names for the next.
            while (left.Count > 0)
            {
                var answer = await _sonarr.RenameAsync(seriesId, left);

                if (answer == SonarrChange.Unknown)
                {
                    return new(false, "Sonarr hasn't said whether it finished renaming the files. Look at the show there in a while.");
                }

                var after = await LeftAsync();

                if (after.Count >= left.Count)
                {
                    break;
                }

                left = after;
            }

            if (first.Count > left.Count)
            {
                await TellJellyfinAsync([folder]);
            }

            return left.Count > 0
                ? new(false, $"Sonarr couldn't rename {left.Count} of {first.Count} file(s). Its log says why; Rename files tries again.")
                : first.Count > 0
                    ? new(true, $"Sonarr renamed {first.Count} file(s), and Jellyfin was asked to look at the show again. If a title is still wrong there, use Refresh metadata with \"Replace all metadata\" on the season.")
                    : new(true, "The file names already are what Sonarr would name them.");

            async Task<List<int>> LeftAsync() =>
                (await _sonarr.GetRenamesAsync(seriesId, season)).Select(rename => rename.FileId).Where(ids.Contains).ToList();
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            return new(false, $"Sonarr stopped answering before the files were renamed: {exception.Message}");
        }
    }

    /// <summary>
    /// A torrent that seeds from the library file itself would lose it. One
    /// that seeds from a download with its own name isn't touched.
    /// </summary>
    private async Task<string?> WhyNotRenameAsync(IReadOnlyList<string> files)
    {
        List<TorrentRecord>? torrents;

        try
        {
            torrents = await _torrents.TryGetTorrentsAsync();
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            torrents = null;
        }

        if (torrents is null)
        {
            return string.IsNullOrWhiteSpace((await _settings.GetSettingsAsync()).TorrentClientUrl)
                ? null
                : $"{_torrents.Name} didn't answer, so there's no telling whether a torrent seeds from them. Start it, then try again. If you don't use one, clear its address in Settings.";
        }

        var seeding = torrents.Select(torrent => torrent.ContentPath).Where(path => !string.IsNullOrWhiteSpace(path)).Select(Slashes).ToList();

        return files.FirstOrDefault(file => seeding.Any(path => IsIn(Slashes(file), path))) is { } seeded
            ? $"a torrent seeds straight from {seeded}, and would stop if its name changed."
            : null;

        static string Slashes(string path) => path.Replace('\\', '/').TrimEnd('/');

        static bool IsIn(string file, string path) =>
            file.Equals(path, StringComparison.OrdinalIgnoreCase) || file.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase);
    }

    private async Task TellJellyfinAsync(IReadOnlyList<string> folders)
    {
        var settings = await _settings.GetSettingsAsync();

        if (string.IsNullOrWhiteSpace(settings.JellyfinUrl) || string.IsNullOrWhiteSpace(settings.JellyfinApiKey))
        {
            return;
        }

        try
        {
            await _jellyfin.FoldersChangedAsync(folders);
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            AppLog.Warn("Couldn't tell Jellyfin about renamed episodes; its next scan finds them.", exception);
        }
    }

    // ---------------------------------------------------------------- undo

    public static bool CanUndo(HistoryRecord record, IReadOnlyList<HistoryRecord> history) =>
        record is { DoubleEpisode: not null, Success: true } && history.All(other => other.UndoOf != record.Id);

    public async Task<DoubleEpisodeOutcome> UndoAsync(Guid recordId)
    {
        await _gate.WaitAsync();

        try
        {
            var history = await _history.GetHistoryAsync();

            if (history.FirstOrDefault(record => record.Id == recordId) is not { DoubleEpisode: { } fix } record || !CanUndo(record, history))
            {
                return new(false, "This can't be undone any more.");
            }

            if (await _sonarr.GetShowAsync(fix.SeriesId) is not { } show)
            {
                return new(false, $"{fix.Show} is no longer in Sonarr.");
            }

            // The files may have other names by now, so they are found by what they hold.
            var held = show.Episodes.Where(episode => episode.FileId > 0).ToLookup(episode => episode.FileId, episode => episode.Id);
            var back = new List<DoubleEpisodeChange>();

            foreach (var change in fix.Changes)
            {
                if (show.Files.FirstOrDefault(file => held[file.Id].ToHashSet().SetEquals(change.AfterIds)) is not { } file)
                {
                    return new(false, $"{fix.Show} has changed in Sonarr since: no file there is matched to just {change.After}. Nothing was changed.");
                }

                back.Add(new(file.RelativePath, change.After, change.Before, change.AfterIds, change.BeforeIds));
            }

            // With renaming off the files would keep the fix's numbers while Sonarr goes back.
            if (!await _sonarr.RenamesEpisodesAsync() && back.Any(change => IsOutOfStep(show, change)))
            {
                return new(false, "Nothing was changed: Rename Episodes is off in Sonarr, so the files would keep the new numbers. Turn it on there under Settings > Media Management, then press Undo again.");
            }

            var outcome = await ChangeAsync(show, fix.Season, back, EpisodeVersionFinder.Backwards(fix.Renamed), $"{fix.Show}: the matches are back as they were.", HistoryActionType.DoubleEpisodeUndone, recordId);

            await LookAgainAsync(fix.SeriesId);

            return outcome;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsOutOfStep(SonarrMatchShow show, DoubleEpisodeChange change)
    {
        var numbers = show.Episodes.Where(episode => change.AfterIds.Contains(episode.Id)).Select(episode => episode.Number).ToList();

        return numbers.Count > 0 && DoubleEpisodePlanner.NumbersIn(change.RelativePath) is { } name && (name.First, name.Last) != (numbers.Min(), numbers.Max());
    }

    private static bool IsConnectionProblem(Exception exception) =>
        exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException;
}
