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

    /// <summary>
    /// How one album's lookup went; <paramref name="MusicBrainzUnanswered"/> is
    /// null when MusicBrainz wasn't asked. <paramref name="MusicBrainzLater"/>:
    /// it was needed (for its ids, or an album the others haven't got whole)
    /// but didn't answer or was left out, so it's worth asking again.
    /// </summary>
    private sealed record MusicLookup(MetadataReview? Review, MusicOutcome Outcome, bool? MusicBrainzUnanswered, bool MusicBrainzLater = false);

    /// <summary>
    /// Albums in a row MusicBrainz doesn't answer for before the rest are
    /// looked up on the other sources only; albums in a row no source
    /// answers for before the check stops.
    /// </summary>
    private const int UnansweredBeforeGivingUp = 3;

    /// <summary>What was said about albums' tracks lined up by number, by album folder; kept until the app restarts.</summary>
    private readonly ConcurrentDictionary<string, MusicTrackAnswers> _trackAnswers = new(StringComparer.OrdinalIgnoreCase);

    public async Task<MetadataReview> AnswerTrackAsync(MetadataReview review, string trackPath, bool same)
    {
        var answers = _trackAnswers.GetOrAdd(review.Item.Path, _ => new MusicTrackAnswers());

        lock (answers)
        {
            (same ? answers.NotOnIt : answers.Same).Remove(trackPath);
            (same ? answers.Same : answers.NotOnIt).Add(trackPath);
        }

        // The same release again (a MusicBrainz one by its id, kept for a month).
        var chosen = review.MatchSource == MusicAlbumSources.MusicBrainz && Guid.TryParse(review.MatchId, out _) ? review.MatchId : null;

        try
        {
            return await RecheckMusicAsync(review.Item.Path, chosen);
        }
        finally
        {
            Remember(MetadataKind.Music);
        }
    }

    private async Task<(List<MetadataReview> Reviews, List<string> Later)> ScanMusicAsync(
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

        // Anything Jellyfin didn't have when it was fixed goes now.
        await _tagTarget.SendPendingAsync();

        var seeding = await SeedingCheck.CreateAsync(_torrents);
        var toJellyfin = await _tagTarget.ToJellyfinAsync();
        var reviews = new ConcurrentBag<MetadataReview>();
        var later = new ConcurrentBag<string>();

        state.Status = null;
        state.Total = albums.Count;
        state.TracksTotal = albums.Sum(album => album.Tracks.Count);
        Changed?.Invoke();

        var byFolder = albums.ToDictionary(album => album.Folder, StringComparer.OrdinalIgnoreCase);
        var backups = MusicBackupsFor(rules);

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

                    // With MusicBrainz the only source, a busy MusicBrainz is waited out rather than
                    // left for later: leaving it out would leave nothing to ask.
                    var lookup = await MusicReviewAsync(musicBrainz, backups, _listener, byFolder[entry.Id], rules, seeding, toJellyfin, null, skip, token, _trackAnswers.GetValueOrDefault(entry.Id), patient: backups.Count == 0, fresh: _freshStart.For(entry.Id));

                    if (lookup.MusicBrainzLater)
                    {
                        later.Add(entry.Id);
                    }

                    lock (state)
                    {
                        state.TracksDone += byFolder[entry.Id].Tracks.Count;
                        unanswered = lookup.Outcome == MusicOutcome.Unanswered ? unanswered + 1 : 0;

                        if (!skip && lookup.MusicBrainzUnanswered is { } notAnswered)
                        {
                            musicBrainzUnanswered = notAnswered ? musicBrainzUnanswered + 1 : 0;
                            musicBrainzDown |= musicBrainzUnanswered >= UnansweredBeforeGivingUp && backups.Count > 0;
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
                backups.Count == 0
                    ? "MusicBrainz isn't answering right now (it's busy or down), so the check stopped. Try again later."
                    : $"Neither MusicBrainz nor {string.Join(" nor ", backups.Select(source => source.Name))} is answering right now, so the check stopped. Try again later.");
        }

        var sorted =
            reviews
                .OrderBy(review => review.Match)
                .ThenBy(review => review.Item.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

        return (sorted, later.Order(StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>The going back over albums MusicBrainz didn't answer for, while it runs.</summary>
    private CancellationTokenSource? _catchUp;

    /// <summary>How long it waits before going back over them, and between rounds nothing was answered in.</summary>
    public TimeSpan MusicCatchUpPause { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The longest it keeps going back.</summary>
    private static readonly TimeSpan CatchUpFor = TimeSpan.FromHours(1);

    /// <summary>Albums in a row MusicBrainz doesn't answer for before a round stops and waits.</summary>
    private const int MissesBeforeWaiting = 5;

    /// <summary>Rounds in a row it answers nothing in before it's left until the next check.</summary>
    private const int QuietRoundsBeforeGivingUp = 3;

    public void StopMusicCatchUp()
    {
        try
        {
            _catchUp?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // It had just finished.
        }
    }

    /// <summary>
    /// After a check, goes back over the albums MusicBrainz was needed for
    /// but didn't answer, one at a time, waiting out its pauses; each album
    /// that gets its answer is looked at again on the list, so the rest can
    /// be applied meanwhile. It stops when every album has its answer, after
    /// rounds in a row with none, after an hour, or at the next check.
    /// </summary>
    private async Task CatchUpMusicAsync(IReadOnlyList<string> folders, MetadataKindRules rules)
    {
        if (folders.Count == 0 || _musicBrainz is not { } musicBrainz)
        {
            return;
        }

        var stop = new CancellationTokenSource();
        Interlocked.Exchange(ref _catchUp, stop)?.Cancel();

        var token = stop.Token;
        var state = State(MetadataKind.Music);
        var left = folders.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var until = DateTime.UtcNow + CatchUpFor;

        void Left()
        {
            lock (state)
            {
                state.MusicBrainzLeft = left.Count;
            }

            Changed?.Invoke();
        }

        lock (state)
        {
            state.CatchUpNote = null;
        }

        Left();

        try
        {
            await Task.Delay(MusicCatchUpPause, token);

            var seeding = await SeedingCheck.CreateAsync(_torrents);
            var toJellyfin = await _tagTarget.ToJellyfinAsync();
            var quietRounds = 0;

            while (left.Count > 0 && quietRounds < QuietRoundsBeforeGivingUp && DateTime.UtcNow < until)
            {
                var answered = 0;
                var missesInRow = 0;

                foreach (var folder in left.ToList())
                {
                    token.ThrowIfCancellationRequested();

                    var album = Directory.Exists(folder) ? new MusicAlbum(folder, await Task.Run(() => ReadAlbumTracks(folder, token), token)) : null;

                    if (album is null || album.Tracks.Count == 0)
                    {
                        left.Remove(folder);
                        Left();

                        continue;
                    }

                    var lookup = await MusicReviewAsync(musicBrainz, MusicBackupsFor(rules), _listener, album, rules, seeding, toJellyfin, null, false, token, _trackAnswers.GetValueOrDefault(folder), patient: true, fresh: _freshStart.For(folder));

                    // Stopped (or the history reset) while it was answering: not put on the list.
                    token.ThrowIfCancellationRequested();

                    if (lookup.MusicBrainzLater)
                    {
                        if (++missesInRow >= MissesBeforeWaiting)
                        {
                            break;
                        }

                        continue;
                    }

                    missesInRow = 0;
                    answered++;
                    left.Remove(folder);

                    lock (state)
                    {
                        state.Reviews.RemoveAll(existing => existing.Item.Id == folder);

                        switch (lookup.Outcome)
                        {
                            case MusicOutcome.Listed when lookup.Review is not null:
                                if (_decisions.Screen(MetadataKind.Music, lookup.Review) is { } kept)
                                {
                                    state.Reviews.Add(kept);
                                }
                                else
                                {
                                    state.Decided++;
                                }

                                break;
                            case MusicOutcome.Complete:
                                state.Complete++;
                                break;
                            case MusicOutcome.Seeding:
                                state.Seeding++;
                                break;
                        }
                    }

                    Left();
                    Remember(MetadataKind.Music);
                }

                quietRounds = answered == 0 ? quietRounds + 1 : 0;

                // It stopped answering: give it time before the next round.
                if (left.Count > 0 && (answered == 0 || missesInRow >= MissesBeforeWaiting))
                {
                    await Task.Delay(MusicCatchUpPause * 12, token);
                }
            }

            if (left.Count > 0)
            {
                lock (state)
                {
                    state.CatchUpNote =
                        $"MusicBrainz didn't answer for {(left.Count == 1 ? "one album" : $"{left.Count} albums")}, so {(left.Count == 1 ? "it has" : "they have")} the other sites' tags but not its IDs. Check again later to add them.";
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped, or a new check began.
        }
        catch (Exception exception)
        {
            AppLog.Warn($"Going back to MusicBrainz stopped: {exception.Message}");
        }
        finally
        {
            lock (state)
            {
                state.MusicBrainzLeft = 0;
            }

            Interlocked.CompareExchange(ref _catchUp, null, stop);
            Remember(MetadataKind.Music);
            stop.Dispose();
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// What would change on one album. Not listed: nothing it lacks
    /// (Complete), or every track seeding (Seeding). The other sources are
    /// asked first; MusicBrainz last, only for its ids or an album none of
    /// them has whole, and not at all when <paramref name="skipMusicBrainz"/>
    /// (it hasn't been answering). An id the tracks already have, or one
    /// picked by hand, is looked up on MusicBrainz straight away.
    /// <paramref name="fresh"/> (the history was reset): the album is
    /// searched for even when its tracks have an id, and that release is
    /// only used when nothing found fits better.
    /// </summary>
    private static async Task<MusicLookup> MusicReviewAsync(
        IMusicBrainzClient musicBrainz,
        IReadOnlyList<IMusicAlbumSource> backups,
        MusicListener? listener,
        MusicAlbum album,
        MetadataKindRules rules,
        SeedingCheck seeding,
        bool toJellyfin,
        string? chosenId,
        bool skipMusicBrainz,
        CancellationToken cancellationToken,
        MusicTrackAnswers? answers = null,
        bool patient = false,
        bool fresh = false)
    {
        // Fixes that go to Jellyfin leave the files alone, seeding or not.
        var unwritable =
            album.Tracks
                .Where(track => MusicTagTarget.CantWrite(toJellyfin, track.Path, track.Tags, seeding.Check(track.Path).State) is not null)
                .Select(track => track.Path)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var writable = album.Tracks.Where(track => !unwritable.Contains(track.Path)).ToList();
        var item = MusicAlbumPlanner.Item(album.Folder, album.Tracks);

        if (writable.Count == 0)
        {
            return new MusicLookup(null, MusicOutcome.Seeding, false);
        }

        var needed = MusicAlbumPlanner.Needed(writable, rules);

        // Listening to every track (Settings): even an album with nothing
        // missing is listened to, for a track that's another song than its
        // tags say. Each track is listened to once, so a check stays quick.
        var everyTrack = listener is not null && await listener.EveryTrackAsync();

        // Discs in folders of their own are put in one, tags complete or not.
        if (chosenId is null && needed.Count == 0 && MusicAlbumPlanner.DiscMoves(album.Tracks).Count == 0)
        {
            if (everyTrack && MusicListener.Mismatches(writable, await listener!.HearAsync(writable, cancellationToken)) is { Count: > 0 } wrong)
            {
                return new MusicLookup(
                    new MetadataReview { Item = item, Match = MetadataMatch.Unsure, SoundMismatches = wrong },
                    MusicOutcome.Listed,
                    false);
            }

            return new MusicLookup(null, MusicOutcome.Complete, false);
        }

        cancellationToken.ThrowIfCancellationRequested();

        MusicMatch? match = null;
        var byId = false;
        var answer = new MusicLookupAnswer { Patient = patient };
        var askedMusicBrainz = false;

        // An id picked by hand, or the one every track already has, is used
        // as it is: one lookup, kept for a month.
        var ids = writable.Select(track => track.Tags.MbAlbumId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var known = chosenId ?? (ids.Count == 1 ? ids[0] : null);

        // Looked up as if new: the release the tracks' id names, to compare with what's found.
        MusicMatch? had = null;

        if (!skipMusicBrainz && known is not null)
        {
            askedMusicBrainz = true;

            if (await musicBrainz.GetReleaseAsync(known, answer) is { } release)
            {
                var named = MusicBrainzMatcher.Match(album.Tracks, release, chosen: true);

                if (fresh && chosenId is null)
                {
                    had = named;
                }
                else
                {
                    match = named;
                    byId = true;
                }
            }
            else if (chosenId is not null)
            {
                return answer.Unanswered
                    ? new MusicLookup(null, MusicOutcome.Unanswered, true, true)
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
                var found = (await MusicAlbumLookup.FindAsync(musicBrainz, album.Tracks, album.Folder, max: 2, answer, firstFit: true, cancellationToken)).FirstOrDefault();

                match = found is { FitsWholeFolder: true } || other is not { FitsWholeFolder: true } ? found : null;
            }
        }

        if (match is not { FitsWholeFolder: true } && other is not null && (match is null || other.FitsWholeFolder))
        {
            match = other;
        }

        // The release it had stays unless what was found fits better: on a tie,
        // another edition would only swap its ids. Another site's album has
        // no ids, so it only takes over from one that doesn't fit the folder.
        if (had is not null)
        {
            var better =
                match is not null &&
                (match.Release.Source == MusicAlbumSources.MusicBrainz || !had.FitsWholeFolder) &&
                Better(match, had) == match;

            if (!better)
            {
                match = had;
                byId = true;
            }
        }

        // Where names couldn't settle it (not found, part of the folder, a
        // track lined up only by its number), the tracks' sound can: the
        // recordings they're heard as, and the releases those are on.
        var hearing = MusicHearing.None;

        if (listener is not null && !skipMusicBrainz && chosenId is null && !answer.Unanswered && (everyTrack || NeedsListening(match)))
        {
            (match, hearing) = await ListenAsync(musicBrainz, listener, album.Tracks, everyTrack ? writable : ToListenTo(match, writable), match, byId, answer, cancellationToken);
        }
        else if (everyTrack)
        {
            // MusicBrainz left out or not answering: no release can be found
            // by sound now, but every track is still listened to, for one
            // that's another song than its tags say.
            hearing = await listener!.HearAsync(writable, cancellationToken);
        }

        // Some tracks aren't on this release: another edition of the same
        // album (the deluxe, another country's) may have every one. One request.
        if (!skipMusicBrainz && chosenId is null && !answer.Unanswered &&
            match is { Release.Source: MusicAlbumSources.MusicBrainz, Unmatched.Count: > 0, Release.ReleaseGroupId: { } editionsOf })
        {
            match = await OtherEditionAsync(musicBrainz, album.Tracks, match, editionsOf, hearing, answer);
        }

        var musicBrainzUnanswered = skipMusicBrainz || answer.Unanswered;

        if (match is null && musicBrainzUnanswered)
        {
            if (backups.Count == 0 || backupsUnanswered)
            {
                return new MusicLookup(
                    new MetadataReview { Item = item, Match = MetadataMatch.None, Problem = "MusicBrainz didn't answer, so it wasn't looked up. Check again later." },
                    MusicOutcome.Unanswered,
                    true,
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
                true,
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
                ? patient
                    ? "MusicBrainz didn't answer, so its IDs aren't here yet. Check it again later."
                    : "MusicBrainz didn't answer, so its IDs aren't here yet; it's asked again once the check is done."
                : null;

        var review = MusicAlbumPlanner.Plan(item, album.Tracks, unwritable, match, genres, rules, byId, note, answers);

        if (hearing.Tracks.Count > 0)
        {
            var newTitles = (review.Album?.Tracks ?? []).ToDictionary(track => track.Path, track => track.New.Title, StringComparer.OrdinalIgnoreCase);

            review.SoundMismatches = MusicListener.Mismatches(writable, hearing, newTitles);
        }

        bool? musicBrainzAnswer = askedMusicBrainz ? musicBrainzUnanswered : null;
        var later = chosenId is null && musicBrainzUnanswered && (wantsIds || match is not { FitsWholeFolder: true });

        review.WaitingForMusicBrainz = later && review.Changes.Count == 0;

        // Found, and nothing would change: nothing to look at, whatever its
        // notes say. Unless it's waiting for MusicBrainz, or the release fits
        // only part of the folder (that needs someone to say what it is).
        var nothingToDo =
            review.Changes.Count == 0 && review.Match != MetadataMatch.None && review.Questions.Count == 0 && review.SoundMismatches.Count == 0 &&
            !review.WaitingForMusicBrainz && match is { FitsWholeFolder: true };

        return nothingToDo
            ? new MusicLookup(null, MusicOutcome.Complete, musicBrainzAnswer, later)
            : new MusicLookup(review, MusicOutcome.Listed, musicBrainzAnswer, later);
    }

    /// <summary>Not found, found for only part of the folder, or a track lined up only by its number.</summary>
    private static bool NeedsListening(MusicMatch? match) =>
        match is null || !match.FitsWholeFolder || match.Unmatched.Count > 0 || match.Tracks.Any(track => track.By == MusicTrackMatchedBy.Number);

    /// <summary>Every track when nothing was found; otherwise only the ones names didn't settle.</summary>
    private static List<MusicTrack> ToListenTo(MusicMatch? match, List<MusicTrack> writable)
    {
        if (match is null || !match.FitsWholeFolder)
        {
            return writable;
        }

        var unsure = match.Unmatched.Concat(match.Tracks.Where(track => track.By == MusicTrackMatchedBy.Number).Select(track => track.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return writable.Where(track => unsure.Contains(track.Path)).ToList();
    }

    /// <summary>
    /// The match made surer by the tracks' sound: the release it had, lined
    /// up again by the recordings heard; or a release most of the tracks
    /// were heard on, when that fits better.
    /// </summary>
    private static async Task<(MusicMatch? Match, MusicHearing Hearing)> ListenAsync(
        IMusicBrainzClient musicBrainz,
        MusicListener listener,
        IReadOnlyList<MusicTrack> tracks,
        IReadOnlyList<MusicTrack> listenTo,
        MusicMatch? match,
        bool byId,
        MusicLookupAnswer answer,
        CancellationToken cancellationToken)
    {
        var hearing = await listener.HearAsync(listenTo, cancellationToken);

        if (hearing.Tracks.Count == 0)
        {
            return (match, hearing);
        }

        var recordings = hearing.Recordings;

        // Only MusicBrainz's releases carry recording ids.
        if (match is { Release.Source: MusicAlbumSources.MusicBrainz } had)
        {
            match = Better(MusicBrainzMatcher.Match(tracks, had.Release, byId, recordings), had);
        }

        foreach (var id in hearing.Releases.Where(id => !string.Equals(id, match?.Release.Id, StringComparison.OrdinalIgnoreCase)).Take(2))
        {
            if (match is { FitsWholeFolder: true, Unmatched.Count: 0 } && match.Tracks.All(track => track.By != MusicTrackMatchedBy.Number))
            {
                break;
            }

            if (await musicBrainz.GetReleaseAsync(id, answer) is { } release)
            {
                match = Better(MusicBrainzMatcher.Match(tracks, release, heard: recordings), match);
            }
        }

        return (match, hearing);
    }

    /// <summary>The edition of the album that fits the folder best: the one it had, unless another fits better.</summary>
    private static async Task<MusicMatch> OtherEditionAsync(
        IMusicBrainzClient musicBrainz,
        IReadOnlyList<MusicTrack> tracks,
        MusicMatch match,
        string releaseGroupId,
        MusicHearing hearing,
        MusicLookupAnswer answer)
    {
        var heard = hearing.Tracks.Count > 0 ? hearing.Recordings : null;
        var best = match;

        foreach (var edition in await musicBrainz.GetEditionsAsync(releaseGroupId, answer))
        {
            if (!string.Equals(edition.Id, match.Release.Id, StringComparison.OrdinalIgnoreCase) &&
                MusicBrainzMatcher.Match(tracks, edition, heard: heard) is { } other &&
                other.Unmatched.Count < best.Unmatched.Count)
            {
                best = Better(other, best) ?? best;
            }
        }

        return best;
    }

    /// <summary>The one that fits the whole folder, then the higher score; the one already had on a tie.</summary>
    private static MusicMatch? Better(MusicMatch candidate, MusicMatch? had) =>
        // At least a third of the folder, as for a search, to be worth showing.
        had is null ? (candidate.Tracks.Count > 0 && candidate.Tracks.Count * 3 >= candidate.Tracks.Count + candidate.Unmatched.Count ? candidate : null)
        : candidate.FitsWholeFolder != had.FitsWholeFolder ? (candidate.FitsWholeFolder ? candidate : had)
        : candidate.Score > had.Score || (candidate.Score == had.Score && Sure(candidate) > Sure(had)) ? candidate
        : had;

    // Tracks lined up by more than their number.
    private static int Sure(MusicMatch match) => match.Tracks.Count(track => track.By != MusicTrackMatchedBy.Number);

    /// <summary>Every album folder in these music libraries, with its tracks' tags.</summary>
    private List<MusicAlbum> ReadAlbums(IReadOnlyList<string> roots, MetadataScanState? state, CancellationToken cancellationToken) =>
        ReadTracks(roots, state, cancellationToken)
            // Loose tracks in the library folder itself aren't an album.
            .Where(track => !roots.Any(root => string.Equals(Path.TrimEndingDirectorySeparator(track.Folder), root, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(track => MusicAnalyzer.AlbumFolder(track.Folder), StringComparer.OrdinalIgnoreCase)
            // An album's discs in folders of their own beside each other
            // ("Grey Tide Disc 1", "Grey Tide Disc 2") are one album, under its first disc's folder.
            .GroupBy(group => MusicAnalyzer.JoinedFolder(group.Key) ?? group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(set =>
            {
                var folders = set.OrderBy(group => MusicAnalyzer.DiscInName(group.Key)?.Disc ?? 0).ToList();

                return new MusicAlbum(folders[0].Key, folders.SelectMany(group => group).ToList());
            })
            .ToList();

    /// <summary>
    /// The folders an album is in: its own, and when it's named for one of
    /// its discs ("Grey Tide Disc 1"), the other discs' folders beside it.
    /// </summary>
    private static List<string> DiscSiblings(string folder)
    {
        var joined = MusicAnalyzer.JoinedFolder(folder);

        if (joined is null || Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder)) is not { } parent || !Directory.Exists(parent))
        {
            return [folder];
        }

        try
        {
            var siblings =
                Directory.EnumerateDirectories(parent)
                    .Where(other => string.Equals(MusicAnalyzer.JoinedFolder(other), joined, StringComparison.OrdinalIgnoreCase))
                    .ToList();

            return siblings.Count > 0 ? siblings : [folder];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [folder];
        }
    }

    /// <summary>
    /// One album's tracks: its own folder and its disc folders, the same
    /// tracks a scan put on its card. An artist folder's loose tracks don't
    /// take in the artist's albums below them.
    /// </summary>
    private List<MusicTrack> ReadAlbumTracks(string folder, CancellationToken cancellationToken)
    {
        var folders = DiscSiblings(folder);

        return ReadTracks(folders, null, cancellationToken)
            .Where(track => folders.Any(album => MusicAnalyzer.InAlbum(album, track.Folder)))
            .ToList();
    }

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

        // As Jellyfin shows them: with the fixes sent there, found again for files moved since.
        _tagTarget.Reattach(files.Select(entry => entry.File));
        var shown = _tagTarget.Overlay(tags);

        return files
            .Select(entry => new MusicTrack
            {
                Path = entry.File.FullName,
                Folder = entry.File.DirectoryName ?? entry.Root,
                Extension = entry.File.Extension,
                SizeBytes = entry.File.Length,
                LastWriteUtc = entry.File.LastWriteTimeUtc,
                LibraryRoot = entry.Root,
                Tags = shown[entry.File.FullName]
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
        var album = new MusicAlbum(folder, await Task.Run(() => ReadAlbumTracks(folder, CancellationToken.None)));

        if (album.Tracks.Count == 0)
        {
            throw new InvalidOperationException("It has no tracks any more.");
        }

        var seeding = await SeedingCheck.CreateAsync(_torrents);
        var toJellyfin = await _tagTarget.ToJellyfinAsync();
        // Someone is waiting on this one: MusicBrainz's pauses are waited out.
        var (review, outcome, _, later) = await MusicReviewAsync(musicBrainz, MusicBackupsFor(rules), _listener, album, rules, seeding, toJellyfin, chosenId, false, CancellationToken.None, _trackAnswers.GetValueOrDefault(folder), patient: true, fresh: _freshStart.For(folder));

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
            // Asked afresh and no answer: what MusicBrainz said before is better than nothing.
            if (later && FreshLookups.Active &&
                state.Reviews.Any(existing => existing.Item.Id == folder && existing.MatchSource == MusicAlbumSources.MusicBrainz))
            {
                throw new InvalidOperationException("MusicBrainz isn't answering right now (it's busy or down), so the album is left as it was. Try again later.");
            }

            Relist(state, folder, outcome == MusicOutcome.Listed ? _decisions.Screen(MetadataKind.Music, review) : null);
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
        var writes = new List<(string Path, MusicTags Tags, MusicTagParts Parts, MusicTags Old)>();

        // Discs put in one folder first, then tagged where they are: undo
        // puts the tags back, then moves them back.
        var moved =
            chosen.Contains(MetadataFields.DiscFolders) && review.DiscMoves.Count > 0
                ? JoinDiscFolders(review.DiscMoves, seeding, undo, problems)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // What was sent to Jellyfin for a track goes with it.
        _tagTarget.Moved(undo.Moves.Select(move => (move.From, move.To)));

        foreach (var track in review.Album.Tracks)
        {
            var parts = MusicAlbumPlanner.Parts(track.Fields.Where(chosen.Contains));
            var path = moved.GetValueOrDefault(track.Path) ?? track.Path;
            var name = Path.GetFileName(path);

            if (parts == MusicTagParts.None)
            {
                continue;
            }

            if (!File.Exists(path))
            {
                problems.Add($"{name} isn't there any more.");

                continue;
            }

            // Its tags as they are now, in case something changed them since the check.
            var now = _tagTarget.Read(path);

            if (now.Problem is not null)
            {
                problems.Add($"{name}: {now.Problem}.");

                continue;
            }

            var tags = now.Copy();
            MusicAlbumPlanner.Take(tags, track.New, parts);
            writes.Add((path, tags, parts, now));
        }

        if (moved.Count == 0)
        {
            await WriteTagsAsync(writes, seeding, undo, problems, item.Path);

            return (undo, problems);
        }

        // Moved tracks are new to Jellyfin: their fixes wait until it has read them.
        await WriteTagsAsync(writes, seeding, undo, problems, item.Path, tellJellyfin: false, waitingIsFine: true);

        try
        {
            await _jellyfin.ReportMovedAsync(undo.Moves.Select(move => (move.From, move.To)).ToList());
            _ = SendPendingLaterAsync();
        }
        catch (InvalidOperationException exception)
        {
            AppLog.Info($"Jellyfin wasn't told about the discs of {item.Path} put in one folder: {exception.Message}");
        }

        AppLog.Info($"Put the discs of {item.Path} in one folder: {moved.Count} track(s) moved.");

        return (undo, problems);
    }

    /// <summary>
    /// Moves an album's disc folders' tracks into one folder, then whatever
    /// else was in them (covers, logs) that doesn't clash with a file there,
    /// and removes the disc folders left empty. Nothing moves when a track is
    /// seeding (it would break the torrent) or the folder already holds
    /// another album's tracks. Returns where each track went.
    /// </summary>
    private static Dictionary<string, string> JoinDiscFolders(IReadOnlyList<MusicMove> moves, SeedingCheck seeding, MetadataUndo undo, List<string> problems)
    {
        var moved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // The album's folder; each disc goes in a "CD 01" folder inside it.
        var into = MusicAnalyzer.AlbumFolder(Path.GetDirectoryName(moves[0].To)!);
        var from = moves.Select(move => Path.GetDirectoryName(move.From)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (moves.FirstOrDefault(move => seeding.Check(move.From).State is SeedState.Seeding or SeedState.Unknown) is { } seeded)
        {
            problems.Add($"{Path.GetFileName(seeded.From)} is seeding, so the discs weren't put in one folder: moving it would break the torrent.");

            return moved;
        }

        if (Directory.Exists(into) && Directory.EnumerateFiles(into, "*", SearchOption.AllDirectories).Any(file => MusicFormats.IsAudio(Path.GetExtension(file))))
        {
            problems.Add($"there are tracks in \"{Path.GetFileName(into)}\" already, so the discs weren't put in it.");

            return moved;
        }

        void Move(string source, string to)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Move(source, to);
            undo.Moves.Add(new MetadataUndoMove { From = source, To = to });
        }

        foreach (var move in moves)
        {
            try
            {
                if (!File.Exists(move.From))
                {
                    problems.Add($"{Path.GetFileName(move.From)} isn't there any more.");
                }
                else if (File.Exists(move.To))
                {
                    problems.Add($"{Path.GetFileName(move.From)}: there's already a file of that name in \"{Path.GetFileName(Path.GetDirectoryName(move.To))}\", so it was left.");
                }
                else
                {
                    Move(move.From, move.To);
                    moved[move.From] = move.To;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{Path.GetFileName(move.From)} couldn't be moved ({exception.Message}).");
            }
        }

        foreach (var folder in from.Where(Directory.Exists))
        {
            try
            {
                // A cover or log goes too, unless the folder has one of its name already (the first disc's).
                foreach (var file in Directory.EnumerateFiles(folder).ToList())
                {
                    var to = Path.Combine(into, Path.GetFileName(file));

                    if (!File.Exists(to) && !MusicFormats.IsAudio(Path.GetExtension(file)))
                    {
                        Move(file, to);
                    }
                }

                if (!Directory.EnumerateFileSystemEntries(folder).Any())
                {
                    Directory.Delete(folder);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Info($"{folder} wasn't tidied after its tracks moved: {exception.Message}");
            }
        }

        return moved;
    }

    /// <summary>How many releases a split looks at, at most: each is a MusicBrainz request (kept a month).</summary>
    private const int SplitReleasesAtMost = 20;

    public async Task<MusicSplit> PlanSplitAsync(MetadataReview review, CancellationToken cancellationToken = default)
    {
        var musicBrainz = _musicBrainz ?? throw new InvalidOperationException("MusicBrainz isn't available.");

        if (review.MatchSource != MusicAlbumSources.MusicBrainz || string.IsNullOrWhiteSpace(review.MatchId))
        {
            throw new InvalidOperationException("Only an album matched on MusicBrainz can be split. Pick its MusicBrainz release with Not this one first.");
        }

        var folder = review.Item.Path;

        if (!Directory.Exists(folder))
        {
            throw new InvalidOperationException("Its folder isn't there any more.");
        }

        var settings = await _settings.GetSettingsAsync();
        var rules = settings.MetadataRules.For(MetadataKind.Music);

        var root =
            MusicCleanupService.LibraryRoots(settings)
                .Where(library => PathContainment.IsPathUnderRoot(folder, library))
                .OrderByDescending(library => library.Length)
                .FirstOrDefault()
            ?? throw new InvalidOperationException("Its folder isn't in a music library from Settings.");

        var tracks = await Task.Run(() => ReadAlbumTracks(folder, cancellationToken), cancellationToken);
        var seeding = await SeedingCheck.CreateAsync(_torrents);

        var toJellyfin = await _tagTarget.ToJellyfinAsync();

        var unwritable =
            tracks
                .Where(track => MusicTagTarget.CantWrite(toJellyfin, track.Path, track.Tags, seeding.Check(track.Path).State) is not null)
                .Select(track => track.Path)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Someone is waiting: MusicBrainz's pauses are waited out.
        var answer = new MusicLookupAnswer { Patient = true };

        var main =
            await musicBrainz.GetReleaseAsync(review.MatchId, answer)
            ?? throw new InvalidOperationException(answer.Unanswered ? "MusicBrainz isn't answering right now. Try again later." : "MusicBrainz doesn't have its release any more.");

        var hearing = _listener is null ? MusicHearing.None : await _listener.HearAsync(tracks, cancellationToken);
        var lengths = _listener is null ? new Dictionary<string, int>() : await _listener.LengthsAsync(tracks, cancellationToken);
        var heard = hearing.Recordings;

        var leftovers =
            MusicBrainzMatcher.Match(tracks, main, heard: heard).Unmatched
                .Where(path => !unwritable.Contains(path))
                .Select(path => tracks.First(track => track.Path == path))
                .ToList();

        // Where the leftovers may belong: the releases they were heard on
        // (those most of them share first), then, for tracks not heard, the
        // releases a search for their title and artist finds.
        var ids =
            leftovers
                .Where(track => hearing.Tracks.ContainsKey(track.Path))
                .SelectMany(track => hearing.Tracks[track.Path].Recordings.SelectMany(recording => recording.ReleaseIds).Distinct(StringComparer.OrdinalIgnoreCase))
                .GroupBy(id => id, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(group => group.Count())
                .Select(group => group.Key)
                .Take(SplitReleasesAtMost / 2)
                .ToList();

        foreach (var track in leftovers.Where(track => !hearing.Tracks.ContainsKey(track.Path) && track.Tags.Title is not null))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var hits = await musicBrainz.FindRecordingsAsync(track.Tags.Title!, track.Tags.AlbumArtist ?? track.Tags.Artist ?? main.Artist, answer);

            ids.AddRange(hits.Take(3).SelectMany(hit => hit.ReleaseIds.Take(4)));
        }

        var releases = new List<MbRelease>();

        foreach (var id in ids.Distinct(StringComparer.OrdinalIgnoreCase).Where(id => !string.Equals(id, main.Id, StringComparison.OrdinalIgnoreCase)).Take(SplitReleasesAtMost))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (await musicBrainz.GetReleaseAsync(id, answer) is { } release)
            {
                releases.Add(release);
            }
        }

        return MusicSplitPlanner.Plan(folder, root, tracks, unwritable, main, releases, heard, lengths, rules, File.Exists);
    }

    public async Task<MetadataApplyResult> ApplySplitAsync(MetadataReview review, MusicSplit split)
    {
        var problems = new List<string>();
        var moved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var made = split.Releases.Count(release => !release.Stays);

        var undo = new MetadataUndo
        {
            Kind = MetadataKind.Music,
            ItemId = split.Folder,
            Name = $"{review.Item.DisplayName}: " + string.Join(", ", new[] { made > 0 ? $"split into {made + 1} releases" : null, split.ToSort.Count > 0 ? $"{split.ToSort.Count} track(s) to Sort" : null, made == 0 && split.ToSort.Count == 0 ? "tagged" : null }.OfType<string>()),
            Fields = split.Releases.SelectMany(release => release.Tracks).SelectMany(track => track.Fields).Distinct().ToList()
        };

        // Moved first, then tagged where they are: undo puts the tags back,
        // then moves them back.
        var moves =
            split.Releases.Where(release => !release.Stays).SelectMany(release => release.Tracks).Where(track => track.Moves).Select(track => (track.Path, track.NewPath))
                .Concat(split.ToSort.Select(track => (track.Path, track.NewPath)));

        foreach (var (from, to) in moves)
        {
            var name = Path.GetFileName(from);

            try
            {
                if (!File.Exists(from))
                {
                    problems.Add($"{name} isn't there any more.");
                }
                else if (File.Exists(to))
                {
                    problems.Add($"{name}: there's already a file of that name in {Path.GetDirectoryName(to)}, so it was left.");
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Move(from, to);
                    _tagTarget.Moved([(from, to)]);
                    moved[from] = to;
                    undo.Moves.Add(new MetadataUndoMove { From = from, To = to });
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{name} couldn't be moved ({exception.Message}).");
            }
        }

        var seeding = await SeedingCheck.CreateAsync(_torrents);

        var writes = new List<(string Path, MusicTags Tags, MusicTagParts Parts, MusicTags Old)>();

        foreach (var track in split.Releases.SelectMany(release => release.Tracks).Where(track => track.Fields.Count > 0))
        {
            var path = track.Moves ? moved.GetValueOrDefault(track.Path) : track.Path;

            if (path is null || !File.Exists(path))
            {
                continue;
            }

            var parts = MusicAlbumPlanner.Parts(track.Fields);
            var now = _tagTarget.Read(path);

            if (now.Problem is not null)
            {
                problems.Add($"{Path.GetFileName(path)}: {now.Problem}.");

                continue;
            }

            var tags = now.Copy();
            MusicAlbumPlanner.Take(tags, track.New, parts);
            writes.Add((path, tags, parts, now));
        }

        // Moved tracks are new to Jellyfin: their fixes wait until it has scanned them.
        await WriteTagsAsync(writes, seeding, undo, problems, split.Folder, tellJellyfin: false, waitingIsFine: true);

        if (undo.Moves.Count > 0 || undo.Tags.Count > 0)
        {
            await SaveUndoAsync(undo);
        }

        try
        {
            await _jellyfin.FoldersChangedAsync(split.Releases.Select(release => release.Folder).Distinct(StringComparer.OrdinalIgnoreCase).ToList());

            // Once Jellyfin has read the new folders, the moved tracks' fixes are sent.
            _ = SendPendingLaterAsync();
        }
        catch (InvalidOperationException exception)
        {
            AppLog.Info($"Jellyfin wasn't told about the split of {split.Folder}: {exception.Message}");
        }

        AppLog.Info($"Split {split.Folder}: {moved.Count} track(s) moved, {undo.Tags.Count} tagged, {problems.Count} problem(s).");

        // Its card, looked at again: what's left in the folder should now be one release.
        try
        {
            await RecheckMusicAsync(split.Folder, review.MatchId);
        }
        catch (InvalidOperationException)
        {
            var state = State(MetadataKind.Music);

            lock (state)
            {
                state.Reviews.RemoveAll(existing => existing.Item.Id == split.Folder);
            }

            Changed?.Invoke();
        }

        return new MetadataApplyResult(problems.Count == 0 ? 1 : 0, problems);
    }

    /// <summary>Puts the tags an apply changed back as they were.</summary>
    private async Task UndoTagsAsync(MetadataUndo undo, List<string> problems)
    {
        if (undo.Tags.Count == 0)
        {
            return;
        }

        var seeding = await SeedingCheck.CreateAsync(_torrents);
        var there = undo.Tags.Where(track => File.Exists(track.Path)).ToList();

        problems.AddRange(undo.Tags.Except(there).Select(track => $"{Path.GetFileName(track.Path)} isn't there any more."));

        var left = await _tagTarget.WriteAsync(there.Select(track => (track.Path, track.Old, track.Parts)).ToList(), seeding);

        problems.AddRange(left.Select(pair => $"{Path.GetFileName(pair.Key)}: {pair.Value}"));

        if (!await _tagTarget.ToJellyfinAsync())
        {
            await TellJellyfinAsync(undo.ItemId);
        }
    }

    /// <summary>
    /// Writes tracks' tags where music fixes go (Jellyfin, or the files),
    /// noting each one done in the undo.
    /// </summary>
    private async Task WriteTagsAsync(
        List<(string Path, MusicTags Tags, MusicTagParts Parts, MusicTags Old)> writes,
        SeedingCheck seeding,
        MetadataUndo undo,
        List<string> problems,
        string folder,
        bool tellJellyfin = true,
        bool waitingIsFine = false)
    {
        if (writes.Count == 0)
        {
            return;
        }

        var toJellyfin = await _tagTarget.ToJellyfinAsync();
        var left = await _tagTarget.WriteAsync(writes.Select(write => (write.Path, write.Tags, write.Parts)).ToList(), seeding);

        foreach (var write in writes)
        {
            if (left.TryGetValue(write.Path, out var problem) && !(toJellyfin && waitingIsFine))
            {
                problems.Add($"{Path.GetFileName(write.Path)}: {problem}");
            }
            else
            {
                undo.Tags.Add(new MetadataUndoTags { Path = write.Path, Parts = write.Parts, Old = write.Old });
            }
        }

        // Jellyfin reads changed files again; a fix sent to it is there already.
        if (tellJellyfin && !toJellyfin && undo.Tags.Count > 0)
        {
            await TellJellyfinAsync(folder);
        }
    }

    /// <summary>Sends fixes waiting on Jellyfin after it has had time to scan: in a minute, then in five.</summary>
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
