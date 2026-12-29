using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Where a music fix goes. By default to Jellyfin, not the file: the track
/// and its album are edited there and locked, so a library scan doesn't
/// read the old tags back. The file stays byte for byte the same, and a
/// torrent can still be seeded or rebuilt from it. What was sent is kept
/// here as well, so Simplifiarr reads a track as Jellyfin shows it.
///
/// With <see cref="SimplifiarrSettings.MusicTagsInFiles"/> the tags are
/// written into the files instead, as before.
/// </summary>
public sealed class MusicTagTarget
{
    public const string FileName = "music-jellyfin-tags.json";

    private static readonly object OneAtATime = new();

    private sealed class Entry
    {
        /// <summary>The file as it was: if it changes, its own tags count again.</summary>
        public long Size { get; set; }
        public DateTime WriteUtc { get; set; }

        public MusicTagParts Parts { get; set; }
        public MusicTags Tags { get; set; } = new();

        /// <summary>Jellyfin didn't have the track yet (just moved, not scanned): sent when it does.</summary>
        public bool Pending { get; set; }
    }

    private readonly ISettingsService _settings;
    private readonly IJellyfinClient? _jellyfin;
    private readonly string _file;

    private List<(string Id, string Path)>? _albums;
    private DateTime _albumsReadUtc;

    public MusicTagTarget(ISettingsService settings, IJellyfinClient? jellyfin, string? dataFolder = null)
    {
        _settings = settings;
        _jellyfin = jellyfin;
        _file = Path.Combine(dataFolder ?? AppPaths.DataDirectory, FileName);
    }

    /// <summary>Fixes go to Jellyfin, not into the files.</summary>
    public async Task<bool> ToJellyfinAsync() =>
        !(await _settings.GetSettingsAsync()).MusicTagsInFiles;

    /// <summary>Why a track can't be fixed where fixes go now; null when it can.</summary>
    public static string? CantWrite(bool toJellyfin, string path, MusicTags tags, SeedState state) =>
        tags.Problem is { } problem ? problem
        : toJellyfin ? null
        : !MusicTagWriter.CanWrite(Path.GetExtension(path)) ? $"{Path.GetExtension(path)} files can't be written"
        : state == SeedState.Seeding ? "Seeding: changing it would break the torrent"
        : state == SeedState.Unknown ? "Hardlinked, and the torrent client couldn't be asked whether it's seeding"
        : null;

    /// <summary>A track's tags as Simplifiarr knows them: the file's own, with what was sent to Jellyfin on top.</summary>
    public MusicTags Read(string path) =>
        Overlay(path, MusicTagReader.Read(path));

    public MusicTags Overlay(string path, MusicTags fileTags) =>
        Overlay(new Dictionary<string, MusicTags>(StringComparer.OrdinalIgnoreCase) { [path] = fileTags })[path];

    /// <summary>Many tracks' tags, with what was sent to Jellyfin on top.</summary>
    public Dictionary<string, MusicTags> Overlay(Dictionary<string, MusicTags> fileTags)
    {
        var entries = Load();

        if (entries.Count == 0)
        {
            return fileTags;
        }

        var result = new Dictionary<string, MusicTags>(fileTags, StringComparer.OrdinalIgnoreCase);

        foreach (var (path, tags) in fileTags)
        {
            if (tags.Problem is null && entries.TryGetValue(path, out var entry) && Same(entry, path))
            {
                var shown = tags.Copy();
                Take(shown, entry.Tags, entry.Parts);
                result[path] = shown;
            }
        }

        return result;
    }

    /// <summary>
    /// Sets these tracks' tags (each its whole set; only <c>Parts</c> are
    /// changed). Returns why each track that wasn't done wasn't, by path.
    /// </summary>
    public async Task<Dictionary<string, string>> WriteAsync(
        IReadOnlyList<(string Path, MusicTags Tags, MusicTagParts Parts)> tracks,
        SeedingCheck seeding)
    {
        var problems = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!await ToJellyfinAsync())
        {
            var saved = Load();
            var written = new Dictionary<string, (MusicTags Tags, MusicTagParts Parts)>(StringComparer.OrdinalIgnoreCase);

            foreach (var (path, tags, asked) in tracks)
            {
                var (wanted, parts) = (tags, asked);

                // What only Jellyfin was sent before goes into the file too,
                // or it would be lost with this change.
                if (saved.TryGetValue(path, out var before) && Same(before, path))
                {
                    var file = MusicTagReader.Read(path);

                    wanted = file.Copy();
                    Take(wanted, before.Tags, before.Parts);
                    Take(wanted, tags, asked);
                    parts |= before.Parts;

                    // Undoing what never reached the file: it's right as it is.
                    if (file.Problem is null && (Differs(file, wanted) & parts) == MusicTagParts.None)
                    {
                        written[path] = (wanted, parts);
                        continue;
                    }
                }

                if (await MusicTagWriter.WriteAsync(path, wanted, seeding, parts) is { } problem)
                {
                    problems[path] = problem;
                }
                else
                {
                    written[path] = (wanted, parts);
                }
            }

            // The file has its own tags now: anything sent to Jellyfin before
            // gives way, and Jellyfin is unlocked so it follows the file.
            Change(entries =>
            {
                foreach (var (path, (tags, parts)) in written)
                {
                    if (entries.Remove(path, out var entry))
                    {
                        entries[path + "\0unlock"] = new Entry { Parts = entry.Parts | parts, Tags = tags, Pending = true };
                    }
                    else if (entries.TryGetValue(path + "\0unlock", out var unlock))
                    {
                        Take(unlock.Tags, tags, parts);
                        unlock.Parts |= parts;
                    }
                    else if (_jellyfin is not null)
                    {
                        // Nothing was sent for it, but Jellyfin may still have it (or
                        // its album) locked from before: only unlocked, if so.
                        entries[path + "\0unlock"] = new Entry { Pending = true };
                    }
                }
            });

            await SendPendingAsync();

            return problems;
        }

        if (_jellyfin is null)
        {
            return tracks.ToDictionary(track => track.Path, _ => "Jellyfin isn't set up (Settings, Connections).", StringComparer.OrdinalIgnoreCase);
        }

        // Recorded first: a track Jellyfin hasn't got yet is sent later.
        Change(entries =>
        {
            foreach (var (path, tags, asked) in tracks)
            {
                var parts = asked;
                var info = new FileInfo(path);
                var file = MusicTagReader.Read(path);
                var wanted = file.Copy();
                var sentBefore = MusicTagParts.None;

                // What was sent before stays, unless this changes it.
                if (entries.TryGetValue(path, out var before) && Same(before, path))
                {
                    Take(wanted, before.Tags, before.Parts);
                    parts |= before.Parts;
                    sentBefore = before.Parts;
                }

                Take(wanted, tags, asked);

                var differs = Differs(file, wanted) & parts;

                if (differs == MusicTagParts.None)
                {
                    // Back to what the file says: what Jellyfin was sent is set
                    // back to the file's, then unlocked so it follows the file again.
                    if (entries.Remove(path))
                    {
                        entries[path + "\0unlock"] = new Entry { Parts = sentBefore | asked, Tags = wanted, Pending = true };
                    }
                }
                else
                {
                    entries[path] = new Entry { Size = info.Length, WriteUtc = info.LastWriteTimeUtc, Parts = differs, Tags = wanted, Pending = true };
                }
            }
        });

        try
        {
            foreach (var (path, problem) in await SendPendingAsync(tracks.Select(track => track.Path).ToHashSet(StringComparer.OrdinalIgnoreCase)))
            {
                problems[path] = problem;
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            foreach (var (path, _, _) in tracks)
            {
                problems[path] = $"Jellyfin couldn't be reached ({exception.Message}). It's sent the next time a music fix is.";
            }
        }

        return problems;
    }

    /// <summary>
    /// Files that were moved keep what was sent for them. Sent again, as
    /// Jellyfin sees a moved file as a new track once it has scanned it.
    /// A moved track with nothing sent for it follows its file: once
    /// Jellyfin has it, it and its album are unlocked if they were locked,
    /// or Jellyfin shows it by its file name.
    /// </summary>
    public void Moved(IEnumerable<(string From, string To)> moves)
    {
        var list = moves.Where(move => MusicFormats.IsAudio(Path.GetExtension(move.To))).ToList();

        if (list.Count == 0)
        {
            return;
        }

        Change(entries =>
        {
            Follow(entries, list);

            if (_jellyfin is not null)
            {
                foreach (var (_, to) in list)
                {
                    if (!entries.ContainsKey(to))
                    {
                        entries.TryAdd(to + "\0unlock", new Entry { Pending = true });
                    }
                }
            }
        });
    }

    private static int Follow(Dictionary<string, Entry> entries, IEnumerable<(string From, string To)> moves)
    {
        var followed = 0;

        foreach (var (from, to) in moves)
        {
            if (entries.Remove(from, out var entry))
            {
                entry.Pending = true;
                entries[to] = entry;
                followed++;
            }

            if (entries.Remove(from + "\0unlock", out var unlock))
            {
                entries[to + "\0unlock"] = unlock;
            }
        }

        return followed;
    }

    /// <summary>
    /// What was sent for a file that isn't at its path any more (moved before
    /// moves were followed, or by hand) goes to where it is now: the one file
    /// of these with its name, size and time. A file that already has its own
    /// is left as it is. The file is copied aside once before the first change.
    /// Returns how many were found.
    /// </summary>
    public int Reattach(IEnumerable<FileInfo> files)
    {
        var entries = Load();
        var lost = entries.Where(pair => !pair.Key.Contains('\0') && !File.Exists(pair.Key)).ToList();

        if (lost.Count == 0)
        {
            return 0;
        }

        var only =
            files
                .GroupBy(file => (Name: file.Name.ToLowerInvariant(), file.Length, Ticks: file.LastWriteTimeUtc.Ticks))
                .Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.First().FullName);

        var moves = new List<(string From, string To)>();
        var extra = new List<string>();

        // A file moved more than once can have several left behind: taken only
        // when they say the same, as nothing says which was sent last.
        var byFile =
            lost
                .Select(pair => (Path: pair.Key, Entry: pair.Value, Now: only.GetValueOrDefault((Path.GetFileName(pair.Key).ToLowerInvariant(), pair.Value.Size, pair.Value.WriteUtc.Ticks))))
                .Where(item => item.Now is not null && !(entries.TryGetValue(item.Now, out var own) && Same(own, item.Now)))
                .GroupBy(item => item.Now!, StringComparer.OrdinalIgnoreCase);

        foreach (var group in byFile)
        {
            if (group.Select(item => JsonSerializer.Serialize(new { item.Entry.Parts, item.Entry.Tags })).Distinct().Count() == 1)
            {
                moves.Add((group.First().Path, group.Key));
                extra.AddRange(group.Skip(1).Select(item => item.Path));
            }
        }

        if (moves.Count == 0)
        {
            return 0;
        }

        lock (OneAtATime)
        {
            var aside = _file + ".before-reattach";

            if (!File.Exists(aside))
            {
                File.Copy(_file, aside);
            }
        }

        var found = 0;
        Change(current =>
        {
            found = Follow(current, moves);

            foreach (var path in extra)
            {
                current.Remove(path);
            }
        });

        AppLog.Info($"Music fixes: {found} track(s) that had moved were found again; they're sent to Jellyfin once it has them.");

        return found;
    }

    /// <summary>Sends what Jellyfin didn't have yet; quiet about what still isn't there.</summary>
    public async Task SendPendingAsync()
    {
        if (_jellyfin is null)
        {
            return;
        }

        // With fixes in the files, Jellyfin is only unlocked.
        var unlocksOnly = !await ToJellyfinAsync();

        if (!Load().Any(pair => Waiting(pair, unlocksOnly)))
        {
            return;
        }

        try
        {
            await SendPendingAsync(null, unlocksOnly);
        }
        catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            AppLog.Info($"Music fixes waiting for Jellyfin weren't sent: {exception.Message}");
        }
    }

    /// <summary>
    /// Sends every waiting track to Jellyfin. <paramref name="asked"/>:
    /// the tracks someone is waiting on, whose problems are returned.
    /// </summary>
    private async Task<Dictionary<string, string>> SendPendingAsync(IReadOnlySet<string>? asked, bool unlocksOnly = false)
    {
        var problems = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pending = Load().Where(pair => Waiting(pair, unlocksOnly)).ToList();
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var albumsDone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tracksByAlbum = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        var gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unlockedTracks = 0;
        var sent = 0;

        foreach (var (key, entry) in pending)
        {
            var unlock = key.EndsWith("\0unlock", StringComparison.Ordinal);
            var path = unlock ? key[..^"\0unlock".Length] : key;

            // Moved again or removed: there's nothing left to unlock.
            if (unlock && !File.Exists(path))
            {
                gone.Add(key);
                continue;
            }

            var album = await AlbumOfAsync(path);
            var trackId = album is null ? null : (await TracksAsync(album.Value.Id, tracksByAlbum)).GetValueOrDefault(path);

            if (trackId is null || await _jellyfin!.GetItemJsonAsync(trackId) is not { } json)
            {
                if (asked?.Contains(path) == true)
                {
                    problems[path] = album is null
                        ? "Jellyfin has no album for its folder yet. It's sent once Jellyfin has scanned it."
                        : "Jellyfin doesn't have this track yet. It's sent once Jellyfin has scanned it.";
                }

                continue;
            }

            if (unlock && entry.Parts == MusicTagParts.None)
            {
                // Only unlocked, and only if it is locked: nothing else changes.
                if (IsLocked(json))
                {
                    await _jellyfin.UpdateItemAsync(trackId, Unlocked(json));
                    unlockedTracks++;
                }
            }
            else
            {
                var updated = ForTrack(json, entry.Tags, entry.Parts);

                await _jellyfin.UpdateItemAsync(trackId, unlock ? Unlocked(updated) : updated);
                sent++;
            }

            // The album's own name, artist, year, genres and ids: from its first track that changes them.
            if ((entry.Parts & AlbumParts) != MusicTagParts.None && albumsDone.Add(album!.Value.Id) &&
                await _jellyfin.GetItemJsonAsync(album.Value.Id) is { } albumJson)
            {
                await _jellyfin.UpdateItemAsync(album.Value.Id, ForAlbum(albumJson, entry.Tags, entry.Parts));
            }

            done.Add(key);
        }

        if (done.Count == 0 && gone.Count == 0)
        {
            return problems;
        }

        Change(entries =>
        {
            foreach (var key in done.Concat(gone))
            {
                if (key.EndsWith("\0unlock", StringComparison.Ordinal))
                {
                    entries.Remove(key);
                }
                else if (entries.TryGetValue(key, out var entry))
                {
                    entry.Pending = false;
                }
            }
        });

        // An album none of whose tracks has a fix any more follows its files
        // again: unlocked, and looked at again now. A locked album keeps
        // Jellyfin from reading its tracks, even new ones, so they'd show by
        // their file names.
        var entriesNow = Load();
        var albumsLooked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unlockedAlbums = 0;

        foreach (var key in done.Where(key => key.EndsWith("\0unlock", StringComparison.Ordinal)))
        {
            var path = key[..^"\0unlock".Length];

            if (await AlbumOfAsync(path) is { } album && albumsLooked.Add(album.Id) &&
                !entriesNow.Keys.Any(other => PathContainment.IsPathUnderRoot(other.Split('\0')[0], album.Path) && File.Exists(other.Split('\0')[0])) &&
                await _jellyfin!.GetItemJsonAsync(album.Id) is { } albumJson && IsLocked(albumJson))
            {
                await _jellyfin.UpdateItemAsync(album.Id, Unlocked(albumJson));
                unlockedAlbums++;

                try
                {
                    await _jellyfin.RefreshItemAsync(album.Id);
                }
                catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or TaskCanceledException)
                {
                    AppLog.Info($"Jellyfin wasn't asked to look at an unlocked album again ({exception.Message}); its next scan does.");
                }
            }
        }

        if (sent > 0)
        {
            AppLog.Info($"Music fixes: {sent} track(s) sent to Jellyfin.");
        }

        if (unlockedTracks > 0 || unlockedAlbums > 0)
        {
            AppLog.Info($"Music: {unlockedTracks} track(s) and {unlockedAlbums} album(s) unlocked in Jellyfin, so it reads them from their files again.");
        }

        return problems;
    }

    private static bool IsLocked(string itemJson) =>
        JsonNode.Parse(itemJson)?["LockData"] is JsonValue value && value.TryGetValue<bool>(out var locked) && locked;

    private static bool Waiting(KeyValuePair<string, Entry> pair, bool unlocksOnly) =>
        pair.Value.Pending && (!unlocksOnly || pair.Key.EndsWith("\0unlock", StringComparison.Ordinal));

    /// <summary>
    /// What was sent to Jellyfin and isn't in the files. Not a file that's
    /// gone, or that has changed since: its own tags count again.
    /// </summary>
    public List<(string Path, MusicTags Tags, MusicTagParts Parts)> Saved() =>
        Load()
            .Where(pair => !pair.Key.Contains('\0') && Same(pair.Value, pair.Key))
            .Select(pair => (pair.Key, pair.Value.Tags, pair.Value.Parts))
            .ToList();

    private const MusicTagParts AlbumParts =
        MusicTagParts.Album | MusicTagParts.AlbumArtist | MusicTagParts.Year | MusicTagParts.Genre | MusicTagParts.Ids;

    /// <summary>The Jellyfin album a track is in: the one whose folder holds it most closely.</summary>
    private async Task<(string Id, string Path)?> AlbumOfAsync(string trackPath)
    {
        if (_albums is null || DateTime.UtcNow - _albumsReadUtc > TimeSpan.FromMinutes(2))
        {
            _albums =
                (await _jellyfin!.GetMetadataItemsAsync("MusicAlbum"))
                    .Select(album => (Text(album, "Id"), Text(album, "Path")))
                    .Where(album => album.Item1.Length > 0 && album.Item2.Length > 0)
                    .ToList();

            _albumsReadUtc = DateTime.UtcNow;
        }

        var found =
            _albums
                .Where(album => PathContainment.IsPathUnderRoot(trackPath, album.Path))
                .OrderByDescending(album => album.Path.Length)
                .FirstOrDefault();

        return found.Id is null ? null : found;
    }

    private async Task<Dictionary<string, string>> TracksAsync(string albumId, Dictionary<string, Dictionary<string, string>> known)
    {
        if (!known.TryGetValue(albumId, out var tracks))
        {
            tracks =
                (await _jellyfin!.GetMetadataItemsAsync("Audio", albumId))
                    .Select(track => (Id: Text(track, "Id"), Path: Text(track, "Path")))
                    .Where(track => track.Id.Length > 0 && track.Path.Length > 0)
                    .GroupBy(track => track.Path, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.First().Id, StringComparer.OrdinalIgnoreCase);

            known[albumId] = tracks;
        }

        return tracks;
    }

    /// <summary>Jellyfin's track, with these tags set and locked so a scan doesn't read the file's back.</summary>
    public static string ForTrack(string itemJson, MusicTags tags, MusicTagParts parts)
    {
        var item = JsonNode.Parse(itemJson)!.AsObject();

        if (parts.HasFlag(MusicTagParts.Title) && !string.IsNullOrWhiteSpace(tags.Title)) item["Name"] = tags.Title;
        if (parts.HasFlag(MusicTagParts.Artist)) SetArtists(item, tags.Artist);
        if (parts.HasFlag(MusicTagParts.AlbumArtist)) SetAlbumArtists(item, tags.AlbumArtist);
        if (parts.HasFlag(MusicTagParts.Album)) item["Album"] = tags.Album;
        if (parts.HasFlag(MusicTagParts.Track)) item["IndexNumber"] = tags.Track;
        if (parts.HasFlag(MusicTagParts.Disc)) item["ParentIndexNumber"] = tags.Disc;
        if (parts.HasFlag(MusicTagParts.Year)) item["ProductionYear"] = Year(tags.Year);
        if (parts.HasFlag(MusicTagParts.Genre)) item["Genres"] = Names(tags.Genre);
        if (parts.HasFlag(MusicTagParts.Ids)) SetIds(item, tags, album: false);

        item["LockData"] = true;

        return item.ToJsonString();
    }

    /// <summary>Jellyfin's album, with the album's own tags from one of its tracks, locked.</summary>
    public static string ForAlbum(string itemJson, MusicTags tags, MusicTagParts parts)
    {
        var item = JsonNode.Parse(itemJson)!.AsObject();

        if (parts.HasFlag(MusicTagParts.Album) && !string.IsNullOrWhiteSpace(tags.Album)) item["Name"] = tags.Album;
        if (parts.HasFlag(MusicTagParts.AlbumArtist)) SetAlbumArtists(item, tags.AlbumArtist);
        if (parts.HasFlag(MusicTagParts.Year)) item["ProductionYear"] = Year(tags.Year);
        if (parts.HasFlag(MusicTagParts.Genre)) item["Genres"] = Names(tags.Genre);
        if (parts.HasFlag(MusicTagParts.Ids)) SetIds(item, tags, album: true);

        item["LockData"] = true;

        return item.ToJsonString();
    }

    /// <summary>The item unlocked: Jellyfin reads it from its files again at its next refresh.</summary>
    public static string Unlocked(string itemJson)
    {
        var item = JsonNode.Parse(itemJson)!.AsObject();
        item["LockData"] = false;

        return item.ToJsonString();
    }

    /// <summary>An album's artists as Jellyfin has them, and whether it's locked.</summary>
    public static MusicEditorUndoAlbum AlbumArtistsOf(string itemJson)
    {
        var item = JsonNode.Parse(itemJson)!.AsObject();

        return new MusicEditorUndoAlbum
        {
            Artists =
                (item["AlbumArtists"] as JsonArray ?? [])
                    .Select(artist => artist?["Name"]?.GetValue<string>() ?? string.Empty)
                    .Where(name => name.Length > 0)
                    .ToList(),
            MusicBrainzArtist = (item["ProviderIds"] as JsonObject)?["MusicBrainzAlbumArtist"]?.GetValue<string>(),
            Locked = IsLocked(itemJson)
        };
    }

    /// <summary>The album with these artists ("One; Two" is two), their MusicBrainz id (none takes it off), locked or not.</summary>
    public static string WithAlbumArtists(string itemJson, string artists, string? musicBrainzArtist, bool locked)
    {
        var item = JsonNode.Parse(itemJson)!.AsObject();
        SetAlbumArtists(item, artists);

        var ids = item["ProviderIds"] as JsonObject ?? new JsonObject();
        ids.Remove("MusicBrainzAlbumArtist");

        if (!string.IsNullOrWhiteSpace(musicBrainzArtist))
        {
            ids["MusicBrainzAlbumArtist"] = musicBrainzArtist;
        }

        item["ProviderIds"] = ids;
        item["LockData"] = locked;

        return item.ToJsonString();
    }

    /// <summary>The item with another name.</summary>
    public static string Named(string itemJson, string name)
    {
        var item = JsonNode.Parse(itemJson)!.AsObject();
        item["Name"] = name;

        return item.ToJsonString();
    }

    /// <summary>"Rock; Pop" as Jellyfin's list of names.</summary>
    private static JsonArray Names(string? value) =>
        new((value ?? string.Empty)
            .Split([';', '\0'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name => (JsonNode?)JsonValue.Create(name))
            .ToArray());

    // Jellyfin takes a track's artists from "ArtistItems" and never reads
    // "Artists" back, so only setting that one changed nothing.
    private static void SetArtists(JsonObject item, string? artist)
    {
        item["Artists"] = Names(artist);
        item["ArtistItems"] = new JsonArray(Names(artist).Select(name => (JsonNode?)new JsonObject { ["Name"] = name!.GetValue<string>() }).ToArray());
    }

    private static void SetAlbumArtists(JsonObject item, string? albumArtist)
    {
        var names = Names(albumArtist).Select(name => name!.GetValue<string>()).ToList();

        item["AlbumArtist"] = names.Count == 0 ? null : string.Join("; ", names);
        item["AlbumArtists"] = new JsonArray(names.Select(name => (JsonNode?)new JsonObject { ["Name"] = name }).ToArray());
    }

    private static int? Year(string? year) =>
        year is { Length: >= 4 } && int.TryParse(year[..4], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    /// <summary>MusicBrainz's ids by Jellyfin's names for them.</summary>
    private static void SetIds(JsonObject item, MusicTags tags, bool album)
    {
        var ids = item["ProviderIds"] as JsonObject ?? new JsonObject();

        void Put(string name, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                ids.Remove(name);
            }
            else
            {
                ids[name] = value;
            }
        }

        Put("MusicBrainzAlbum", tags.MbAlbumId);
        Put("MusicBrainzReleaseGroup", tags.MbReleaseGroupId);
        Put("MusicBrainzAlbumArtist", tags.MbAlbumArtistId);

        if (!album)
        {
            Put("MusicBrainzArtist", tags.MbArtistId);
            Put("MusicBrainzRecording", tags.MbRecordingId);
            Put("MusicBrainzTrack", tags.MbReleaseTrackId);
        }

        item["ProviderIds"] = ids;
    }

    /// <summary>Which parts of two sets of tags differ.</summary>
    public static MusicTagParts Differs(MusicTags a, MusicTags b)
    {
        var parts = MusicTagParts.None;

        if (a.Title != b.Title) parts |= MusicTagParts.Title;
        if (a.Artist != b.Artist) parts |= MusicTagParts.Artist;
        if (a.AlbumArtist != b.AlbumArtist) parts |= MusicTagParts.AlbumArtist;
        if (a.Album != b.Album) parts |= MusicTagParts.Album;
        if (a.Track != b.Track) parts |= MusicTagParts.Track;
        if (a.Disc != b.Disc) parts |= MusicTagParts.Disc;
        if (a.Year != b.Year) parts |= MusicTagParts.Year;
        if (a.Genre != b.Genre) parts |= MusicTagParts.Genre;
        if (MusicIdTags.All.Any(id => id.Get(a) != id.Get(b))) parts |= MusicTagParts.Ids;

        return parts;
    }

    /// <summary>Copies these parts of one set of tags to another.</summary>
    public static void Take(MusicTags target, MusicTags source, MusicTagParts parts)
    {
        if (parts.HasFlag(MusicTagParts.Title)) target.Title = source.Title;
        if (parts.HasFlag(MusicTagParts.Artist)) target.Artist = source.Artist;
        if (parts.HasFlag(MusicTagParts.AlbumArtist)) target.AlbumArtist = source.AlbumArtist;
        if (parts.HasFlag(MusicTagParts.Album)) target.Album = source.Album;
        if (parts.HasFlag(MusicTagParts.Track)) target.Track = source.Track;
        if (parts.HasFlag(MusicTagParts.Disc)) target.Disc = source.Disc;
        if (parts.HasFlag(MusicTagParts.Year)) target.Year = source.Year;
        if (parts.HasFlag(MusicTagParts.Genre)) target.Genre = source.Genre;

        if (parts.HasFlag(MusicTagParts.Ids))
        {
            foreach (var id in MusicIdTags.All)
            {
                id.Set(target, id.Get(source));
            }
        }
    }

    private static bool Same(Entry entry, string path)
    {
        var info = new FileInfo(path);

        return info.Exists && info.Length == entry.Size && info.LastWriteTimeUtc == entry.WriteUtc;
    }

    private Dictionary<string, Entry> Load()
    {
        lock (OneAtATime)
        {
            return new Dictionary<string, Entry>(JsonFileStore.Load<Dictionary<string, Entry>>(_file) ?? [], StringComparer.OrdinalIgnoreCase);
        }
    }

    private void Change(Action<Dictionary<string, Entry>> change)
    {
        lock (OneAtATime)
        {
            var entries = new Dictionary<string, Entry>(JsonFileStore.Load<Dictionary<string, Entry>>(_file) ?? [], StringComparer.OrdinalIgnoreCase);
            change(entries);
            JsonFileStore.Save(_file, entries, indented: true);
        }
    }

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
}
