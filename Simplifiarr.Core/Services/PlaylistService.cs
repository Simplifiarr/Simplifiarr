using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Music playlists: put together here from rules and tracks picked by hand,
/// then sent to Jellyfin as audio playlists for one user. Nothing on disk
/// changes; a playlist is only a list.
/// </summary>
public interface IPlaylistService
{
    PlaylistStore Store { get; }

    event Action? Changed;

    MusicPlaylist Create(string name);

    void Save(MusicPlaylist playlist);

    /// <summary>Forgets a playlist here. Jellyfin's copy is left as it is.</summary>
    void Delete(Guid id);

    void SetUser(string? userId, string? userName);

    Task<IReadOnlyList<(string Id, string Name)>> GetUsersAsync();

    /// <summary>Jellyfin's music tracks, read again when asked or after ten minutes.</summary>
    Task<IReadOnlyList<JellyfinTrack>> GetTracksAsync(bool fresh = false);

    /// <summary>The tracks this playlist holds now, in its order.</summary>
    Task<IReadOnlyList<JellyfinTrack>> TracksOfAsync(MusicPlaylist playlist, bool fresh = false);

    /// <summary>Jellyfin's music playlists for the chosen user that aren't here yet.</summary>
    Task<IReadOnlyList<JellyfinPlaylist>> GetJellyfinPlaylistsAsync();

    /// <summary>
    /// Brings a playlist Jellyfin already has in here, its tracks as picked by
    /// hand; sending it afterwards changes that same playlist.
    /// </summary>
    Task<MusicPlaylist> ImportAsync(JellyfinPlaylist source);

    /// <summary>Makes Jellyfin's playlist match this one. Returns what happened, in a sentence.</summary>
    Task<string> SendAsync(Guid id);

    /// <summary>Sends again every rules playlist that keeps itself up to date and has been sent before.</summary>
    Task RefreshAllAsync();

    /// <summary>Turns the nightly update on or off and sets its time ("HH:mm").</summary>
    void SetNightly(bool on, string time);

    /// <summary>Runs the nightly update when its time has come. Returns whether it ran.</summary>
    Task<bool> RunNightlyIfDueAsync(DateTime nowLocal);
}

public sealed class PlaylistService : IPlaylistService
{
    private readonly IJellyfinClient _jellyfin;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private IReadOnlyList<JellyfinTrack>? _tracks;
    private DateTime _tracksReadUtc;

    public PlaylistService(IJellyfinClient jellyfin, string? file = null)
    {
        _jellyfin = jellyfin;
        File = file ?? AppPaths.DataFile("playlists.json");
        Store = JsonFileStore.Load<PlaylistStore>(File) ?? new PlaylistStore();

        // Genres picked while several were read as one ("Ambient; Lofi") become one each.
        foreach (var playlist in Store.Playlists)
        {
            var genres = JellyfinClient.Genres(playlist.Rules.Genres);

            if (!genres.SequenceEqual(playlist.Rules.Genres))
            {
                playlist.Rules.Genres = [.. genres];
            }
        }
    }

    public string File { get; }

    public PlaylistStore Store { get; }

    public event Action? Changed;

    public MusicPlaylist Create(string name)
    {
        var playlist = new MusicPlaylist { Name = name.Trim() };

        lock (_sync)
        {
            Store.Playlists.Add(playlist);
            Persist();
        }

        return playlist;
    }

    public void Save(MusicPlaylist playlist)
    {
        lock (_sync)
        {
            var index = Store.Playlists.FindIndex(item => item.Id == playlist.Id);

            if (index < 0)
            {
                Store.Playlists.Add(playlist);
            }
            else
            {
                Store.Playlists[index] = playlist;
            }

            Persist();
        }
    }

    public void Delete(Guid id)
    {
        lock (_sync)
        {
            Store.Playlists.RemoveAll(item => item.Id == id);
            Persist();
        }
    }

    public void SetUser(string? userId, string? userName)
    {
        lock (_sync)
        {
            Store.UserId = string.IsNullOrWhiteSpace(userId) ? null : userId;
            Store.UserName = string.IsNullOrWhiteSpace(userId) ? null : userName;
            Persist();
        }
    }

    public Task<IReadOnlyList<(string Id, string Name)>> GetUsersAsync() => _jellyfin.GetUsersAsync();

    public async Task<IReadOnlyList<JellyfinTrack>> GetTracksAsync(bool fresh = false)
    {
        if (!fresh && _tracks is { } cached && DateTime.UtcNow - _tracksReadUtc < TimeSpan.FromMinutes(10))
        {
            return cached;
        }

        var tracks = await _jellyfin.GetAudioTracksAsync();
        _tracks = tracks;
        _tracksReadUtc = DateTime.UtcNow;

        return tracks;
    }

    public async Task<IReadOnlyList<JellyfinTrack>> TracksOfAsync(MusicPlaylist playlist, bool fresh = false) =>
        Pick(playlist, await GetTracksAsync(fresh), DateTime.UtcNow);

    public async Task<IReadOnlyList<JellyfinPlaylist>> GetJellyfinPlaylistsAsync()
    {
        if (Store.UserId is not { } userId)
        {
            return [];
        }

        var linked = Store.Playlists.Select(playlist => playlist.JellyfinPlaylistId).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

        return (await _jellyfin.GetAudioPlaylistsAsync(userId)).Where(playlist => !linked.Contains(playlist.Id)).ToList();
    }

    public async Task<MusicPlaylist> ImportAsync(JellyfinPlaylist source)
    {
        if (Store.UserId is not { } userId)
        {
            throw new InvalidOperationException("Pick the Jellyfin user the playlists are for first.");
        }

        var entries =
            await _jellyfin.GetPlaylistEntriesAsync(source.Id, userId)
            ?? throw new InvalidOperationException($"Jellyfin no longer has \"{source.Name}\".");

        var tracks = await GetTracksAsync(fresh: true);
        var byId = tracks.ToDictionary(track => track.Id, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var playlist = new MusicPlaylist
        {
            Name = source.Name,
            JellyfinPlaylistId = source.Id,
            SentName = source.Name,
            LastSentUtc = DateTime.UtcNow
        };

        foreach (var entry in entries)
        {
            if (byId.TryGetValue(entry.ItemId, out var track) && seen.Add(track.Id))
            {
                playlist.Added.Add(RefOf(track));
            }
        }

        playlist.LastSentIds = [.. seen];
        playlist.LastSentCount = seen.Count;

        lock (_sync)
        {
            Store.Playlists.Add(playlist);
            Persist();
        }

        return playlist;
    }

    public async Task<string> SendAsync(Guid id)
    {
        await _sending.WaitAsync();

        try
        {
            return await SendOneAsync(id, fresh: true);
        }
        finally
        {
            _sending.Release();
        }
    }

    public async Task RefreshAllAsync()
    {
        var due =
            Store.Playlists
                .Where(playlist => playlist.UseRules && playlist.KeepUpdated && playlist.JellyfinPlaylistId is not null)
                .Select(playlist => playlist.Id)
                .ToList();

        if (due.Count == 0 || Store.UserId is null)
        {
            return;
        }

        await _sending.WaitAsync();

        try
        {
            var first = true;

            foreach (var id in due)
            {
                var message = await SendOneAsync(id, fresh: first);
                first = false;
                AppLog.Info($"Playlists: {message}");
            }
        }
        catch (InvalidOperationException exception)
        {
            // Jellyfin not set up or not reachable: try again after the next scan.
            AppLog.Warn($"Playlists: couldn't update them ({exception.Message})");
        }
        finally
        {
            _sending.Release();
        }
    }

    public void SetNightly(bool on, string time)
    {
        lock (_sync)
        {
            // Counted from now, so switching it on doesn't run it straight away.
            if (on && !Store.UpdateNightly)
            {
                Store.LastNightlyLocal = DateTime.Now;
            }

            Store.UpdateNightly = on;

            if (AutoScanSchedule.ParseTime(time) is { } parsed)
            {
                Store.NightlyTime = $"{parsed.Hours:00}:{parsed.Minutes:00}";
            }

            Persist();
        }
    }

    public async Task<bool> RunNightlyIfDueAsync(DateTime nowLocal)
    {
        if (!NightlyDue(Store, nowLocal))
        {
            return false;
        }

        // Marked first, so a run that fails isn't tried again every minute.
        lock (_sync)
        {
            Store.LastNightlyLocal = nowLocal;
            Persist();
        }

        AppLog.Info("Playlists: nightly update started.");

        await RefreshAllAsync();

        return true;
    }

    /// <summary>
    /// Whether the nightly update should run now: on, and the set time has
    /// passed since it last ran (or since it was switched on). Missed while
    /// the computer was off, it runs when it's back.
    /// </summary>
    public static bool NightlyDue(PlaylistStore store, DateTime nowLocal) =>
        store.UpdateNightly &&
        store.LastNightlyLocal is not null &&
        AutoScanSchedule.NextRunLocal(AutoScanMode.Daily, 24, store.NightlyTime, store.LastNightlyLocal, nowLocal) is { } next &&
        next <= nowLocal;

    private async Task<string> SendOneAsync(Guid id, bool fresh)
    {
        var playlist = Store.Playlists.FirstOrDefault(item => item.Id == id);

        if (playlist is null)
        {
            return "That playlist is gone.";
        }

        if (Store.UserId is not { } userId)
        {
            return "Pick the Jellyfin user the playlists are for first.";
        }

        try
        {
            var tracks = await GetTracksAsync(fresh);
            string message;

            var entries =
                playlist.JellyfinPlaylistId is { } existing
                    ? await _jellyfin.GetPlaylistEntriesAsync(existing, userId)
                    : null;

            // Tracks added or taken out in Jellyfin since the last send stay that way.
            var keptFromJellyfin = entries is null ? 0 : KeepJellyfinChanges(playlist, entries, tracks);

            var wanted = Pick(playlist, tracks, DateTime.UtcNow).Select(track => track.Id).Distinct().ToList();

            if (entries is null)
            {
                if (wanted.Count == 0)
                {
                    return $"{playlist.Name}: nothing to send yet; no track is in it.";
                }

                playlist.JellyfinPlaylistId = await _jellyfin.CreatePlaylistAsync(playlist.Name, userId, wanted);
                playlist.SentName = playlist.Name;
                message = $"{playlist.Name}: made in Jellyfin with {wanted.Count:N0} track(s).";
            }
            else
            {
                var wantedSet = wanted.ToHashSet(StringComparer.Ordinal);
                var there = entries.Select(entry => entry.ItemId).ToHashSet(StringComparer.Ordinal);

                // A track in it twice comes out once, so each is in it once.
                // A track Simplifiarr can't see (not in Jellyfin's music) is left in.
                var known = tracks.Select(track => track.Id).ToHashSet(StringComparer.Ordinal);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var remove = entries.Where(entry => (known.Contains(entry.ItemId) && !wantedSet.Contains(entry.ItemId)) || !seen.Add(entry.ItemId)).Select(entry => entry.EntryId).ToList();
                var add = wanted.Where(track => !there.Contains(track)).ToList();

                await _jellyfin.RemoveFromPlaylistAsync(playlist.JellyfinPlaylistId!, remove);
                await _jellyfin.AddToPlaylistAsync(playlist.JellyfinPlaylistId!, userId, add);

                if (!string.Equals(playlist.SentName, playlist.Name, StringComparison.Ordinal))
                {
                    await _jellyfin.RenamePlaylistAsync(playlist.JellyfinPlaylistId!, playlist.Name);
                    playlist.SentName = playlist.Name;
                }

                message =
                    add.Count == 0 && remove.Count == 0
                        ? $"{playlist.Name}: already up to date ({wanted.Count:N0} track(s))."
                        : $"{playlist.Name}: added {add.Count:N0}, took out {remove.Count:N0}; {wanted.Count:N0} track(s) now.";

                if (keptFromJellyfin > 0)
                {
                    message += $" Kept {keptFromJellyfin:N0} change(s) made in Jellyfin.";
                }
            }

            playlist.LastSentIds = wanted;

            playlist.LastSentUtc = DateTime.UtcNow;
            playlist.LastSentCount = wanted.Count;
            playlist.LastProblem = null;

            return message;
        }
        catch (InvalidOperationException exception)
        {
            playlist.LastProblem = exception.Message;

            return $"{playlist.Name}: {exception.Message}";
        }
        finally
        {
            lock (_sync)
            {
                Persist();
            }
        }
    }

    private void Persist()
    {
        JsonFileStore.Save(File, Store);
        Changed?.Invoke();
    }

    // -------------------------------------------------------------- picking

    /// <summary>
    /// Takes in what was changed in Jellyfin since the last send: a track
    /// added there joins the hand-picked ones, and one taken out there is
    /// taken out here too. Returns how many changes it took in.
    /// </summary>
    public static int KeepJellyfinChanges(MusicPlaylist playlist, IReadOnlyList<JellyfinPlaylistEntry> entries, IReadOnlyList<JellyfinTrack> tracks)
    {
        // Sent before this was kept: nothing to compare with yet.
        if (playlist.LastSentIds is not { } last)
        {
            return 0;
        }

        var byId = tracks.ToDictionary(track => track.Id, StringComparer.Ordinal);
        var sent = last.ToHashSet(StringComparer.Ordinal);
        var there = entries.Select(entry => entry.ItemId).ToHashSet(StringComparer.Ordinal);
        var changes = 0;

        bool Same(PlaylistTrackRef entry, JellyfinTrack track) => Find(entry, tracks)?.Id == track.Id;

        foreach (var id in entries.Select(entry => entry.ItemId).Distinct(StringComparer.Ordinal).Where(id => !sent.Contains(id)))
        {
            if (!byId.TryGetValue(id, out var track))
            {
                continue;
            }

            playlist.Removed.RemoveAll(entry => Same(entry, track));

            if (!playlist.Added.Any(entry => Same(entry, track)))
            {
                playlist.Added.Add(RefOf(track));
            }

            changes++;
        }

        foreach (var id in last.Where(id => !there.Contains(id)))
        {
            if (!byId.TryGetValue(id, out var track))
            {
                continue;
            }

            // Out of the hand-picked ones, and kept from the rules picking it again.
            playlist.Added.RemoveAll(entry => Same(entry, track));

            if (!playlist.Removed.Any(entry => Same(entry, track)))
            {
                playlist.Removed.Add(RefOf(track));
            }

            changes++;
        }

        return changes;
    }

    /// <summary>
    /// The playlist's tracks: what its rules find (in its order, up to its
    /// limit) less what was taken out by hand, then what was added by hand.
    /// </summary>
    public static List<JellyfinTrack> Pick(MusicPlaylist playlist, IReadOnlyList<JellyfinTrack> tracks, DateTime nowUtc)
    {
        var removed = playlist.Removed.Select(entry => Find(entry, tracks)).OfType<JellyfinTrack>().Select(track => track.Id).ToHashSet(StringComparer.Ordinal);

        var picked = new List<JellyfinTrack>();

        if (playlist.UseRules && !playlist.Rules.IsEmpty)
        {
            var matching = Order(tracks.Where(track => Matches(playlist.Rules, track, nowUtc)), playlist.Rules.Order, playlist.Id);

            picked.AddRange(
                matching
                    .Where(track => !removed.Contains(track.Id))
                    .Take(playlist.Rules.MaxTracks is > 0 and var most ? most : int.MaxValue));
        }

        var ids = picked.Select(track => track.Id).ToHashSet(StringComparer.Ordinal);

        foreach (var entry in playlist.Added)
        {
            if (Find(entry, tracks) is { } track && ids.Add(track.Id))
            {
                picked.Add(track);
            }
        }

        return picked;
    }

    public static bool Matches(PlaylistRules rules, JellyfinTrack track, DateTime nowUtc)
    {
        if (rules.Genres.Count > 0 &&
            !rules.Genres.Any(genre => track.Genres.Any(own => string.Equals(own.Trim(), genre.Trim(), StringComparison.OrdinalIgnoreCase))))
        {
            return false;
        }

        if (rules.Artists.Count > 0)
        {
            var own = ArtistKeys(track);

            if (!rules.Artists.Any(artist => own.Contains(MusicAnalyzer.Key(artist))))
            {
                return false;
            }
        }

        if (rules.YearFrom is { } from && (track.Year is not { } year || year < from))
        {
            return false;
        }

        if (rules.YearTo is { } to && (track.Year is not { } yearTo || yearTo > to))
        {
            return false;
        }

        if (rules.AddedWithinDays is { } days && nowUtc - track.Added > TimeSpan.FromDays(days))
        {
            return false;
        }

        if (rules.Words.Count == 0 && rules.NotWords.Count == 0)
        {
            return true;
        }

        var text = Text(track);

        return (rules.Words.Count == 0 || rules.Words.Any(word => Has(text, word))) &&
               !rules.NotWords.Any(word => Has(text, word));
    }

    /// <summary>The track a hand-picked entry means: by its path, or when that's gone, by its artist and title.</summary>
    public static JellyfinTrack? Find(PlaylistTrackRef entry, IReadOnlyList<JellyfinTrack> tracks)
    {
        var byPath = tracks.FirstOrDefault(track => string.Equals(track.Path, entry.Path, StringComparison.OrdinalIgnoreCase));

        if (byPath is not null)
        {
            return byPath;
        }

        var artist = MusicAnalyzer.Key(entry.Artist);
        var title = MusicAnalyzer.Key(entry.Title);

        if (title.Length == 0)
        {
            return null;
        }

        var same = tracks.Where(track => MusicAnalyzer.Key(track.Title) == title && ArtistKeys(track).Contains(artist)).Take(2).ToList();

        return same.Count == 1 ? same[0] : null;
    }

    public static PlaylistTrackRef RefOf(JellyfinTrack track) => new(track.Path, track.Artist, track.Title);

    private static IEnumerable<JellyfinTrack> Order(IEnumerable<JellyfinTrack> tracks, PlaylistOrder order, Guid seed) =>
        order switch
        {
            // The same shuffle each time, so a refresh only adds and takes out.
            PlaylistOrder.Shuffle => tracks.OrderBy(track => StableHash(seed + track.Id)),
            PlaylistOrder.NewestFirst => tracks.OrderByDescending(track => track.Added).ThenBy(track => track.Album, StringComparer.OrdinalIgnoreCase).ThenBy(track => track.Disc ?? 1).ThenBy(track => track.Track ?? 0),
            _ => tracks
                .OrderBy(track => track.AlbumArtist.Length > 0 ? track.AlbumArtist : track.Artist, StringComparer.OrdinalIgnoreCase)
                .ThenBy(track => track.Year ?? 0)
                .ThenBy(track => track.Album, StringComparer.OrdinalIgnoreCase)
                .ThenBy(track => track.Disc ?? 1)
                .ThenBy(track => track.Track ?? 0)
                .ThenBy(track => track.Title, StringComparer.OrdinalIgnoreCase)
        };

    private static int StableHash(string text)
    {
        unchecked
        {
            var hash = 17;

            foreach (var character in text)
            {
                hash = hash * 31 + character;
            }

            return hash;
        }
    }

    private static HashSet<string> ArtistKeys(JellyfinTrack track)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal) { MusicAnalyzer.Key(track.AlbumArtist), MusicAnalyzer.Key(track.Artist) };

        foreach (var part in track.Artist.Split([", ", "; ", " & ", " feat. ", " ft. "], StringSplitOptions.RemoveEmptyEntries))
        {
            keys.Add(MusicAnalyzer.Key(part));
        }

        keys.Remove(string.Empty);

        return keys;
    }

    private static string Text(JellyfinTrack track) =>
        string.Join(
            " ",
            track.Title,
            track.Album,
            track.Artist,
            track.AlbumArtist,
            string.Join(" ", track.Genres),
            Path.GetFileName(Path.GetDirectoryName(track.Path) ?? string.Empty)).ToLowerInvariant();

    private static bool Has(string text, string word)
    {
        var wanted = word.Trim().ToLowerInvariant();

        return wanted.Length > 0 && text.Contains(wanted, StringComparison.Ordinal);
    }
}
