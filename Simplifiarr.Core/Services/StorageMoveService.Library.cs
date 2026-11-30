using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Move Seeds' Move library: the seed stays where it is and the title's
/// library folder moves to the seed's drive. Each file that is byte for
/// byte the torrent's becomes another name of it there; the rest is copied
/// and checked. Radarr or Sonarr gets the new folder and rescans, the new
/// folder is checked again, and only then does the old one go to
/// Quarantine. Files still seeding from the old drive are copied too: their
/// torrent keeps its own name of them, so it carries on seeding.
/// </summary>
public partial class StorageMoveService
{
    private async Task<StorageMoveResult> MoveLibraryToSeedAsync(StorageMoveRequest request)
    {
        var title = request.Title;
        var linkTo = request.LinkTo!;
        var source = Path.TrimEndingDirectorySeparator(title.FolderPath);
        var target = Path.Combine(request.ToLibraryPath, Path.GetFileName(source));

        Report(request, "Checking", 0, title.SizeBytes);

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

        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            return Fail(request, $"{target} already exists and isn't empty, so nothing was moved.");
        }

        var files =
            Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
                .Select(path => new FileInfo(path))
                .ToList();

        var total = files.Sum(file => file.Length);

        // Those with another name now (a torrent on the old drive, usually) keep it.
        var otherNamed =
            files.Where(file => NativeHardlinks.GetIdentity(file.FullName) is { LinkCount: > 1 })
                .Select(file => file.FullName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (await InUseAsync(source, files.Select(file => file.FullName)) is { } busy)
        {
            return Fail(request, $"{busy}, so it was left where it is. Try again later.");
        }

        // Files that can become another name of the torrent's take no room.
        var needed =
            files.Where(file => !(linkTo.TryGetValue(file.FullName, out var seed) && File.Exists(seed) && new FileInfo(seed).Length == file.Length))
                .Sum(file => file.Length);

        var free = new DriveInfo(StoragePlanner.RootOf(target)).AvailableFreeSpace;

        if (free < needed + SpareBytes)
        {
            return Fail(request, $"Not enough room: it needs {SizeFormatter.FormatBytes(needed)} and {SizeFormatter.FormatBytes(free)} is free.");
        }

        // Ask before anything is made, so a missing or unreachable app stops it while nothing has changed.
        ArrItem? item = null;

        if (await _arr.IsSetUpAsync(title.Kind))
        {
            try
            {
                item = await _arr.FindByFolderAsync(title.Kind, source);
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                return Fail(request, $"Couldn't reach {AppName(title.Kind)}: {exception.Message}. Nothing was moved.");
            }
        }

        // 1. The new folder: links to the torrent's files where every byte matches, checked copies otherwise.
        var done = 0L;
        var linked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var copiedStillSeeding = 0;

        try
        {
            foreach (var file in files)
            {
                var relative = Path.GetRelativePath(source, file.FullName);
                var destination = Path.Combine(target, relative);

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

                if (linkTo.TryGetValue(file.FullName, out var seed) &&
                    await SameBytesAsync(file.FullName, seed, read => Report(request, $"Comparing {relative}", done + read, total)) &&
                    NativeHardlinks.CreateHardlink(seed, destination) is null)
                {
                    linked[destination] = seed;
                }
                else
                {
                    await CopyAndVerifyAsync(file.FullName, destination, read => Report(request, $"Copying {relative}", done + read, total));

                    if (otherNamed.Contains(file.FullName))
                    {
                        copiedStillSeeding++;
                    }
                }

                done += file.Length;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            TryDelete(target);

            return Fail(request, $"Making the new folder stopped: {exception.Message}. It was removed; the library is still where it was.");
        }

        // 2. Check it before anyone is told.
        if (CheckLibraryCopy(files, source, target, linked) is { } wrong)
        {
            TryDelete(target);

            return Fail(request, $"The new folder didn't check out: {wrong}. It was removed; the library is still where it was.");
        }

        // 3. Radarr or Sonarr uses the new folder, and looks at it.
        if (item is not null)
        {
            Report(request, $"Telling {item.Source} the new folder", total, total);

            if (await _arr.SetFolderAsync(title.Kind, item, target, request.ToLibraryPath) is { } refusal)
            {
                TryDelete(target);

                return Fail(request, $"{refusal} The new folder was removed; the library is still where it was.");
            }

            await _arr.RescanAsync(title.Kind, item);
        }

        // 4. Checked again, then the old folder goes to Quarantine.
        if (CheckLibraryCopy(files, source, target, linked) is { } wrongAfter)
        {
            return Fail(request, $"After {item?.Source ?? "the move"} looked at it, the new folder didn't check out: {wrongAfter}. Both folders were kept; check {target}.");
        }

        if (await InUseAsync(source, files.Select(file => file.FullName)) is { } busyNow)
        {
            return Fail(request, $"{busyNow}. {item?.Source ?? "The library"} now uses {target}; the old folder was kept, so send {source} to Quarantine once it's free.");
        }

        Report(request, "Sending the old folder to Quarantine", total, total);

        var quarantined = await TakeOutAsync(source);

        var retagged =
            item is not null && _setup is not null
                ? await _setup.FollowDriveAsync(title.Kind, item.Id, target)
                : null;

        _storage.Forget(title);

        var message =
            $"Moved {title.Name} to {target}" +
            (item is null ? "." : $", and {item.Source} now uses it.");

        if (linked.Count > 0)
        {
            message += $" {linked.Count} of its files share the torrent's copy there, so they take no extra space.";
        }

        if (copiedStillSeeding > 0)
        {
            message += $" {copiedStillSeeding} file(s) still seed from the old drive, so they were copied; scan, and Move Seeds offers their torrent too.";
        }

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

    /// <summary>Why the new folder isn't right, or null when every file is there at its size and the linked ones are the torrent's.</summary>
    private static string? CheckLibraryCopy(List<FileInfo> files, string source, string target, Dictionary<string, string> linked)
    {
        foreach (var file in files)
        {
            var copy = Path.Combine(target, Path.GetRelativePath(source, file.FullName));

            if (!File.Exists(copy) || new FileInfo(copy).Length != file.Length)
            {
                return $"{Path.GetFileName(copy)} is missing or the wrong size";
            }

            if (linked.TryGetValue(copy, out var seed) &&
                (NativeHardlinks.GetIdentity(copy) is not { } a ||
                 NativeHardlinks.GetIdentity(seed) is not { } b ||
                 a.FileIndex != b.FileIndex ||
                 a.VolumeSerialNumber != b.VolumeSerialNumber))
            {
                return $"{Path.GetFileName(copy)} isn't the torrent's file";
            }
        }

        return null;
    }
}
