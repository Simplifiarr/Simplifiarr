using System.Collections.Concurrent;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// The Music tab. An album is its folder: its tracks' tags are read from
/// the files (Jellyfin reads them from there too), it is matched against a
/// MusicBrainz release track by track, and applying writes the tags into
/// the tracks. Seeding tracks are never rewritten: the torrent would break.
/// </summary>
public partial class MetadataFixerService
{
    private sealed record MusicAlbum(string Folder, List<MusicTrack> Tracks);

    private enum MusicOutcome
    {
        Listed,
        Complete,
        Seeding,

        /// <summary>MusicBrainz didn't answer, so whether it has the album isn't known.</summary>
        Unanswered
    }

    /// <summary>Albums in a row MusicBrainz doesn't answer for before the check stops.</summary>
    private const int UnansweredBeforeGivingUp = 3;

    private async Task<List<MetadataReview>> ScanMusicAsync(
        MetadataScanState state,
        SimplifiarrSettings settings,
        MetadataKindRules rules,
        IReadOnlyList<string> locked,
        CancellationToken cancellationToken)
    {
        var musicBrainz = _musicBrainz ?? throw new InvalidOperationException("MusicBrainz isn't available.");

        var albums =
            await Task.Run(
                () => ReadAlbums(MusicCleanupService.LibraryRoots(settings), state, cancellationToken),
                cancellationToken);

        albums = albums.Where(album => !IsLocked(album.Folder, locked)).ToList();

        var seeding = await SeedingCheck.CreateAsync(_torrents);
        var reviews = new ConcurrentBag<MetadataReview>();

        state.Status = null;
        state.Total = albums.Count;
        Changed?.Invoke();

        var byFolder = albums.ToDictionary(album => album.Folder, StringComparer.OrdinalIgnoreCase);

        // When MusicBrainz is busy or down, every album would come back "not
        // found" a slow 20 seconds at a time; a few in a row stop the check.
        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var unanswered = 0;

        try
        {
            await EachAsync(
                state,
                albums.Select(album => new MetadataItem { Id = album.Folder, Kind = MetadataKind.Music, Name = album.Folder, Path = album.Folder }).ToList(),
                giveUp.Token,
                async (entry, token) =>
                {
                    var (review, outcome) = await MusicReviewAsync(musicBrainz, byFolder[entry.Id], rules, seeding, null, token);

                    lock (state)
                    {
                        unanswered = outcome == MusicOutcome.Unanswered ? unanswered + 1 : 0;

                        switch (outcome)
                        {
                            case MusicOutcome.Listed when review is not null:
                                reviews.Add(review);
                                break;
                            case MusicOutcome.Seeding:
                                state.Seeding++;
                                break;
                            case MusicOutcome.Unanswered:
                                break;
                            default:
                                state.Complete++;
                                break;
                        }

                        if (unanswered >= UnansweredBeforeGivingUp)
                        {
                            giveUp.Cancel();
                        }
                    }
                });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("MusicBrainz isn't answering right now (it's busy or down), so the check stopped. Try again later.");
        }

        return reviews
            .OrderBy(review => review.Match)
            .ThenBy(review => review.Item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// What would change on one album. Not listed: nothing it lacks
    /// (Complete), or every track seeding (Seeding).
    /// </summary>
    private static async Task<(MetadataReview? Review, MusicOutcome Outcome)> MusicReviewAsync(
        IMusicBrainzClient musicBrainz,
        MusicAlbum album,
        MetadataKindRules rules,
        SeedingCheck seeding,
        string? chosenId,
        CancellationToken cancellationToken)
    {
        var unwritable =
            album.Tracks
                .Where(track => track.Tags.Problem is not null ||
                                !MusicTagWriter.CanWrite(track.Extension) ||
                                seeding.Check(track.Path).State is SeedState.Seeding or SeedState.Unknown)
                .Select(track => track.Path)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var writable = album.Tracks.Where(track => !unwritable.Contains(track.Path)).ToList();
        var item = MusicAlbumPlanner.Item(album.Folder, album.Tracks);

        if (writable.Count == 0)
        {
            return (null, MusicOutcome.Seeding);
        }

        if (chosenId is null && MusicAlbumPlanner.Needed(writable, rules).Count == 0)
        {
            return (null, MusicOutcome.Complete);
        }

        cancellationToken.ThrowIfCancellationRequested();

        MusicMatch? match = null;
        var byId = false;

        // An id picked by hand, or the one every track already has, is used as it is.
        var ids = writable.Select(track => track.Tags.MbAlbumId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var known = chosenId ?? (ids.Count == 1 ? ids[0] : null);

        if (known is not null)
        {
            if (await musicBrainz.GetReleaseAsync(known) is { } release)
            {
                match = MusicBrainzMatcher.Match(album.Tracks, release);
                byId = true;
            }
            else if (chosenId is not null)
            {
                return (new MetadataReview { Item = item, Match = MetadataMatch.None, Problem = "MusicBrainz has no release with that id." }, MusicOutcome.Listed);
            }
        }

        match ??= (await MusicAlbumLookup.FindAsync(musicBrainz, album.Tracks, album.Folder, max: 3)).FirstOrDefault();

        if (match is null && !musicBrainz.Reachable)
        {
            return (new MetadataReview { Item = item, Match = MetadataMatch.None, Problem = "MusicBrainz didn't answer, so it wasn't looked up. Check again later." }, MusicOutcome.Unanswered);
        }

        // Genres are usually voted on the album, not on each of its editions.
        var genres = match?.Release.Genres ?? [];

        if (match is not null && genres.Count == 0 && rules.IsOn(MetadataFields.Genres) && match.Release.ReleaseGroupId is { } group)
        {
            genres = await musicBrainz.GetReleaseGroupGenresAsync(group);
        }

        var review = MusicAlbumPlanner.Plan(item, album.Tracks, unwritable, match, genres, rules, byId);

        return review.Changes.Count == 0 && review.Match != MetadataMatch.None && review.Problem is null
            ? (null, MusicOutcome.Complete)
            : (review, MusicOutcome.Listed);
    }

    /// <summary>Every album folder in these music libraries, with its tracks' tags.</summary>
    private List<MusicAlbum> ReadAlbums(IReadOnlyList<string> roots, MetadataScanState? state, CancellationToken cancellationToken) =>
        ReadTracks(roots, state, cancellationToken)
            // Loose tracks in the library folder itself aren't an album.
            .Where(track => !roots.Any(root => string.Equals(Path.TrimEndingDirectorySeparator(track.Folder), root, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(track => MusicAnalyzer.AlbumFolder(track.Folder), StringComparer.OrdinalIgnoreCase)
            .Select(group => new MusicAlbum(group.Key, group.ToList()))
            .ToList();

    /// <summary>Every track under these folders, with its tags (from the cache when the file hasn't changed).</summary>
    private List<MusicTrack> ReadTracks(IReadOnlyList<string> roots, MetadataScanState? state, CancellationToken cancellationToken)
    {
        var files = new List<(string Root, FileInfo File)>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };

        foreach (var root in roots.Where(Directory.Exists))
        {
            try
            {
                files.AddRange(
                    new DirectoryInfo(root).EnumerateFiles("*", options)
                        .Where(file => MusicFormats.IsAudio(file.Extension))
                        .Select(file => (root, file)));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"Couldn't read {root}: {exception.Message}");
            }
        }

        var tags =
            MusicTagCache.Read(
                _musicTagCache,
                files.Select(entry => entry.File).ToList(),
                (done, total) =>
                {
                    if (state is not null)
                    {
                        state.Status = $"Reading tags: {done:N0} of {total:N0}";
                        Changed?.Invoke();
                    }
                },
                keepOthers: true,
                cancellationToken: cancellationToken);

        return files
            .Select(entry => new MusicTrack
            {
                Path = entry.File.FullName,
                Folder = entry.File.DirectoryName ?? entry.Root,
                Extension = entry.File.Extension,
                SizeBytes = entry.File.Length,
                LastWriteUtc = entry.File.LastWriteTimeUtc,
                LibraryRoot = entry.Root,
                Tags = tags[entry.File.FullName]
            })
            .ToList();
    }

    private async Task<MetadataReview> RecheckMusicAsync(string folder, string? chosenId)
    {
        var musicBrainz = _musicBrainz ?? throw new InvalidOperationException("MusicBrainz isn't available.");
        var settings = await _settings.GetSettingsAsync();
        var rules = settings.MetadataRules.For(MetadataKind.Music);

        if (!Directory.Exists(folder))
        {
            throw new InvalidOperationException("Its folder isn't there any more.");
        }

        // Read as one album, disc folders and all.
        var album = new MusicAlbum(folder, await Task.Run(() => ReadTracks([folder], null, CancellationToken.None)));

        if (album.Tracks.Count == 0)
        {
            throw new InvalidOperationException("It has no tracks any more.");
        }

        var seeding = await SeedingCheck.CreateAsync(_torrents);
        var (review, outcome) = await MusicReviewAsync(musicBrainz, album, rules, seeding, chosenId, CancellationToken.None);

        if (outcome == MusicOutcome.Unanswered)
        {
            throw new InvalidOperationException("MusicBrainz isn't answering right now (it's busy or down). Try again later.");
        }

        if (outcome == MusicOutcome.Seeding)
        {
            throw new InvalidOperationException("Every track of it is seeding, so its tags can't be changed without breaking the torrent.");
        }

        review ??= new MetadataReview { Item = MusicAlbumPlanner.Item(folder, album.Tracks), Match = MetadataMatch.Exact, MatchSource = MusicAlbumPlanner.SourceName };

        var state = State(MetadataKind.Music);

        lock (state)
        {
            state.Reviews.RemoveAll(existing => existing.Item.Id == folder);

            if (outcome == MusicOutcome.Listed)
            {
                state.Reviews.Add(review);
            }
        }

        Changed?.Invoke();

        return review;
    }

    private async Task<(MetadataUndo Undo, List<string> Problems)> ApplyMusicAsync(MetadataReview review, List<MetadataChange> changes)
    {
        var item = review.Item;

        var undo = new MetadataUndo
        {
            Kind = MetadataKind.Music,
            ItemId = item.Id,
            Name = item.DisplayName,
            Fields = changes.Select(change => change.Field).ToList()
        };

        var problems = new List<string>();

        if (review.Album is null || !Directory.Exists(item.Path))
        {
            problems.Add(review.Album is null ? "check it again first." : "its folder isn't there any more.");

            return (undo, problems);
        }

        var chosen = changes.Select(change => change.Field).ToHashSet();
        var seeding = await SeedingCheck.CreateAsync(_torrents);

        foreach (var track in review.Album.Tracks)
        {
            var parts = MusicAlbumPlanner.Parts(track.Fields.Where(chosen.Contains));
            var name = Path.GetFileName(track.Path);

            if (parts == MusicTagParts.None)
            {
                continue;
            }

            if (!File.Exists(track.Path))
            {
                problems.Add($"{name} isn't there any more.");

                continue;
            }

            // Its tags as they are now, in case something changed them since the check.
            var now = MusicTagReader.Read(track.Path);

            if (now.Problem is not null)
            {
                problems.Add($"{name}: {now.Problem}.");

                continue;
            }

            var tags = now.Copy();
            MusicAlbumPlanner.Take(tags, track.New, parts);

            if (await MusicTagWriter.WriteAsync(track.Path, tags, seeding, parts) is { } problem)
            {
                problems.Add($"{name}: {problem}");
            }
            else
            {
                undo.Tags.Add(new MetadataUndoTags { Path = track.Path, Parts = parts, Old = now });
            }
        }

        if (undo.Tags.Count > 0)
        {
            await TellJellyfinAsync(item.Path);
        }

        return (undo, problems);
    }

    /// <summary>Puts the tags an apply changed back as they were.</summary>
    private async Task UndoTagsAsync(MetadataUndo undo, List<string> problems)
    {
        if (undo.Tags.Count == 0)
        {
            return;
        }

        var seeding = await SeedingCheck.CreateAsync(_torrents);

        foreach (var track in undo.Tags)
        {
            if (!File.Exists(track.Path))
            {
                problems.Add($"{Path.GetFileName(track.Path)} isn't there any more.");

                continue;
            }

            if (await MusicTagWriter.WriteAsync(track.Path, track.Old, seeding, track.Parts) is { } problem)
            {
                problems.Add($"{Path.GetFileName(track.Path)}: {problem}");
            }
        }

        await TellJellyfinAsync(undo.ItemId);
    }

    /// <summary>Asks Jellyfin to read the album's tracks again; if it can't be asked, its next scan does.</summary>
    private async Task TellJellyfinAsync(string folder)
    {
        try
        {
            await _jellyfin.FoldersChangedAsync([folder]);
        }
        catch (InvalidOperationException exception)
        {
            AppLog.Info($"Jellyfin wasn't told about {folder}: {exception.Message}");
        }
    }
}
