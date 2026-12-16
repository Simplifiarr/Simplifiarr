using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>A track with a fix that was sent to Jellyfin but isn't in the file.</summary>
public sealed record SavedMusicTrack(string Path, MusicTags Tags, MusicTagParts Parts, string? CantWrite);

/// <summary>A folder's tracks with fixes that aren't in the files.</summary>
public sealed record SavedMusicFolder(string Folder, string Name, IReadOnlyList<SavedMusicTrack> Tracks)
{
    public int Writable => Tracks.Count(track => track.CantWrite is null);
}

/// <summary>How writing saved fixes into the files is going, or went.</summary>
public sealed record SavedMusicProgress(bool Running, int Done, int Total, int Written, IReadOnlyList<string> Problems);

/// <summary>
/// Fixes made while music fixes went to Jellyfin only, written into the
/// files once Settings says fixes belong there.
/// </summary>
public partial class MetadataFixerService
{
    private readonly object _savedSync = new();
    private CancellationTokenSource? _savedStop;

    public SavedMusicProgress? SavedMusicProgress { get; private set; }

    public async Task<IReadOnlyList<SavedMusicFolder>> SavedMusicFixesAsync()
    {
        // Jellyfin is where they belong: nothing to write.
        if (await _tagTarget.ToJellyfinAsync())
        {
            return [];
        }

        var seeding = await SeedingCheck.CreateAsync(_torrents);

        return await Task.Run(() =>
            _tagTarget.Saved()
                .Select(saved => new SavedMusicTrack(saved.Path, saved.Tags, saved.Parts, CantWriteSaved(saved.Path, seeding)))
                .GroupBy(track => Path.GetDirectoryName(track.Path)!, StringComparer.OrdinalIgnoreCase)
                .Select(group => new SavedMusicFolder(group.Key, SavedName(group.Key, group.First().Tags), group.OrderBy(track => track.Path, StringComparer.OrdinalIgnoreCase).ToList()))
                .OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase)
                .ToList());
    }

    public void StopSavedMusicFixes()
    {
        lock (_savedSync)
        {
            _savedStop?.Cancel();
        }
    }

    public async Task WriteSavedMusicFixesAsync(IReadOnlyCollection<string> folders)
    {
        CancellationToken stop;

        lock (_savedSync)
        {
            if (_savedStop is not null)
            {
                return;
            }

            _savedStop = new CancellationTokenSource();
            stop = _savedStop.Token;
            SavedMusicProgress = new SavedMusicProgress(true, 0, 0, 0, []);
        }

        Changed?.Invoke();

        var problems = new List<string>();
        var done = 0;
        var written = 0;
        var total = 0;

        try
        {
            var wanted = folders.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var list = (await SavedMusicFixesAsync()).Where(folder => wanted.Contains(folder.Folder) && folder.Writable > 0).ToList();

            total = list.Sum(folder => folder.Writable);

            foreach (var folder in list)
            {
                // Between folders only: one that's begun is finished, with its undo kept.
                if (stop.IsCancellationRequested)
                {
                    break;
                }

                // Asked again for each: this can run long enough for a torrent to be added.
                var seeding = await SeedingCheck.CreateAsync(_torrents);
                var folderProblems = new List<string>();
                var writes = new List<(string Path, MusicTags Tags, MusicTagParts Parts, MusicTags Old)>();

                foreach (var track in folder.Tracks.Where(track => track.CantWrite is null))
                {
                    var name = Path.GetFileName(track.Path);
                    var own = MusicTagReader.Read(track.Path);

                    if ((own.Problem ?? CantWriteSaved(track.Path, seeding)) is { } problem)
                    {
                        folderProblems.Add($"{name}: {problem}");
                    }
                    else
                    {
                        // The undo holds the file's own tags, not what Jellyfin shows.
                        writes.Add((track.Path, track.Tags, track.Parts, own));
                    }
                }

                var parts = writes.Aggregate(MusicTagParts.None, (all, write) => all | write.Parts);
                var undo =
                    new MetadataUndo
                    {
                        Kind = MetadataKind.Music,
                        ItemId = folder.Folder,
                        Name = $"{folder.Name}: saved fixes written into the files",
                        Fields = MetadataFields.Album.Select(field => field.Key).Where(key => (MusicAlbumPlanner.Parts(key) & parts) != MusicTagParts.None).ToList(),
                        SavedFixes = true
                    };

                try
                {
                    await WriteTagsAsync(writes, seeding, undo, folderProblems, folder.Folder);
                }
                finally
                {
                    if (undo.Tags.Count > 0)
                    {
                        await SaveUndoAsync(undo);
                    }
                }

                await _history.AddRecordAsync(
                    new HistoryRecord
                    {
                        ActionType = HistoryActionType.MetadataFixed,
                        FileName = folder.Name,
                        LibraryPath = folder.Folder,
                        Success = folderProblems.Count == 0,
                        Message = $"{folder.Name}: saved fixes written into {undo.Tags.Count} file(s)." + (folderProblems.Count > 0 ? " " + string.Join(" ", folderProblems) : string.Empty)
                    });

                problems.AddRange(folderProblems.Select(problem => $"{folder.Name}: {problem}"));
                written += undo.Tags.Count;
                done += folder.Writable;

                SavedMusicProgress = new SavedMusicProgress(true, done, total, written, problems.ToList());
                Changed?.Invoke();
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException or HttpRequestException)
        {
            problems.Add($"It stopped: {exception.Message}");
        }
        finally
        {
            lock (_savedSync)
            {
                _savedStop?.Dispose();
                _savedStop = null;
                SavedMusicProgress = new SavedMusicProgress(false, done, total, written, problems);
            }

            AppLog.Info($"Saved music fixes: {written} file(s) written, {problems.Count} problem(s).");
            Changed?.Invoke();
        }
    }

    private static string? CantWriteSaved(string path, SeedingCheck seeding) =>
        // A torrent can seed the library's own file, without a hardlink.
        seeding.TorrentAt(path) is not null ? "Seeding: changing it would break the torrent"
        : MusicTagTarget.CantWrite(false, path, new MusicTags(), seeding.Check(path).State);

    private static string SavedName(string folder, MusicTags tags) =>
        (tags.AlbumArtist ?? tags.Artist, tags.Album) is ({ Length: > 0 } artist, { Length: > 0 } album)
            ? $"{artist} - {album}"
            : Path.GetFileName(folder);
}
