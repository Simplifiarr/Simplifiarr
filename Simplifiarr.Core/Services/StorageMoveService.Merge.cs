using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

public partial class StorageMoveService
{
    /// <summary>
    /// Moves a title's folder into a folder it already has on another drive
    /// (one show in two places), so one folder is left: each file the kept
    /// folder hasn't got is copied, checked byte for byte, and only then
    /// removed here. A file it has with the same bytes is simply removed
    /// here; one it has a different version of (its own poster, its own
    /// .nfo, another copy of an episode) goes to Quarantine, where it can be
    /// put back from. Only a file with another name (a torrent may be
    /// seeding it) stays where it is. If anything fails, only what was copied
    /// is taken away again: the kept folder is never touched otherwise.
    /// </summary>
    private async Task<StorageMoveResult> MergeIntoAsync(StorageMoveRequest request)
    {
        var title = request.Title;
        var source = Path.TrimEndingDirectorySeparator(title.FolderPath);
        var target = Path.TrimEndingDirectorySeparator(request.MergeInto!);

        Report(request, "Checking", 0, title.SizeBytes);

        if (!Directory.Exists(source))
        {
            return Fail(request, "Its folder is no longer there. Look again.");
        }

        if (!Directory.Exists(target))
        {
            return Fail(request, $"{target} isn't there any more. Look again.");
        }

        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase) || PathContainment.IsPathUnderRoot(target, source) || PathContainment.IsPathUnderRoot(source, target))
        {
            return Fail(request, "The two folders are one and the same.");
        }

        var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Select(path => new FileInfo(path)).ToList();
        var toCopy = new List<FileInfo>();
        var same = new List<FileInfo>();
        var differ = new List<FileInfo>();
        var left = new List<string>();

        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(source, file.FullName);
            var destination = Path.Combine(target, relative);

            // Another name for its bytes, most likely a seeding download: moving it would break the torrent's hardlink.
            if (NativeHardlinks.GetIdentity(file.FullName) is { LinkCount: > 1 })
            {
                left.Add($"{relative}: it has another name (a download a torrent may be seeding)");
            }
            else if (File.Exists(destination))
            {
                if (await SameBytesAsync(file.FullName, destination, _ => { }))
                {
                    same.Add(file);
                }
                else if (_quarantine is not null)
                {
                    differ.Add(file);
                }
                else
                {
                    left.Add($"{relative}: the kept folder has a different file of that name");
                }
            }
            else
            {
                toCopy.Add(file);
            }
        }

        if (await InUseAsync(source, files.Select(file => file.FullName)) is { } busy)
        {
            return Fail(request, $"{busy}, so it was left where it is. Try again later.");
        }

        var total = toCopy.Sum(file => file.Length);
        var free = new DriveInfo(StoragePlanner.RootOf(target)).AvailableFreeSpace;

        if (free < total + SpareBytes)
        {
            return Fail(request, $"Not enough room: it needs {SizeFormatter.FormatBytes(total)} and {SizeFormatter.FormatBytes(free)} is free.");
        }

        // Which folder Sonarr (or Radarr) has, asked before anything changes.
        ArrItem? atSource = null;
        ArrItem? atTarget = null;

        if (await _arr.IsSetUpAsync(title.Kind))
        {
            try
            {
                atSource = await _arr.FindByFolderAsync(title.Kind, source);
                atTarget = await _arr.FindByFolderAsync(title.Kind, target);
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                return Fail(request, $"Couldn't reach {AppName(title.Kind)}: {exception.Message}. Nothing was moved.");
            }
        }

        var copiedTo = new List<string>();
        var copied = 0L;

        void Undo()
        {
            foreach (var path in copiedTo)
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    AppLog.Warn($"Couldn't remove the partial copy {path}.", exception);
                }
            }
        }

        try
        {
            foreach (var file in toCopy)
            {
                var relative = Path.GetRelativePath(source, file.FullName);
                var destination = Path.Combine(target, relative);

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                copiedTo.Add(destination);

                await CopyAndVerifyAsync(file.FullName, destination, done => Report(request, $"Copying {relative}", copied + done, total));

                copied += file.Length;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Undo();

            return Fail(request, $"Copying stopped: {exception.Message}. What was copied was removed again; both folders are as they were.");
        }

        if (await InUseAsync(source, files.Select(file => file.FullName)) is { } busyNow)
        {
            Undo();

            return Fail(request, $"{busyNow}, which started while it was copying. What was copied was removed again. Try again later.");
        }

        // Sonarr had the folder that's going: it gets the kept one.
        if (atSource is not null && atTarget is null)
        {
            Report(request, $"Telling {atSource.Source} the kept folder", total, total);

            if (await _arr.SetFolderAsync(title.Kind, atSource, target, Path.GetDirectoryName(target)!) is { } refusal)
            {
                Undo();

                return Fail(request, $"{refusal} What was copied was removed again; both folders are as they were.");
            }
        }

        Report(request, "Removing what moved", total, total);

        var removeFailed = 0;

        foreach (var file in toCopy.Concat(same))
        {
            try
            {
                File.Delete(file.FullName);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                removeFailed++;
                AppLog.Warn($"Couldn't remove {file.FullName} after moving it.", exception);
            }
        }

        // The kept folder's own version wins; this one can be put back from Quarantine.
        var quarantined = 0;

        foreach (var file in differ)
        {
            if (await _quarantine!.QuarantineFileAsync(file.FullName) is not null)
            {
                quarantined++;
            }
            else
            {
                left.Add($"{Path.GetRelativePath(source, file.FullName)}: it couldn't be put in Quarantine");
            }
        }

        RemoveEmptyFolders(source);

        if ((atTarget ?? atSource) is { } item)
        {
            await _arr.RescanAsync(title.Kind, item);
        }

        // Its future downloads land on the kept drive, so they're hardlinked.
        var retagged =
            atSource is not null && atTarget is null && _setup is not null
                ? await _setup.FollowDriveAsync(title.Kind, atSource.Id, target)
                : null;

        _storage.Forget(title);

        var message = $"Moved {toCopy.Count} file(s) from {source} into {target}";

        message += same.Count > 0 ? $"; {same.Count} it already had were removed from the old folder." : ".";

        if (quarantined > 0)
        {
            message += $" {quarantined} the kept folder has its own version of (a poster, an .nfo...) went to Quarantine.";
        }

        message += Directory.Exists(source) ? string.Empty : " The old folder is gone.";

        if (atSource is not null && atTarget is null)
        {
            message += $" {atSource.Source} now uses {target}.";
        }

        if (retagged is not null)
        {
            message += " " + retagged;
        }

        if (left.Count > 0)
        {
            message += $" Left where they were: {string.Join("; ", left.Take(5))}{(left.Count > 5 ? $" and {left.Count - 5} more" : string.Empty)}.";
        }

        if (removeFailed > 0)
        {
            message += $" {removeFailed} moved file(s) couldn't be removed from the old folder.";
        }

        return new StorageMoveResult(request, left.Count == 0 && removeFailed == 0, message, DateTime.UtcNow);
    }

    // The folders a merge emptied, deepest first, and the title's own folder last.
    private static void RemoveEmptyFolders(string root)
    {
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(path => path.Length).Append(root))
            {
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                {
                    Directory.Delete(folder);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"Couldn't tidy the emptied folders under {root}.", exception);
        }
    }
}
