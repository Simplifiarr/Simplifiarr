using System.Diagnostics;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

public interface IMusicCleanupService
{
    event Action? Changed;

    MusicScanResult? Result { get; }

    bool IsBusy { get; }

    /// <summary>"Reading tags: 1,200 of 8,000" while a scan or check runs.</summary>
    string? Status { get; }

    /// <summary>Reads every music library and works out what's wrong.</summary>
    Task ScanAsync();

    /// <summary>
    /// Plays every track in these folders through ffmpeg (without sound)
    /// to find ones that are damaged part way through. Slow: about as long
    /// as it takes to read the files.
    /// </summary>
    Task DeepCheckAsync(IReadOnlyCollection<string>? folders = null);

    /// <summary>Moves a folder problem's files to where their tags say they belong.</summary>
    Task<string> TidyAsync(MusicIssue issue);

    /// <summary>
    /// Gives a track loose in the library its artist, album and title, then
    /// moves it into that Artist\Album folder. Returns what happened.
    /// </summary>
    Task<string> TagAndTidyAsync(MusicIssue issue, string path, MusicTags tags);

    /// <summary>
    /// Keeps one copy of an album and sends the others to Quarantine. When
    /// the copy kept is one Tidy couldn't move because the other was
    /// already there, it then takes that place.
    /// </summary>
    Task<string> KeepCopyAsync(MusicIssue issue, string keepFolder);

    /// <summary>
    /// Keeps one format of tracks that are there in two, and sends the
    /// other copies to Quarantine. A track whose copy to keep is gone since
    /// the scan is left alone.
    /// </summary>
    Task<string> KeepFormatAsync(MusicIssue issue, string format);

    /// <summary>
    /// What a track is by its sound (AcoustID, then MusicBrainz for the
    /// albums it's on), for a track whose tags say too little. Each answer
    /// is a full set of tags; Problem says why there are none.
    /// </summary>
    Task<(IReadOnlyList<MusicTags> Answers, string? Problem)> IdentifyAsync(string path) =>
        Task.FromResult<(IReadOnlyList<MusicTags>, string?)>(([], "Identifying by sound isn't available."));

    /// <summary>
    /// Tidies every one of these that can be tidied, and remembers each file
    /// it moved so <see cref="UndoTidyAllAsync"/> can put them back.
    /// </summary>
    Task<string> TidyAllAsync(IReadOnlyList<MusicIssue> issues) => Task.FromResult("Not available.");

    /// <summary>What the last Tidy all moved, or null when there's nothing to undo.</summary>
    MusicTidyBatch? LastTidyAll => null;

    /// <summary>Moves every file the last Tidy all moved back where it was.</summary>
    Task<string> UndoTidyAllAsync() => Task.FromResult("Nothing to undo.");

    /// <summary>Sends files to Quarantine (empty folders are just removed).</summary>
    Task<string> QuarantineAsync(MusicIssue issue, IReadOnlyCollection<string>? paths = null);

    /// <summary>Stops a deep check after the current track.</summary>
    void Stop();

    /// <summary>How tidying names albums and their disc folders.</summary>
    MusicLayout Layout => MusicLayout.Default;

    /// <summary>The MusicBrainz releases that best fit an album folder, best first.</summary>
    Task<IReadOnlyList<MusicMatch>> LookUpAsync(string albumFolder);

    /// <summary>Writes a match's tags to the folder's tracks. Seeding tracks are left alone.</summary>
    Task<string> WriteTagsAsync(string albumFolder, MusicMatch match);
}

public sealed class MusicCleanupService : IMusicCleanupService
{
    private readonly ISettingsService _settings;
    private readonly IQuarantineService _quarantine;
    private readonly IHistoryService _history;
    private readonly IMusicBrainzClient? _musicBrainz;
    private readonly ITorrentClient? _torrents;
    private readonly MusicTagTarget _tagTarget;

    private readonly SemaphoreSlim _busy = new(1, 1);
    private volatile bool _stop;

    public static string CacheFile => Path.Combine(AppPaths.DataDirectory, "music-tags.json");

    private readonly IArrPathService? _arr;
    private readonly IJellyfinClient? _jellyfin;

    /// <summary>How albums are named: Lidarr's naming, read at each scan.</summary>
    public MusicLayout Layout { get; private set; } = MusicLayout.Default;

    private readonly MusicListener? _listener;

    public MusicCleanupService(ISettingsService settings, IQuarantineService quarantine, IHistoryService history, IMusicBrainzClient? musicBrainz = null, ITorrentClient? torrents = null, IJellyfinClient? jellyfin = null, IArrPathService? arr = null, MusicListener? listener = null)
    {
        _listener = listener;
        _arr = arr;
        _jellyfin = jellyfin;
        _tagTarget = new MusicTagTarget(settings, jellyfin);
        _torrents = torrents;
        _settings = settings;
        _quarantine = quarantine;
        _history = history;
        _musicBrainz = musicBrainz;
    }

    private List<MusicTrack> TracksOf(string albumFolder) =>
        Result?.AllTracks.Where(track => string.Equals(MusicAnalyzer.AlbumFolder(track.Folder), albumFolder, StringComparison.OrdinalIgnoreCase)).ToList() ?? [];

    public async Task<IReadOnlyList<MusicMatch>> LookUpAsync(string albumFolder)
    {
        var tracks = TracksOf(albumFolder);

        if (_musicBrainz is null || tracks.Count == 0)
        {
            return [];
        }

        return await MusicAlbumLookup.FindAsync(_musicBrainz, tracks, albumFolder);
    }

    public async Task<string> WriteTagsAsync(string albumFolder, MusicMatch match)
    {
        var written = 0;
        var left = new List<string>();

        if (!match.FitsWholeFolder)
        {
            return $"Only {match.Tracks.Count} of the {match.Tracks.Count + match.Unmatched.Count} tracks are on that release, so nothing was written.";
        }

        var seeding = await SeedingCheck.CreateAsync(_torrents);

        var everything = Enum.GetValues<MusicTagParts>().Aggregate(MusicTagParts.None, (all, part) => all | part);
        var proposals = match.Tracks.Where(track => track.Changes.Count > 0).ToList();
        var problems = await _tagTarget.WriteAsync(proposals.Select(proposal => (proposal.Path, proposal.NewTags, everything)).ToList(), seeding);

        foreach (var proposal in proposals)
        {
            var problem = problems.GetValueOrDefault(proposal.Path);

            if (problem is null)
            {
                written++;

                if (Result?.AllTracks.FirstOrDefault(track => track.Path == proposal.Path) is { } track)
                {
                    track.Tags = proposal.NewTags;
                }
            }
            else
            {
                left.Add($"{Path.GetFileName(proposal.Path)}: {problem}");
            }
        }

        var message =
            $"Wrote MusicBrainz tags ({match.Release.Title}, {match.Release.Url}) to {written} track(s) in {albumFolder}" +
            (left.Count > 0 ? $"; left {left.Count}: {string.Join("; ", left.Take(3))}" : ".");

        await _history.AddRecordAsync(
            new HistoryRecord
            {
                ActionType = HistoryActionType.MusicTagged,
                FileName = Path.GetFileName(albumFolder),
                LibraryPath = albumFolder,
                Success = left.Count == 0,
                Message = message
            });

        if (Result is not null && left.Count == 0)
        {
            Result.Issues.RemoveAll(issue => issue.Kind == MusicIssueKind.Tags && string.Equals(issue.Folder, albumFolder, StringComparison.OrdinalIgnoreCase));
        }

        Changed?.Invoke();

        return message;
    }

    public event Action? Changed;

    public MusicScanResult? Result { get; private set; }

    public bool IsBusy { get; private set; }

    public string? Status { get; private set; }

    public void Stop() => _stop = true;

    public async Task ScanAsync()
    {
        if (!await _busy.WaitAsync(0))
        {
            return;
        }

        try
        {
            IsBusy = true;
            _stop = false;
            Report("Listing music folders");

            var settings = await _settings.GetSettingsAsync();
            var roots = LibraryRoots(settings);
            var result = new MusicScanResult { ScannedUtc = DateTime.UtcNow };

            Layout = _arr is null ? MusicLayout.Default : await _arr.GetMusicLayoutAsync();
            await Task.Run(() => Scan(roots, result, Layout));

            Result = result;

            AppLog.Info($"Music scan: {result.Tracks:N0} tracks in {result.Albums:N0} album folders, {result.Issues.Count} things to look at.");
        }
        finally
        {
            IsBusy = false;
            Status = null;
            _busy.Release();
            Changed?.Invoke();
        }
    }

    private void Scan(List<string> roots, MusicScanResult result, MusicLayout layout)
    {
        var tracks = new List<MusicTrack>();
        var others = new List<string>();
        var empty = new List<string>();
        var files = new List<(string Root, FileInfo File)>();

        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
            {
                result.Problems.Add($"{root} isn't there.");
                continue;
            }

            try
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };

                files.AddRange(new DirectoryInfo(root).EnumerateFiles("*", options).Select(file => (root, file)));

                empty.AddRange(
                    Directory.EnumerateDirectories(root, "*", options)
                        .Where(folder => !Directory.EnumerateFileSystemEntries(folder).Any()));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                result.Problems.Add($"Couldn't read {root}: {exception.Message}");
            }
        }

        var audio = files.Where(entry => MusicFormats.IsAudio(entry.File.Extension)).ToList();

        var read =
            MusicTagCache.Read(
                CacheFile,
                audio.Select(entry => entry.File).ToList(),
                (done, total) => Report($"Reading tags: {done:N0} of {total:N0}"));

        // As Jellyfin shows them: with the fixes sent there, found again for files moved since.
        _tagTarget.Reattach(audio.Select(entry => entry.File));
        read = _tagTarget.Overlay(read);

        foreach (var (root, file) in audio)
        {
            var tags = read[file.FullName];

            tracks.Add(
                new MusicTrack
                {
                    Path = file.FullName,
                    Folder = file.DirectoryName ?? root,
                    Extension = file.Extension,
                    SizeBytes = file.Length,
                    LastWriteUtc = file.LastWriteTimeUtc,
                    LibraryRoot = root,
                    Tags = tags
                });
        }

        others.AddRange(files.Where(entry => !MusicFormats.IsAudio(entry.File.Extension)).Select(entry => entry.File.FullName));

        // Organise from where the Artist folders really are.
        var effective =
            roots.ToDictionary(
                root => root,
                root => MusicAnalyzer.EffectiveRoot(root, tracks.Where(track => track.LibraryRoot == root).Select(track => track.Folder)),
                StringComparer.OrdinalIgnoreCase);

        foreach (var track in tracks)
        {
            track.LibraryRoot = effective[track.LibraryRoot];
        }

        roots = effective.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        Report("Looking for problems");

        result.AllTracks = tracks;
        result.Tracks = tracks.Count;
        result.Albums = tracks.Select(track => MusicAnalyzer.AlbumFolder(track.Folder)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        result.Bytes = tracks.Sum(track => track.SizeBytes);
        result.Formats =
            tracks.GroupBy(track => track.Extension.TrimStart('.').ToUpperInvariant())
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        result.Issues = MusicAnalyzer.Analyze(roots, tracks, others, empty, layout);
    }

    public async Task DeepCheckAsync(IReadOnlyCollection<string>? folders = null)
    {
        if (Result is not { } result || FfprobeLocator.FindFfmpeg() is not { } ffmpeg || !await _busy.WaitAsync(0))
        {
            return;
        }

        try
        {
            IsBusy = true;
            _stop = false;

            var tracks =
                result.AllTracks
                    .Where(track => track.Tags.Problem is null)
                    .Where(track => folders is null || folders.Contains(MusicAnalyzer.AlbumFolder(track.Folder), StringComparer.OrdinalIgnoreCase))
                    .ToList();

            var found = 0;

            for (var i = 0; i < tracks.Count && !_stop; i++)
            {
                Report($"Checking {i + 1:N0} of {tracks.Count:N0}{(found > 0 ? $" ({found} damaged so far)" : null)}");

                var problem = await Task.Run(() => DecodeProblem(ffmpeg, tracks[i].Path));

                if (problem is null)
                {
                    continue;
                }

                found++;
                tracks[i].Tags.Problem = problem;

                result.Issues.Add(
                    new MusicIssue
                    {
                        Kind = MusicIssueKind.Broken,
                        Key = "broken|" + tracks[i].Path,
                        Title = Path.GetFileName(tracks[i].Path),
                        Detail = problem + ".",
                        Folder = tracks[i].Folder,
                        Paths = [tracks[i].Path],
                        Bytes = tracks[i].SizeBytes
                    });
            }

            AppLog.Info($"Music deep check: {tracks.Count:N0} tracks, {found} damaged{(_stop ? " (stopped early)" : null)}.");
        }
        finally
        {
            IsBusy = false;
            Status = null;
            _busy.Release();
            Changed?.Invoke();
        }
    }

    /// <summary>What ffmpeg says is wrong when it plays the file through; null when nothing.</summary>
    public static string? DecodeProblem(string ffmpeg, string path)
    {
        try
        {
            using var process =
                Process.Start(
                    new ProcessStartInfo
                    {
                        FileName = ffmpeg,
                        ArgumentList = { "-v", "error", "-nostdin", "-i", path, "-map", "0:a:0", "-f", "null", "-" },
                        RedirectStandardError = true,
                        RedirectStandardOutput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });

            if (process is null)
            {
                return null;
            }

            var errors = process.StandardError.ReadToEndAsync();
            _ = process.StandardOutput.ReadToEndAsync();

            if (!process.WaitForExit(TimeSpan.FromMinutes(5)))
            {
                process.Kill(entireProcessTree: true);

                return "It took over 5 minutes to play through, so it's probably damaged";
            }

            var lines =
                errors.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(line => line.Length > 0)
                    .ToList();

            if (process.ExitCode != 0 || lines.Count > 0)
            {
                var first = lines.FirstOrDefault() ?? $"ffmpeg stopped with code {process.ExitCode}";

                // ffmpeg starts each line with "[decoder @ 0x...]"; that part means nothing to a person.
                var bracket = first.StartsWith('[') ? first.IndexOf(']') : -1;

                return $"Damaged: {(bracket > 0 ? first[(bracket + 1)..].Trim() : first)}{(lines.Count > 1 ? $" (and {lines.Count - 1} more error(s))" : null)}";
            }

            return null;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    public Task<string> TidyAsync(MusicIssue issue) => TidyAsync(issue, null);

    /// <summary>Where the last Tidy all's moves are kept for undoing.</summary>
    public string UndoFile { get; init; } = AppPaths.DataFile("music-tidy-undo.json");

    private MusicTidyBatch? _undo;
    private bool _undoRead;

    public MusicTidyBatch? LastTidyAll
    {
        get
        {
            if (!_undoRead)
            {
                _undo = JsonFileStore.Load<MusicTidyBatch>(UndoFile);
                _undoRead = true;
            }

            return _undo is { Moves.Count: > 0 } ? _undo : null;
        }
    }

    public async Task<string> TidyAllAsync(IReadOnlyList<MusicIssue> issues)
    {
        var tidy = issues.Where(issue => issue.CanTidy).ToList();

        if (tidy.Count == 0)
        {
            return "Nothing here can be tidied.";
        }

        if (!await _busy.WaitAsync(0))
        {
            return "Music is busy with a scan or check. Try again when it's done.";
        }

        var batch = new MusicTidyBatch { TidiedUtc = DateTime.UtcNow };
        var problems = new List<string>();

        try
        {
            IsBusy = true;

            for (var index = 0; index < tidy.Count; index++)
            {
                Report($"Tidying {index + 1:N0} of {tidy.Count:N0}");

                var before = batch.Moves.Count;
                var message = await TidyAsync(tidy[index], batch);

                if (message.Contains("; left ", StringComparison.Ordinal))
                {
                    problems.Add(message);
                }

                if (batch.Moves.Count > before)
                {
                    batch.Folders++;
                }

                // Saved as it goes, so a crash part way can still be undone.
                JsonFileStore.Save(UndoFile, batch);
                _undo = batch;
                _undoRead = true;
            }
        }
        finally
        {
            IsBusy = false;
            Status = null;
            _busy.Release();
            Changed?.Invoke();
        }

        await TellJellyfinAsync(batch.Moves.Select(move => (move.From, move.To)).ToList());

        var summary =
            $"Tidied {batch.Folders:N0} folder(s): moved {batch.Moves.Count:N0} file(s)" +
            (batch.Quarantined > 0 ? $", {batch.Quarantined:N0} extra copy(ies) to Quarantine" : null) +
            (problems.Count > 0 ? $". {problems.Count} folder(s) had files left where they were; see History." : ".");

        AppLog.Info($"Music: {summary}");

        return summary;
    }

    public async Task<string> UndoTidyAllAsync()
    {
        if (LastTidyAll is not { } batch)
        {
            return "Nothing to undo.";
        }

        if (!await _busy.WaitAsync(0))
        {
            return "Music is busy with a scan or check. Try again when it's done.";
        }

        var back = 0;
        var left = new List<string>();
        var putBack = new List<(string From, string To)>();

        try
        {
            IsBusy = true;
            Report("Putting files back");

            // Last moved, first back: a folder moved whole comes back whole.
            foreach (var move in Enumerable.Reverse(batch.Moves))
            {
                try
                {
                    if (!File.Exists(move.To))
                    {
                        left.Add($"{Path.GetFileName(move.To)} (no longer there)");
                        continue;
                    }

                    if (File.Exists(move.From))
                    {
                        left.Add($"{Path.GetFileName(move.From)} (something is already in its old place)");
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(move.From)!);
                    File.Move(move.To, move.From);
                    putBack.Add((move.To, move.From));
                    back++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    left.Add($"{Path.GetFileName(move.To)} ({exception.Message})");
                }
            }

            _tagTarget.Moved(putBack);

            foreach (var folder in batch.Moves.Select(move => Path.GetDirectoryName(move.To)!).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                RemoveEmptyFolders(folder);
            }

            File.Delete(UndoFile);
            _undo = null;
        }
        finally
        {
            IsBusy = false;
            Status = null;
            _busy.Release();
            Changed?.Invoke();
        }

        await TellJellyfinAsync(putBack);

        var message =
            $"Undid Tidy all from {batch.TidiedUtc.ToLocalTime():g}: put {back:N0} file(s) back" +
            (left.Count > 0 ? $"; left {left.Count:N0}: {string.Join(", ", left.Take(5))}" : null) +
            (batch.Quarantined > 0 ? $". The {batch.Quarantined:N0} extra copy(ies) it sent to Quarantine can be restored from the Quarantine page." : ".");

        await _history.AddRecordAsync(
            new HistoryRecord
            {
                ActionType = HistoryActionType.MusicTidied,
                FileName = "Undo Tidy all",
                Success = left.Count == 0,
                Message = message
            });

        AppLog.Info($"Music: {message}");

        return message;
    }

    /// <summary>
    /// Tells Jellyfin what moved, so it picks the tracks up at their new
    /// place now instead of at its next library scan (which may be a long
    /// way off when it doesn't watch the folders).
    /// </summary>
    private async Task TellJellyfinAsync(IReadOnlyCollection<(string From, string To)> moves)
    {
        if (_jellyfin is null || moves.Count == 0)
        {
            return;
        }

        try
        {
            await _jellyfin.ReportMovedAsync(moves);
        }
        catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            AppLog.Warn($"Music: couldn't tell Jellyfin about {moves.Count:N0} moved file(s) ({exception.Message}); it sees them at its next library scan.");
        }

        // Once Jellyfin has the moved tracks, a locked album of theirs is
        // unlocked so it reads them, and fixes kept for them are sent again.
        _ = SendPendingLaterAsync();
    }

    private async Task SendPendingLaterAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1));
            await _tagTarget.SendPendingAsync();
            await Task.Delay(TimeSpan.FromMinutes(4));
            await _tagTarget.SendPendingAsync();
        }
        catch (Exception exception)
        {
            AppLog.Info($"Music fixes waiting for Jellyfin weren't sent: {exception.Message}");
        }
    }

    private static readonly HashSet<string> PictureExtensions = new([".jpg", ".jpeg", ".png", ".webp", ".gif"], StringComparer.OrdinalIgnoreCase);

    private async Task<string> TidyAsync(MusicIssue issue, MusicTidyBatch? batch)
    {
        var moves = issue.Moves.ToList();

        // A misnamed album folder moves whole, pictures and all - but only
        // when nothing else (another album) is inside it; disc folders are fine.
        if (issue.Key.StartsWith("named|", StringComparison.Ordinal) && moves.Count > 0 &&
            Directory.Exists(issue.Folder) &&
            Directory.EnumerateDirectories(issue.Folder).All(sub => MusicAnalyzer.AlbumFolder(sub) != sub))
        {
            var target = TargetFolderOf(issue);

            moves =
                Directory.EnumerateFiles(issue.Folder, "*", SearchOption.AllDirectories)
                    .Select(file => new MusicMove(file, Path.Combine(target, Path.GetRelativePath(issue.Folder, file))))
                    .ToList();
        }

        var moved = 0;
        var skipped = new List<string>();
        var already = new List<MusicMove>();
        var done = new List<(string From, string To)>();

        foreach (var move in moves)
        {
            try
            {
                if (string.Equals(Path.GetFullPath(move.From), Path.GetFullPath(move.To), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (File.Exists(move.To))
                {
                    skipped.Add($"{Path.GetFileName(move.From)} (one is already there)");
                    already.Add(move);
                    continue;
                }

                // Another drive would mean a copy: slow, twice the space, and
                // the library file no longer shares the download's.
                if (!string.Equals(Path.GetPathRoot(Path.GetFullPath(move.From)), Path.GetPathRoot(Path.GetFullPath(move.To)), StringComparison.OrdinalIgnoreCase))
                {
                    skipped.Add($"{Path.GetFileName(move.From)} (it would go to another drive)");
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(move.To)!);

                // Same drive, so this is a rename: instant, and a file still
                // seeding keeps seeding (the torrent has its own name for it).
                File.Move(move.From, move.To);
                moved++;
                done.Add((move.From, move.To));
                batch?.Moves.Add(move);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                skipped.Add($"{Path.GetFileName(move.From)} ({exception.Message})");
            }
        }

        // A split album's pictures go with it, or its old folders stay behind
        // with only a cover in them.
        var pictures = new List<string>();

        if (issue.Key.StartsWith("split|", StringComparison.Ordinal) && done.Count > 0)
        {
            var to = MusicAnalyzer.AlbumFolder(Path.GetDirectoryName(done[0].To)!);

            foreach (var folder in done.Select(move => Path.GetDirectoryName(move.From)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
            {
                // Not while it holds music or other folders: an artist folder's picture is the artist's.
                if (!Directory.Exists(folder) || string.Equals(folder, to, StringComparison.OrdinalIgnoreCase) ||
                    Directory.EnumerateDirectories(folder).Any() ||
                    Directory.EnumerateFiles(folder).Any(file => MusicFormats.IsAudio(Path.GetExtension(file)) && !issue.Paths.Contains(file, StringComparer.OrdinalIgnoreCase)))
                {
                    continue;
                }

                foreach (var picture in Directory.EnumerateFiles(folder).Where(file => PictureExtensions.Contains(Path.GetExtension(file))).ToList())
                {
                    var place = Path.Combine(to, Path.GetFileName(picture));

                    if (File.Exists(place))
                    {
                        pictures.Add(picture);
                        continue;
                    }

                    try
                    {
                        File.Move(picture, place);
                        moved++;
                        batch?.Moves.Add(new MusicMove(picture, place));
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        skipped.Add($"{Path.GetFileName(picture)} ({exception.Message})");
                    }
                }
            }
        }

        // What was sent to Jellyfin for them goes with them, or the next scan
        // reads their old tags and wants them moved back.
        _tagTarget.Moved(done);

        // Tidy all tells Jellyfin once, at the end.
        if (batch is null)
        {
            await TellJellyfinAsync(done);
        }

        // A split album's tracks that were in both folders: the extra copy goes.
        var quarantined = 0;

        if (issue.Key.StartsWith("split|", StringComparison.Ordinal))
        {
            foreach (var path in issue.Paths.Concat(pictures))
            {
                // Already moved or removed (by the step above, or by hand):
                // there's nothing left to send, and nothing failed.
                if (!File.Exists(path))
                {
                    continue;
                }

                var size = new FileInfo(path).Length;
                var where = await _quarantine.QuarantineFileAsync(path);

                await _history.AddRecordAsync(
                    new HistoryRecord
                    {
                        ActionType = HistoryActionType.DuplicateQuarantined,
                        FileName = Path.GetFileName(path),
                        LibraryPath = path,
                        QuarantinePath = where ?? string.Empty,
                        SizeBytes = size,
                        Success = where is not null,
                        Message = where is not null ? $"Music: {Path.GetFileName(path)} was in two folders of {issue.Title}." : $"Music: couldn't move {Path.GetFileName(path)} to Quarantine (the log says why)."
                    });

                if (where is null)
                {
                    skipped.Add($"{Path.GetFileName(path)} (couldn't go to Quarantine)");
                }
                else
                {
                    quarantined++;

                    if (batch is not null)
                    {
                        batch.Quarantined++;
                    }
                }
            }
        }

        foreach (var folder in moves.Select(move => Path.GetDirectoryName(move.From)!).Concat(issue.Paths.Select(path => Path.GetDirectoryName(path)!)).Append(issue.Folder).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            RemoveEmptyFolders(folder);
        }

        var message =
            $"Tidied {issue.Folder}: moved {moved} file(s)" +
            (quarantined > 0 ? $", {quarantined} extra copy(ies) to Quarantine" : null) +
            (skipped.Count > 0 ? $"; left {skipped.Count}: {string.Join(", ", skipped.Take(5))}" : ".");

        await _history.AddRecordAsync(
            new HistoryRecord
            {
                ActionType = HistoryActionType.MusicTidied,
                FileName = Path.GetFileName(issue.Folder),
                LibraryPath = issue.Folder,
                Success = skipped.Count == 0,
                Message = message
            });

        Forget(issue);

        // Tracks that found one already in their place: two copies to choose
        // between, in the card's place.
        if (batch is null && AlreadyThere(issue, already) is { } choice && Result is not null)
        {
            // One card for the same tracks, however often Tidy is pressed.
            Result.Issues.RemoveAll(other => other.Key == choice.Key);
            Result.Issues.Add(choice);
            Changed?.Invoke();
        }

        return message;
    }

    /// <summary>
    /// A card to keep one of two copies, for tracks that couldn't move
    /// because a track was already in their place; null when there are none.
    /// The two copies' tracks are listed in the same order.
    /// </summary>
    public static MusicIssue? AlreadyThere(MusicIssue issue, IReadOnlyList<MusicMove> already)
    {
        var pairs = already.Where(move => File.Exists(move.From) && File.Exists(move.To)).ToList();

        if (pairs.Count == 0)
        {
            return null;
        }

        static string Formats(IEnumerable<string> paths) =>
            string.Join("/", paths.Select(path => Path.GetExtension(path).TrimStart('.').ToUpperInvariant()).Distinct());

        var here = pairs.Select(move => move.From).ToList();
        var there = pairs.Select(move => move.To).ToList();
        var hereBytes = here.Sum(path => new FileInfo(path).Length);
        var thereBytes = there.Sum(path => new FileInfo(path).Length);
        var hereFolder = Path.GetDirectoryName(here[0])!;
        var thereFolder = Path.GetDirectoryName(there[0])!;
        var same = hereBytes == thereBytes;

        return new MusicIssue
        {
            Kind = MusicIssueKind.Folder,
            Key = "already|" + here[0],
            Title = $"{pairs.Count} track(s) are already in \"{Path.GetFileName(thereFolder)}\"",
            Detail = same
                ? "Tidy couldn't move them: a track of the same name and size is already there. Keep one copy; the other goes to Quarantine."
                : "Tidy couldn't move them: tracks of the same name are already there, but a different size (another edition or quality). Keep the one you want; the other goes to Quarantine.",
            Folder = hereFolder,
            Paths = here,
            Bytes = Math.Min(hereBytes, thereBytes),
            Copies =
            [
                new MusicCopy(thereFolder, Formats(there), there.Count, thereBytes, thereBytes >= hereBytes, there),
                new MusicCopy(hereFolder, Formats(here), here.Count, hereBytes, thereBytes < hereBytes, here)
            ]
        };
    }

    public async Task<string> KeepCopyAsync(MusicIssue issue, string keepFolder)
    {
        var others = issue.Copies.Where(copy => !string.Equals(copy.Folder, keepFolder, StringComparison.OrdinalIgnoreCase)).ToList();
        var message = await QuarantineAsync(issue, others.SelectMany(copy => copy.Paths).ToList());

        // Kept the copy that couldn't move: now its place is free.
        if (issue.Key.StartsWith("already|", StringComparison.Ordinal) && issue.Copies.Count == 2 &&
            string.Equals(issue.Copies[1].Folder, keepFolder, StringComparison.OrdinalIgnoreCase))
        {
            var moves = issue.Copies[1].Paths.Zip(issue.Copies[0].Paths, (from, to) => new MusicMove(from, to)).ToList();

            var tidy = new MusicIssue { Kind = MusicIssueKind.Folder, Key = "moved|" + keepFolder, Title = issue.Title, Folder = keepFolder, Paths = issue.Copies[1].Paths, Moves = moves };

            message += " " + await TidyAsync(tidy, null);
        }

        return message;
    }

    public async Task<string> KeepFormatAsync(MusicIssue issue, string format)
    {
        if (issue.Formats.FirstOrDefault(choice => choice.Format == format) is not { } chosen)
        {
            return "Nothing was changed: that format couldn't be found. Scan again.";
        }

        var safe = chosen.Extra.Where(extra => File.Exists(extra.Kept)).Select(extra => extra.Path).ToList();
        var alone = chosen.Extra.Count - safe.Count;
        var message = $"Kept the {chosen.Format} copies. {await QuarantineAsync(issue, safe)}";

        return alone == 0 ? message : $"{message} {alone} left alone, because the {chosen.Format} copy is gone.";
    }

    public async Task<string> TagAndTidyAsync(MusicIssue issue, string path, MusicTags tags)
    {
        if (string.IsNullOrWhiteSpace(tags.Album) || string.IsNullOrWhiteSpace(tags.Artist ?? tags.AlbumArtist))
        {
            return "It needs at least an artist and an album to know where it goes.";
        }

        if (!File.Exists(path))
        {
            return $"{Path.GetFileName(path)} isn't there any more.";
        }

        var parts = MusicTagParts.Title | MusicTagParts.Artist | MusicTagParts.AlbumArtist | MusicTagParts.Album | MusicTagParts.Track | MusicTagParts.Disc | MusicTagParts.Year;
        var problems = await _tagTarget.WriteAsync([(path, tags, parts)], await SeedingCheck.CreateAsync(_torrents));
        var tagProblem = problems.TryGetValue(path, out var why) ? why : null;

        // Moved by what was typed in, even when the file itself couldn't take the tags.
        var track = Result?.AllTracks.FirstOrDefault(found => string.Equals(found.Path, path, StringComparison.OrdinalIgnoreCase));

        if (track is not null)
        {
            track.Tags = tags;
        }

        var move = MusicAnalyzer.MovesByTags(issue.Folder, [new MusicTrack { Path = path, Tags = tags }], Layout).Single();

        var single = new MusicIssue
        {
            Kind = MusicIssueKind.Folder,
            Key = "loose|" + issue.Folder,
            Title = issue.Title,
            Folder = issue.Folder,
            Paths = [path],
            Moves = [move]
        };

        // Not in the list, so the tidy below leaves the card to be updated here.
        var message = await TidyAsync(single, null);

        if (Result is not null && Result.Issues.Contains(issue))
        {
            var left = issue.Paths.Where(other => !string.Equals(other, path, StringComparison.OrdinalIgnoreCase)).ToList();
            var index = Result.Issues.IndexOf(issue);

            Result.Issues.RemoveAt(index);

            if (left.Count > 0)
            {
                Result.Issues.Insert(index, new MusicIssue
                {
                    Kind = issue.Kind,
                    Key = issue.Key,
                    Title = $"{left.Count} track(s) not in any album folder",
                    Detail = issue.Detail,
                    Folder = issue.Folder,
                    Paths = left,
                    Bytes = left.Sum(other => File.Exists(other) ? new FileInfo(other).Length : 0),
                    Moves = issue.Moves.Where(other => !string.Equals(other.From, path, StringComparison.OrdinalIgnoreCase)).ToList()
                });
            }

            Changed?.Invoke();
        }

        return tagProblem is null
            ? message
            : $"{message} The file's own tags weren't changed: {tagProblem}";
    }

    public async Task<(IReadOnlyList<MusicTags> Answers, string? Problem)> IdentifyAsync(string path)
    {
        if (_listener is null)
        {
            return ([], "Identifying by sound isn't available.");
        }

        var info = new FileInfo(path);

        if (!info.Exists)
        {
            return ([], $"{info.Name} isn't there any more.");
        }

        var track = new MusicTrack { Path = path, Folder = info.DirectoryName ?? string.Empty, Extension = info.Extension, SizeBytes = info.Length };
        var hearing = await _listener.HearAsync([track]);

        if (hearing.Problem is { } problem && hearing.Tracks.Count == 0)
        {
            return ([], problem);
        }

        if (!hearing.Tracks.TryGetValue(path, out var heard) || heard.Score < MusicListener.SureEnough || heard.Recordings.Count == 0)
        {
            return ([], "AcoustID doesn't know this recording.");
        }

        return (await AnswersAsync(heard, _musicBrainz), null);
    }

    /// <summary>
    /// The tags each album a heard recording is on would give it: up to five
    /// albums, the first recording's first. Just its artist and title when
    /// MusicBrainz can't be asked about the albums.
    /// </summary>
    public static async Task<IReadOnlyList<MusicTags>> AnswersAsync(HeardTrack heard, IMusicBrainzClient? musicBrainz)
    {
        var answers = new List<MusicTags>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var recording in heard.Recordings.Take(3))
        {
            foreach (var releaseId in musicBrainz is null ? [] : recording.ReleaseIds.Take(5))
            {
                if (answers.Count >= 5)
                {
                    break;
                }

                MbRelease? release;

                try
                {
                    release = await musicBrainz!.GetReleaseAsync(releaseId);
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
                {
                    release = null;
                }

                if (release is null)
                {
                    continue;
                }

                var medium = release.Media.FirstOrDefault(found => found.Tracks.Any(onIt => string.Equals(onIt.RecordingId, recording.Id, StringComparison.OrdinalIgnoreCase)));
                var onRelease = medium?.Tracks.First(onIt => string.Equals(onIt.RecordingId, recording.Id, StringComparison.OrdinalIgnoreCase));
                var artist = onRelease?.Artist ?? recording.Artist ?? release.Artist;

                var answer = new MusicTags
                {
                    Title = onRelease?.Title ?? recording.Title,
                    Artist = artist,
                    AlbumArtist = string.Equals(release.Artist, artist, StringComparison.OrdinalIgnoreCase) ? null : release.Artist,
                    Album = release.Title,
                    Year = release.Year,
                    Track = onRelease?.Position,
                    Disc = release.Media.Count > 1 ? medium?.Position : null
                };

                // The same album out in several countries is one answer.
                if (seen.Add($"{answer.Album}|{answer.Year}|{answer.Track}"))
                {
                    answers.Add(answer);
                }
            }

            if (answers.Count == 0 && recording.Title is not null && recording.Artist is not null &&
                seen.Add($"{recording.Title}||"))
            {
                answers.Add(new MusicTags { Title = recording.Title, Artist = recording.Artist, Album = recording.Title });
            }
        }

        return answers;
    }

    // Every move of a misnamed folder goes under one target folder.
    private static string TargetFolderOf(MusicIssue issue)
    {
        var first = issue.Moves[0];
        var relative = Path.GetRelativePath(issue.Folder, first.From);
        var target = first.To;

        foreach (var _ in relative.Split(Path.DirectorySeparatorChar))
        {
            target = Path.GetDirectoryName(target)!;
        }

        return target;
    }

    public async Task<string> QuarantineAsync(MusicIssue issue, IReadOnlyCollection<string>? paths = null)
    {
        var chosen = (paths ?? issue.Paths).ToList();
        var done = 0;
        var failed = 0;

        foreach (var path in chosen)
        {
            // Empty folders aren't worth keeping in Quarantine.
            if (Directory.Exists(path))
            {
                try
                {
                    Directory.Delete(path);
                    done++;
                }
                catch (IOException)
                {
                    failed++;
                }

                continue;
            }

            // Already gone (moved with its folder, or removed by hand):
            // nothing to send, and nothing failed.
            if (!File.Exists(path))
            {
                done++;

                continue;
            }

            var size = new FileInfo(path).Length;
            var quarantined = await _quarantine.QuarantineFileAsync(path);

            await _history.AddRecordAsync(
                new HistoryRecord
                {
                    ActionType = issue.Kind == MusicIssueKind.Duplicate ? HistoryActionType.DuplicateQuarantined : HistoryActionType.JunkFileQuarantined,
                    FileName = Path.GetFileName(path),
                    LibraryPath = path,
                    QuarantinePath = quarantined ?? string.Empty,
                    SizeBytes = size,
                    Success = quarantined is not null,
                    Message = quarantined is not null ? $"Music: {issue.Title} - {issue.Detail}" : $"Music: couldn't move {Path.GetFileName(path)} to Quarantine (the log says why)."
                });

            if (quarantined is null)
            {
                failed++;
            }
            else
            {
                done++;
            }
        }

        RemoveEmptyFolders(issue.Folder);
        Forget(issue);

        return failed == 0
            ? $"{done} sent to Quarantine."
            : $"{done} sent to Quarantine; {failed} couldn't be moved (open in another program?).";
    }

    private void Forget(MusicIssue issue)
    {
        Result?.Issues.Remove(issue);
        Changed?.Invoke();
    }

    // Folders left with nothing in them, up to (not including) the library.
    private void RemoveEmptyFolders(string folder)
    {
        var roots = Result is null ? [] : Result.AllTracks.Select(track => track.LibraryRoot).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var current = folder;

        while (!string.IsNullOrEmpty(current) &&
               Directory.Exists(current) &&
               !roots.Any(root => string.Equals(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(current), StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(current).Any())
                {
                    // Only leftovers like Thumbs.db: not worth keeping the folder for.
                    if (Directory.EnumerateFiles(current, "*", SearchOption.AllDirectories).All(file => Path.GetFileName(file).Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(file).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)))
                    {
                        Directory.Delete(current, recursive: true);
                    }
                    else
                    {
                        break;
                    }
                }
                else
                {
                    Directory.Delete(current);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                break;
            }

            current = Path.GetDirectoryName(current);
        }
    }

    /// <summary>Every music library folder on an enabled drive.</summary>
    public static List<string> LibraryRoots(SimplifiarrSettings settings) =>
        settings.DriveProfiles
            .Where(profile => profile.Enabled && !string.IsNullOrWhiteSpace(profile.MusicLibraryPath))
            .Select(profile => Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile.MusicLibraryPath)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private void Report(string status)
    {
        Status = status;
        Changed?.Invoke();
    }
}
