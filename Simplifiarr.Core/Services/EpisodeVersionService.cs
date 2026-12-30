using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services.Metadata;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>Puts the copies of an episode together so Jellyfin shows them as versions of one.</summary>
public interface IEpisodeVersionService
{
    EpisodeVersionsResult? Last { get; }

    /// <summary>Looks at every show in Sonarr. Changes nothing.</summary>
    Task<EpisodeVersionsResult> FindAsync();

    /// <summary>Renames a season's copies as shown, all of them or none.</summary>
    Task<EpisodeVersionsOutcome> FixAsync(SeasonVersions season);

    Task<EpisodeVersionsOutcome> UndoAsync(Guid recordId);
}

public sealed class EpisodeVersionService(
    ISonarrMatchClient sonarr,
    ISettingsService settings,
    ITorrentClient torrents,
    IJellyfinClient jellyfin,
    IHistoryService history) : IEpisodeVersionService
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public EpisodeVersionsResult? Last { get; private set; }

    public async Task<EpisodeVersionsResult> FindAsync()
    {
        await _gate.WaitAsync();

        try
        {
            var result = new EpisodeVersionsResult { SonarrIsSetUp = await sonarr.IsSetUpAsync() };

            if (result.SonarrIsSetUp)
            {
                try
                {
                    foreach (var (id, title, _) in await sonarr.GetShowsAsync())
                    {
                        if (await sonarr.GetShowAsync(id) is not { } show)
                        {
                            continue;
                        }

                        Look(result, show, title);
                        result.ShowsChecked++;
                    }
                }
                catch (Exception exception) when (IsConnectionProblem(exception))
                {
                    AppLog.Warn("Sonarr couldn't be asked about other copies of episodes.", exception);
                    result.Problems.Add($"Sonarr couldn't be asked about every show: {exception.Message}");
                }

                result.JellyfinVersion = await JellyfinVersionAsync();
            }

            return Last = result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void Look(EpisodeVersionsResult result, SonarrMatchShow show, string title)
    {
        if (!Directory.Exists(show.Folder))
        {
            return;
        }

        try
        {
            var (seasons, left) = EpisodeVersionPlanner.Plan(show, VideosIn(show.Folder), File.Exists);

            result.Seasons.AddRange(seasons);
            result.Left.AddRange(left);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            result.Problems.Add($"{title}'s folder couldn't be read: {exception.Message}");
        }
    }

    private static List<string> VideosIn(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(path => MovieNfoWriter.VideoExtensions.Contains(Path.GetExtension(path)))
            .ToList();

    private async Task<string?> JellyfinVersionAsync()
    {
        try
        {
            return await jellyfin.GetVersionAsync();
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            return null;
        }
    }

    public async Task<EpisodeVersionsOutcome> FixAsync(SeasonVersions season)
    {
        await _gate.WaitAsync();

        try
        {
            if (await sonarr.GetShowAsync(season.SeriesId) is not { } show || !Directory.Exists(show.Folder))
            {
                return new(false, $"{season.Show} isn't there any more. Nothing was changed.");
            }

            var (seasons, left) = EpisodeVersionPlanner.Plan(show, VideosIn(show.Folder), File.Exists);

            if (seasons.All(now => now.Key != season.Key))
            {
                Replace(season.SeriesId, seasons, show.Title, left);

                return new(false, $"{season.Show} has changed since this was worked out, so nothing was changed. The list is up to date again.");
            }

            if (await SeededAsync(season.Moves.Select(move => move.Path)) is { } why)
            {
                return new(false, $"Nothing was changed: {why}");
            }

            var renames = EpisodeVersionFinder.WithExtras(season.Moves.Select(move => new EpisodeRename(move.Path, move.NewPath)), renumbered: false);

            if (EpisodeVersionFinder.Rename(renames) is { } problem)
            {
                return new(false, $"Nothing was changed: {problem}");
            }

            RemoveEmpty(renames.Select(rename => rename.Path), show.Folder);

            var done = $"{season.Show}, season {season.Season}: {season.Moves.Count} other cop{(season.Moves.Count == 1 ? "y is" : "ies are")} now next to Sonarr's file, under the same name.";

            await history.AddRecordAsync(
                new HistoryRecord
                {
                    ActionType = HistoryActionType.EpisodeVersionsJoined,
                    FileName = season.Show,
                    LibraryPath = show.Folder,
                    Success = true,
                    Message = $"{done} " + string.Join(" ", season.Moves.Select(move => $"{move.Path} became {move.NewPath}.")),
                    EpisodeVersions = new EpisodeVersionsMoved(season.Show, season.Season, renames)
                });

            var told = await TellJellyfinAsync(renames);

            (seasons, left) = EpisodeVersionPlanner.Plan(show, VideosIn(show.Folder), File.Exists);
            Replace(season.SeriesId, seasons, show.Title, left);

            return new(true, told ? $"{done} Jellyfin was asked to look at them again." : $"{done} Scan the library in Jellyfin to see it there.");
        }
        catch (Exception exception) when (IsConnectionProblem(exception) || exception is IOException or UnauthorizedAccessException)
        {
            return new(false, $"{season.Show} couldn't be looked at: {exception.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public static bool CanUndo(HistoryRecord record, IReadOnlyList<HistoryRecord> all) =>
        record is { EpisodeVersions: not null, Success: true } && all.All(other => other.UndoOf != record.Id);

    public async Task<EpisodeVersionsOutcome> UndoAsync(Guid recordId)
    {
        await _gate.WaitAsync();

        try
        {
            var all = await history.GetHistoryAsync();

            if (all.FirstOrDefault(record => record.Id == recordId) is not { EpisodeVersions: { } moved } record || !CanUndo(record, all))
            {
                return new(false, "This can't be undone any more.");
            }

            var back = EpisodeVersionFinder.Backwards(moved.Renamed);

            if (await SeededAsync(back.Select(rename => rename.Path)) is { } why)
            {
                return new(false, $"Nothing was changed: {why}");
            }

            if (EpisodeVersionFinder.Rename(back) is { } problem)
            {
                return new(false, $"Nothing was changed: {problem}");
            }

            var done = $"{moved.Show}, season {moved.Season}: the other copies are back where they were, under their old names.";

            await history.AddRecordAsync(
                new HistoryRecord
                {
                    ActionType = HistoryActionType.EpisodeVersionsUndone,
                    FileName = moved.Show,
                    LibraryPath = record.LibraryPath,
                    Success = true,
                    Message = done,
                    UndoOf = recordId
                });

            await TellJellyfinAsync(back);

            return new(true, done);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Replace(int seriesId, List<SeasonVersions> seasons, string show, List<EpisodeVersionLeft> left)
    {
        if (Last is not { } last)
        {
            return;
        }

        last.Seasons = [.. last.Seasons.Where(other => other.SeriesId != seriesId).Concat(seasons).OrderBy(other => other.Show, StringComparer.OrdinalIgnoreCase).ThenBy(other => other.Season)];
        last.Left = [.. last.Left.Where(other => other.Show != show).Concat(left)];
    }

    /// <summary>Why the files can't be renamed: a torrent seeds from one of them. Null when none does.</summary>
    private async Task<string?> SeededAsync(IEnumerable<string> files)
    {
        List<TorrentRecord>? all;

        try
        {
            all = await torrents.TryGetTorrentsAsync();
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            all = null;
        }

        if (all is null)
        {
            return string.IsNullOrWhiteSpace((await settings.GetSettingsAsync()).TorrentClientUrl)
                ? null
                : $"{torrents.Name} didn't answer, so there's no telling whether a torrent seeds from them. Start it, then try again. If you don't use one, clear its address in Settings.";
        }

        var seeding = all.Select(torrent => torrent.ContentPath).Where(path => !string.IsNullOrWhiteSpace(path)).Select(Slashes).ToList();

        return files.FirstOrDefault(file => seeding.Any(path => Slashes(file).Equals(path, StringComparison.OrdinalIgnoreCase) || Slashes(file).StartsWith(path + "/", StringComparison.OrdinalIgnoreCase))) is { } seeded
            ? $"a torrent seeds straight from {seeded}, and would stop if its name changed."
            : null;

        static string Slashes(string path) => path.Replace('\\', '/').TrimEnd('/');
    }

    private async Task<bool> TellJellyfinAsync(IReadOnlyList<EpisodeRename> renames)
    {
        var saved = await settings.GetSettingsAsync();

        if (string.IsNullOrWhiteSpace(saved.JellyfinUrl) || string.IsNullOrWhiteSpace(saved.JellyfinApiKey))
        {
            return false;
        }

        try
        {
            await jellyfin.FoldersChangedAsync(
                renames.SelectMany(rename => new[] { rename.Path, rename.NewPath }).Select(path => Path.GetDirectoryName(path)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList());

            return true;
        }
        catch (Exception exception) when (IsConnectionProblem(exception))
        {
            AppLog.Warn("Couldn't tell Jellyfin about renamed episodes; its next scan finds them.", exception);

            return false;
        }
    }

    /// <summary>Folders the copies left behind with nothing at all in them.</summary>
    private static void RemoveEmpty(IEnumerable<string> moved, string show)
    {
        foreach (var folder in moved.Select(path => Path.GetDirectoryName(path)!).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!Path.TrimEndingDirectorySeparator(folder).Equals(Path.TrimEndingDirectorySeparator(show), StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                {
                    Directory.Delete(folder);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"Couldn't remove the empty folder '{folder}'.", exception);
            }
        }
    }

    private static bool IsConnectionProblem(Exception exception) =>
        exception is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException or UriFormatException;
}
