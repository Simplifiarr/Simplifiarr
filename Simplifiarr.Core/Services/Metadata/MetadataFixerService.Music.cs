using System.Collections.Concurrent;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// The Music tab. An album is its folder: its tracks' tags are read from
/// the files (Jellyfin reads them from there too), it is matched against a
/// MusicBrainz release track by track (or, when MusicBrainz hasn't got it or
/// is down, another source's album), and applying writes the tags into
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

        /// <summary>No source answered, so whether any has the album isn't known.</summary>
        Unanswered
    }

    /// <summary>How one album's lookup went; <paramref name="MusicBrainzUnanswered"/> is null when MusicBrainz wasn't asked.</summary>
    private sealed record MusicLookup(MetadataReview? Review, MusicOutcome Outcome, bool? MusicBrainzUnanswered);

    /// <summary>
    /// Albums in a row MusicBrainz doesn't answer for before the rest are
    /// looked up on the other sources only; albums in a row no source
    /// answers for before the check stops.
    /// </summary>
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

        // When MusicBrainz is busy or down, every album would wait a slow 20
        // seconds for it: after a few in a row it's left out, and when no
        // source answers either, the check stops.
        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var unanswered = 0;
        var musicBrainzUnanswered = 0;
        var musicBrainzDown = false;

        try
        {
            await EachAsync(
                state,
                albums.Select(album => new MetadataItem { Id = album.Folder, Kind = MetadataKind.Music, Name = album.Folder, Path = album.Folder }).ToList(),
                giveUp.Token,
                async (entry, token) =>
                {
                    bool skip;

                    lock (state)
                    {
                        skip = musicBrainzDown;
                    }

                    var lookup = await MusicReviewAsync(musicBrainz, _musicBackups, byFolder[entry.Id], rules, seeding, null, skip, token);

                    lock (state)
                    {
                        unanswered = lookup.Outcome == MusicOutcome.Unanswered ? unanswered + 1 : 0;

                        if (!skip && lookup.MusicBrainzUnanswered is { } notAnswered)
                        {
                            musicBrainzUnanswered = notAnswered ? musicBrainzUnanswered + 1 : 0;
                            musicBrainzDown |= musicBrainzUnanswered >= UnansweredBeforeGivingUp && _musicBackups.Count > 0;
                        }

                        switch (lookup.Outcome)
                        {
                            case MusicOutcome.Listed when lookup.Review is not null:
                                reviews.Add(lookup.Review);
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
            throw new InvalidOperationException(
                _musicBackups.Count == 0
                    ? "MusicBrainz isn't answering right now (it's busy or down), so the check stopped. Try again later."
                    : $"Neither MusicBrainz nor {string.Join(" nor ", _musicBackups.Select(source => source.Name))} is answering right now, so the check stopped. Try again later.");
        }

        return reviews
            .OrderBy(review => review.Match)
            .ThenBy(review => review.Item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// What would change on one album. Not listed: nothing it lacks
    /// (Complete), or every track seeding (Seeding). The other sources are
    /// asked first; MusicBrainz last, only for its ids or an album none of
    /// them has whole, and not at all when <paramref name="skipMusicBrainz"/>
    /// (it hasn't been answering). An id the tracks already have, or one
    /// picked by hand, is looked up on MusicBrainz straight away.
    /// </summary>
    private static async Task<MusicLookup> MusicReviewAsync(
        IMusicBrainzClient musicBrainz,
        IReadOnlyList<IMusicAlbumSource> backups,
        MusicAlbum album,
        MetadataKindRules rules,
        SeedingCheck seeding,
        string? chosenId,
        bool skipMusicBrainz,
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
            return new MusicLookup(null, MusicOutcome.Seeding, false);
        }

        var needed = MusicAlbumPlanner.Needed(writable, rules);

        if (chosenId is null && needed.Count == 0)
        {
            return new MusicLookup(null, MusicOutcome.Complete, false);
        }

        cancellationToken.ThrowIfCancellationRequested();

        MusicMatch? match = null;
        var byId = false;
        var answer = new MusicLookupAnswer();
        var askedMusicBrainz = false;

        // An id picked by hand, or the one every track already has, is used
        // as it is: one lookup, kept for a month.
        var ids = writable.Select(track => track.Tags.MbAlbumId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var known = chosenId ?? (ids.Count == 1 ? ids[0] : null);

        if (!skipMusicBrainz && known is not null)
        {
            askedMusicBrainz = true;

            if (await musicBrainz.GetReleaseAsync(known, answer) is { } release)
            {
                match = MusicBrainzMatcher.Match(album.Tracks, release);
                byId = true;
            }
            else if (chosenId is not null)
            {
                return answer.Unanswered
                    ? new MusicLookup(null, MusicOutcome.Unanswered, true)
                    : new MusicLookup(new MetadataReview { Item = item, Match = MetadataMatch.None, Problem = "MusicBrainz has no release with that id." }, MusicOutcome.Listed, false);
            }
        }

        // The other sources first: they answer quickly and rarely turn a
        // request away, where MusicBrainz allows one a second per address.
        MusicMatch? other = null;
        var backupsUnanswered = true;

        if (chosenId is null && match is not { FitsWholeFolder: true })
        {
            foreach (var backup in backups)
            {
                var backupAnswer = new MusicLookupAnswer();
                var found = (await MusicAlbumLookup.FindAsync(backup, album.Tracks, album.Folder, max: 2, backupAnswer, firstFit: true, cancellationToken)).FirstOrDefault();

                backupsUnanswered &= backupAnswer.Unanswered;

                if (found is { FitsWholeFolder: true } || found is not null && other is null)
                {
                    other = found;
                }

                if (other is { FitsWholeFolder: true })
                {
                    break;
                }
            }
        }

        // MusicBrainz last, for what the others can't give: its ids, or an
        // album none of them has whole. By barcode first, a lookup rather
        // than a search; its release, when it fits, is used over theirs.
        var wantsIds = needed.Contains(MetadataFields.Ids);

        if (!skipMusicBrainz && chosenId is null && match is null && (wantsIds || other is not { FitsWholeFolder: true }))
        {
            askedMusicBrainz = true;

            if (other?.Release.Barcode is { } barcode)
            {
                await foreach (var release in musicBrainz.FindByBarcodeAsync(barcode, album.Tracks.Count, answer, cancellationToken))
                {
                    if (MusicBrainzMatcher.Match(album.Tracks, release) is { FitsWholeFolder: true } byBarcode)
                    {
                        match = byBarcode;
                        break;
                    }
                }
            }

            if (match is null && !answer.Unanswered)
            {
                var found = (await MusicAlbumLookup.FindAsync(musicBrainz, album.Tracks, album.Folder, max: 3, answer, firstFit: true, cancellationToken)).FirstOrDefault();

                match = found is { FitsWholeFolder: true } || other is not { FitsWholeFolder: true } ? found : null;
            }
        }

        if (match is not { FitsWholeFolder: true } && other is not null && (match is null || other.FitsWholeFolder))
        {
            match = other;
        }

        var musicBrainzUnanswered = skipMusicBrainz || answer.Unanswered;

        if (match is null && musicBrainzUnanswered)
        {
            if (backups.Count == 0 || backupsUnanswered)
            {
                return new MusicLookup(
                    new MetadataReview { Item = item, Match = MetadataMatch.None, Problem = "MusicBrainz didn't answer, so it wasn't looked up. Check again later." },
                    MusicOutcome.Unanswered,
                    true);
            }

            return new MusicLookup(
                new MetadataReview
                {
                    Item = item,
                    Match = MetadataMatch.None,
                    Problem = $"MusicBrainz didn't answer and {string.Join(" and ", backups.Select(source => source.Name))} {(backups.Count == 1 ? "hasn't" : "haven't")} got it. Check again later."
                },
                MusicOutcome.Listed,
                true);
        }

        // Genres are usually voted on the album, not on each of its editions,
        // and are only worth asking for when a track lacks them.
        var genres = match?.Release.Genres ?? [];

        // The other source's genres, when it found the same album, save asking MusicBrainz for them.
        if (genres.Count == 0 && match is not null && match != other && other is { FitsWholeFolder: true })
        {
            genres = other.Release.Genres;
        }

        if (match is not null && genres.Count == 0 && needed.Contains(MetadataFields.Genres) && match.Release.ReleaseGroupId is { } group)
        {
            genres = await musicBrainz.GetReleaseGroupGenresAsync(group);
        }

        var note =
            match is not null && match.Release.Source != MusicAlbumSources.MusicBrainz && musicBrainzUnanswered && needed.Contains(MetadataFields.Ids)
                ? "MusicBrainz didn't answer, so its IDs aren't here; check again later to add them."
                : null;

        var review = MusicAlbumPlanner.Plan(item, album.Tracks, unwritable, match, genres, rules, byId, note);

        bool? musicBrainzAnswer = askedMusicBrainz ? musicBrainzUnanswered : null;

        return review.Changes.Count == 0 && review.Match != MetadataMatch.None && review.Problem is null
            ? new MusicLookup(null, MusicOutcome.Complete, musicBrainzAnswer)
            : new MusicLookup(review, MusicOutcome.Listed, musicBrainzAnswer);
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
        var (review, outcome, _) = await MusicReviewAsync(musicBrainz, _musicBackups, album, rules, seeding, chosenId, false, CancellationToken.None);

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
