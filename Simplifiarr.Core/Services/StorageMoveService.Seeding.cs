using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Moving a title that's still seeding: the torrent client moves the
/// torrent's files to the new drive, and the library there is made of
/// hardlinks to them, so it keeps seeding and the bytes are stored once.
/// Only done when someone picks it; the automatic plan never does.
/// </summary>
public partial class StorageMoveService
{
    // Generous: the client copies across drives, then reads every byte back.
    private const long SlowestBytesPerSecond = 20L * 1024 * 1024;

    private static readonly TimeSpan ExtraWait = TimeSpan.FromMinutes(10);

    /// <summary>How often the torrent client is asked how a move or check is going. Tests shorten it.</summary>
    public TimeSpan TorrentPollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>One library file and the torrent file it's another name of.</summary>
    private sealed record SeededFile(FileInfo File, TorrentRecord Torrent, string InTorrent);

    private async Task<StorageMoveResult> MoveSeedingAsync(StorageMoveRequest request)
    {
        var title = request.Title;
        var source = Path.TrimEndingDirectorySeparator(title.FolderPath);

        // Into the folder the title already has on the other drive (one artist in two places), or a new folder there.
        var merge = request.MergeInto is not null;

        var target =
            merge
                ? Path.TrimEndingDirectorySeparator(request.MergeInto!)
                : Path.Combine(request.ToLibraryPath, Path.GetFileName(source));

        Report(request, "Checking", 0, title.SizeBytes);

        if (_client is null || _settings is null)
        {
            return Fail(request, "No torrent client is set up, so a seeding title can't be moved.");
        }

        if (!Directory.Exists(source))
        {
            return Fail(request, "Its folder is no longer there. Scan again.");
        }

        if (!Directory.Exists(request.ToLibraryPath))
        {
            return Fail(request, $"{request.ToLibraryPath} isn't there.");
        }

        if (RequireOtherDrive &&
            string.Equals(StoragePlanner.RootOf(source), StoragePlanner.RootOf(target), StringComparison.OrdinalIgnoreCase))
        {
            return Fail(request, "It is already on that drive.");
        }

        if (merge)
        {
            if (!Directory.Exists(target))
            {
                return Fail(request, $"{target} isn't there any more. Look again.");
            }

            if (SamePath(source, target) || PathContainment.IsPathUnderRoot(target, source) || PathContainment.IsPathUnderRoot(source, target))
            {
                return Fail(request, "The two folders are one and the same.");
            }
        }
        else if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            return Fail(request, $"{target} already exists and isn't empty, so nothing was moved.");
        }

        // The library there is made of hardlinks to the moved torrent: a drive that can't hold them would be found out only after the torrent moved.
        if (NativeHardlinks.WhyNoHardlinks(target) is { } noLinks)
        {
            return Fail(request, $"{noLinks}, so its library can't share the torrent's files. Nothing was moved.");
        }

        var torrents = await _client.TryGetTorrentsAsync();

        if (torrents is null)
        {
            return Fail(request, "The torrent client couldn't be asked about its torrents, so nothing was moved.");
        }

        var settings = await _settings.GetSettingsAsync();

        var files =
            Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
                .Select(path => new FileInfo(path))
                .ToList();

        // Which library files a torrent seeds, and where they are in it.
        var seeded = new List<SeededFile>();
        var extras = new List<FileInfo>();

        foreach (var file in files)
        {
            if (Seeder(file, torrents) is { } found)
            {
                seeded.Add(found);
            }
            else
            {
                extras.Add(file);
            }
        }

        if (seeded.Count == 0)
        {
            return Fail(request, "Nothing in it is seeding any more, so it can move the normal way.");
        }

        // Merging: a file the kept folder already has. The same bytes are
        // swapped for the torrent's own file; a different version stops it,
        // since which one to keep is someone's choice.
        var inTheWay = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (merge)
        {
            foreach (var entry in seeded)
            {
                var relative = Path.GetRelativePath(source, entry.File.FullName);
                var destination = Path.Combine(target, relative);

                if (!File.Exists(destination))
                {
                    continue;
                }

                if (!await SameBytesAsync(entry.File.FullName, destination, _ => { }))
                {
                    return Fail(request, $"{relative} is in both folders but they aren't the same file, so nothing was moved. Keep one of them, then try again.");
                }

                inTheWay.Add(destination);
            }

            // Pictures, .nfo files and the like it already has: the kept folder's own stay.
            extras = extras.Where(file => !File.Exists(Path.Combine(target, Path.GetRelativePath(source, file.FullName)))).ToList();
        }

        var moving =
            seeded.Select(entry => entry.Torrent)
                .DistinctBy(torrent => torrent.TorrentHash, StringComparer.OrdinalIgnoreCase)
                .ToList();

        // Where each torrent goes: the same place under the new drive's downloads folder.
        var targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var torrent in moving)
        {
            if (NewSavePath(torrent, title.Kind, request.ToLibraryPath, settings) is not { } savePath)
            {
                return Fail(request, $"The drive {StoragePlanner.RootOf(target)} has no downloads folder in Settings for \"{torrent.Name}\" to move to.");
            }

            // A torrent whose files are also in another title would leave that one behind.
            if (await OutsideNameAsync(torrent, source) is { } outside)
            {
                return Fail(request, $"\"{torrent.Name}\" also seeds {outside}, which isn't part of this title, so it was left where it is.");
            }

            targets[torrent.TorrentHash] = savePath;
        }

        var torrentBytes = moving.Sum(torrent => torrent.SizeBytes);
        var extraBytes = extras.Sum(file => file.Length);
        var free = new DriveInfo(StoragePlanner.RootOf(target)).AvailableFreeSpace;

        if (free < torrentBytes + extraBytes + SpareBytes)
        {
            return Fail(request, $"Not enough room: its torrents and files need {SizeFormatter.FormatBytes(torrentBytes + extraBytes)} and {SizeFormatter.FormatBytes(free)} is free.");
        }

        if (await InUseAsync(source, files.Select(file => file.FullName).Where(path => !seeded.Any(entry => entry.File.FullName == path))) is { } busy)
        {
            return Fail(request, $"{busy}, so it was left where it is. Try again later.");
        }

        // Ask before anything moves, so a missing or unreachable app stops it while nothing has changed.
        ArrItem? item = null;
        ArrItem? atTarget = null;

        if (await _arr.IsSetUpAsync(title.Kind))
        {
            try
            {
                item = await _arr.FindByFolderAsync(title.Kind, source);
                atTarget = merge ? await _arr.FindByFolderAsync(title.Kind, target) : null;
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                return Fail(request, $"Couldn't reach {AppName(title.Kind)}: {exception.Message}. Nothing was moved.");
            }
        }

        // 1. The torrent client moves each torrent, then checks every piece.
        var movedSoFar = 0L;

        foreach (var torrent in moving)
        {
            var savePath = targets[torrent.TorrentHash];
            var wasStopped = torrent.Status == TorrentStatus.Stopped;
            var timeout = TimeSpan.FromSeconds(torrent.SizeBytes / (double)SlowestBytesPerSecond * 2) + ExtraWait;

            Report(request, $"{_client.Name} is moving \"{torrent.Name}\"", movedSoFar, torrentBytes);

            if (await _client.SetLocationAsync(torrent.TorrentHash, savePath) is { } refused)
            {
                return Fail(request, $"{_client.Name} wouldn't move \"{torrent.Name}\": {refused}. {MovedNote(moving, torrent, targets)}");
            }

            var arrived =
                await WaitForTorrentAsync(
                    torrent.TorrentHash,
                    current => SamePath(current.SavePath, savePath) && current.Status != TorrentStatus.Moving,
                    timeout);

            if (!arrived)
            {
                return Fail(request, $"{_client.Name} hasn't finished moving \"{torrent.Name}\" to {savePath}. The library is untouched; look at the torrent in {_client.Name}, then move the title again.");
            }

            Report(request, $"{_client.Name} is checking \"{torrent.Name}\"", movedSoFar, torrentBytes);

            if (await _client.RecheckTorrentAsync(torrent.TorrentHash) is { } noCheck)
            {
                return Fail(request, $"{_client.Name} wouldn't check \"{torrent.Name}\": {noCheck}. It is now in {savePath}; the library is untouched.");
            }

            if (!await WaitForCheckAsync(torrent.TorrentHash, timeout))
            {
                return Fail(request, $"After the move, {_client.Name}'s check of \"{torrent.Name}\" didn't pass. It is now in {savePath}; the library on the old drive is untouched, so nothing is lost. Look at the torrent in {_client.Name}.");
            }

            if (!wasStopped)
            {
                await _client.StartTorrentAsync(torrent.TorrentHash);
            }

            movedSoFar += torrent.SizeBytes;
        }

        // 2. The new library: hardlinks to the moved torrent files, copies of the rest.
        Report(request, "Making the library on the new drive", torrentBytes, torrentBytes);

        var moved = $"The torrent(s) now seed from {string.Join(", ", targets.Values.Distinct(StringComparer.OrdinalIgnoreCase))}; the library is still on the old drive.";

        // What was made in the kept folder, and its own files set aside for the torrent's: undone if anything fails.
        var made = new List<string>();
        var setAside = new List<(string Path, string Aside)>();

        void Undo()
        {
            if (!merge)
            {
                TryDelete(target);
                return;
            }

            foreach (var path in made)
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    AppLog.Warn($"Couldn't remove {path} again.", exception);
                }
            }

            foreach (var (path, aside) in setAside)
            {
                try
                {
                    File.Move(aside, path, overwrite: true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    AppLog.Warn($"Couldn't put {path} back from {aside}.", exception);
                }
            }
        }

        try
        {
            foreach (var entry in seeded)
            {
                var from = Path.Combine(targets[entry.Torrent.TorrentHash], entry.InTorrent);
                var to = Path.Combine(target, Path.GetRelativePath(source, entry.File.FullName));

                if (!File.Exists(from))
                {
                    Undo();

                    return Fail(request, $"{from} isn't there after the move. {moved}");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(to)!);

                // The kept folder's copy of the same bytes makes way for the torrent's file.
                if (inTheWay.Contains(to))
                {
                    var aside = to + ".simplifiarr-aside";

                    File.Move(to, aside, overwrite: true);
                    setAside.Add((to, aside));
                }

                if (NativeHardlinks.CreateHardlink(from, to) is { } linkError)
                {
                    Undo();

                    return Fail(request, $"Couldn't link {Path.GetFileName(to)}: {linkError}. {moved}");
                }

                made.Add(to);
            }

            foreach (var file in extras)
            {
                var relative = Path.GetRelativePath(source, file.FullName);
                var to = Path.Combine(target, relative);

                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                made.Add(to);

                await CopyAndVerifyAsync(file.FullName, to, _ => Report(request, $"Copying {relative}", torrentBytes, torrentBytes));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Undo();

            return Fail(request, $"Making the library folder stopped: {exception.Message}. {moved}");
        }

        // 3. Check it before anyone is told.
        if (CheckNewFolder(seeded, extras, source, target, targets) is { } wrong)
        {
            Undo();

            return Fail(request, $"The library folder didn't check out: {wrong}. {moved}");
        }

        // 4. Radarr, Sonarr or Lidarr uses the kept folder, and looks at it.
        var pointed = item is not null && atTarget is null;

        if (pointed)
        {
            Report(request, $"Telling {item!.Source} the new folder", torrentBytes, torrentBytes);

            if (await _arr.SetFolderAsync(title.Kind, item, target, Path.GetDirectoryName(target)!) is { } refusal)
            {
                Undo();

                return Fail(request, $"{refusal} {moved}");
            }
        }

        if ((atTarget ?? item) is { } looked)
        {
            await _arr.RescanAsync(title.Kind, looked);
        }

        // The kept folder's own copies are the torrent's bytes now, checked above.
        foreach (var (_, aside) in setAside)
        {
            try
            {
                File.Delete(aside);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"Couldn't remove {aside}.", exception);
            }
        }

        if (CheckNewFolder(seeded, extras, source, target, targets) is { } wrongAfter)
        {
            return Fail(request, $"After {item?.Source ?? "the move"} looked at it, the new folder didn't check out: {wrongAfter}. Both folders were kept; check {target}.");
        }

        // 5. The old library folder goes to Quarantine.
        Report(request, "Sending the old folder to Quarantine", torrentBytes, torrentBytes);

        var quarantined = await TakeOutAsync(source);

        var retagged =
            pointed && _setup is not null
                ? await _setup.FollowDriveAsync(title.Kind, item!.Id, target)
                : null;

        _storage.Forget(title);

        var message =
            $"Moved {title.Name} {(merge ? "into" : "to")} {target}, seeding from {string.Join(", ", targets.Values.Distinct(StringComparer.OrdinalIgnoreCase))}" +
            (pointed ? $", and {item!.Source} now uses it." : ".");

        message +=
            quarantined is null
                ? $" The old folder couldn't be sent to Quarantine; delete {source} yourself."
                : " The old folder is in Quarantine.";

        if (retagged is not null)
        {
            message += " " + retagged;
        }

        return new StorageMoveResult(request, true, message, DateTime.UtcNow);
    }

    /// <summary>The torrent that seeds this library file, and the file's path inside it; null when none does.</summary>
    private static SeededFile? Seeder(FileInfo file, IReadOnlyList<TorrentRecord> torrents)
    {
        if (NativeHardlinks.GetIdentity(file.FullName) is not { LinkCount: > 1 })
        {
            return null;
        }

        foreach (var name in NativeHardlinks.GetLinkPaths(file.FullName))
        {
            if (SamePath(name, file.FullName))
            {
                continue;
            }

            foreach (var torrent in torrents)
            {
                var content = Path.TrimEndingDirectorySeparator(torrent.ContentPath.Replace('/', '\\'));

                if (content.Length > 0 &&
                    (SamePath(name, content) || PathContainment.IsPathUnderRoot(name, content)) &&
                    !string.IsNullOrWhiteSpace(torrent.SavePath))
                {
                    return new SeededFile(file, torrent, Path.GetRelativePath(torrent.SavePath.Replace('/', '\\'), name));
                }
            }
        }

        return null;
    }

    /// <summary>A name one of the torrent's files has outside this title and the torrent itself, or null.</summary>
    private async Task<string?> OutsideNameAsync(TorrentRecord torrent, string titleFolder)
    {
        var listed = await _client!.GetTorrentFilesAsync(torrent.TorrentHash);
        var savePath = torrent.SavePath.Replace('/', '\\');

        foreach (var file in listed ?? [])
        {
            var path = Path.Combine(savePath, file.RelativePath.Replace('/', '\\'));

            if (!File.Exists(path) || NativeHardlinks.GetIdentity(path) is not { LinkCount: > 1 })
            {
                continue;
            }

            foreach (var name in NativeHardlinks.GetLinkPaths(path))
            {
                if (!SamePath(name, path) &&
                    !PathContainment.IsPathUnderRoot(name, titleFolder) &&
                    !PathContainment.IsPathUnderRoot(name, savePath) &&
                    !NativeHardlinks.IsInRecycleBin(name))
                {
                    return name;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The torrent's new save path: its place under the old drive's downloads
    /// folder, kept under the new drive's (the movie or TV one when set).
    /// </summary>
    private static string? NewSavePath(TorrentRecord torrent, string kind, string toLibraryPath, SimplifiarrSettings settings)
    {
        var drive = StoragePlanner.RootOf(toLibraryPath);

        var profile =
            settings.DriveProfiles
                .Where(entry => entry.Enabled && !string.IsNullOrWhiteSpace(entry.DownloadPath))
                .Where(entry => string.Equals(StoragePlanner.RootOf(entry.DownloadPath), drive, StringComparison.OrdinalIgnoreCase))
                .OrderBy(entry => SamePath(entry.MovieLibraryPath, toLibraryPath) || SamePath(entry.TvLibraryPath, toLibraryPath) ? 0 : 1)
                .FirstOrDefault();

        if (profile is null)
        {
            return null;
        }

        // That kind's downloads folder on the new drive, or its main one.
        static string Or(string path, string main) => string.IsNullOrWhiteSpace(path) ? main : path;

        var newRoot =
            kind switch
            {
                StorageKinds.Tv => profile.TvDownloads,
                StorageKinds.Music => Or(profile.MusicDownloadPath, profile.DownloadPath),
                StorageKinds.Books => profile.BookDownloads,
                StorageKinds.Audiobooks => Or(profile.AudiobookDownloadPath, profile.DownloadPath),
                StorageKinds.Comics => Or(profile.ComicDownloadPath, profile.DownloadPath),
                _ => profile.MovieDownloads
            };
        var savePath = Path.TrimEndingDirectorySeparator(torrent.SavePath.Replace('/', '\\'));

        var oldRoot =
            settings.DriveProfiles
                .SelectMany(entry => entry.AllDownloadPaths())
                .Select(path => Path.TrimEndingDirectorySeparator(path))
                .Where(path => SamePath(path, savePath) || PathContainment.IsPathUnderRoot(savePath, path))
                .OrderByDescending(path => path.Length)
                .FirstOrDefault();

        var relative = oldRoot is null ? "." : Path.GetRelativePath(oldRoot, savePath);

        return relative == "." ? newRoot : Path.Combine(newRoot, relative);
    }

    /// <summary>Why the new folder isn't right, or null when every file is there and the linked ones are the torrent's.</summary>
    private static string? CheckNewFolder(
        List<SeededFile> seeded,
        List<FileInfo> extras,
        string source,
        string target,
        Dictionary<string, string> targets)
    {
        foreach (var entry in seeded)
        {
            var link = Path.Combine(target, Path.GetRelativePath(source, entry.File.FullName));
            var torrentFile = Path.Combine(targets[entry.Torrent.TorrentHash], entry.InTorrent);

            if (!File.Exists(link))
            {
                return $"{Path.GetFileName(link)} is missing";
            }

            if (NativeHardlinks.GetIdentity(link) is not { } linked ||
                NativeHardlinks.GetIdentity(torrentFile) is not { } seeding ||
                linked.FileIndex != seeding.FileIndex ||
                linked.VolumeSerialNumber != seeding.VolumeSerialNumber)
            {
                return $"{Path.GetFileName(link)} isn't the torrent's file";
            }

            if (new FileInfo(link).Length != entry.File.Length)
            {
                return $"{Path.GetFileName(link)} isn't the size it was";
            }
        }

        foreach (var file in extras)
        {
            var copy = Path.Combine(target, Path.GetRelativePath(source, file.FullName));

            if (!File.Exists(copy) || new FileInfo(copy).Length != file.Length)
            {
                return $"{Path.GetFileName(copy)} is missing or the wrong size";
            }
        }

        return null;
    }

    private string MovedNote(List<TorrentRecord> moving, TorrentRecord current, Dictionary<string, string> targets)
    {
        var before = moving.TakeWhile(torrent => torrent != current).ToList();

        return before.Count == 0
            ? "Nothing was moved."
            : $"Already moved: {string.Join(", ", before.Select(torrent => $"\"{torrent.Name}\" to {targets[torrent.TorrentHash]}"))}; the library is untouched.";
    }

    private async Task<bool> WaitForTorrentAsync(string hash, Func<TorrentRecord, bool> done, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        await Task.Delay(TorrentPollInterval);

        while (DateTime.UtcNow < deadline)
        {
            if (await FindTorrentAsync(hash) is { } current && done(current))
            {
                return true;
            }

            await Task.Delay(TorrentPollInterval);
        }

        return false;
    }

    /// <summary>
    /// True once the client has checked every piece. Right after a move it
    /// can show the old progress for a moment, and a small torrent can
    /// finish between two looks, so the answer has to be the same twice.
    /// </summary>
    private async Task<bool> WaitForCheckAsync(string hash, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        var completeInARow = 0;
        var incompleteInARow = 0;

        await Task.Delay(TorrentPollInterval);

        while (DateTime.UtcNow < deadline)
        {
            var current = await FindTorrentAsync(hash);

            if (current is null || current.Status is TorrentStatus.Checking or TorrentStatus.Moving)
            {
                completeInARow = incompleteInARow = 0;
            }
            else if (current.Progress >= 1 && current.Status != TorrentStatus.Error)
            {
                incompleteInARow = 0;

                if (++completeInARow >= 2)
                {
                    return true;
                }
            }
            else
            {
                completeInARow = 0;

                if (++incompleteInARow >= 2)
                {
                    return false;
                }
            }

            await Task.Delay(TorrentPollInterval);
        }

        return false;
    }

    private async Task<TorrentRecord?> FindTorrentAsync(string hash) =>
        (await _client!.TryGetTorrentsAsync())?
            .FirstOrDefault(torrent => string.Equals(torrent.TorrentHash, hash, StringComparison.OrdinalIgnoreCase));
}
