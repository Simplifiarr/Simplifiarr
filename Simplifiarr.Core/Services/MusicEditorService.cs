using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>An album folder found by a search: its artist folder and its own name.</summary>
public sealed record MusicEditorAlbum(string Folder, string Artist, string Name);

/// <summary>One track of the album being edited: its tags now, and whether it can be written.</summary>
public sealed record MusicEditorTrack(string Path, MusicTags Tags, string? CantWrite);

/// <summary>A save that can be put back: each track's tags before it.</summary>
public sealed class MusicEditorUndo
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public DateTime SavedUtc { get; set; } = DateTime.UtcNow;

    public string Folder { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public List<MetadataUndoTags> Tracks { get; set; } = [];
}

public interface IMusicEditorService
{
    /// <summary>Album folders whose name or artist has every word of <paramref name="text"/>, best first.</summary>
    Task<IReadOnlyList<MusicEditorAlbum>> SearchAsync(string text, int most = 20);

    /// <summary>The album's tracks and their tags, in album order.</summary>
    Task<IReadOnlyList<MusicEditorTrack>> ReadAsync(string folder);

    /// <summary>
    /// Writes the edited tags: for each track, only the parts that differ
    /// from what it has. Seeding tracks are left alone. Returns the problems.
    /// </summary>
    Task<IReadOnlyList<string>> SaveAsync(string folder, IReadOnlyList<(string Path, MusicTags Tags)> edited);

    IReadOnlyList<MusicEditorUndo> Undos { get; }

    Task<IReadOnlyList<string>> UndoAsync(string id);

    /// <summary>Forgets the album list, so the next search walks the libraries again.</summary>
    void Refresh();

    /// <summary>What the tracks' tags, file names and folders suggest for each field; nothing is looked up.</summary>
    MusicSuggestions Suggest(string folder, IReadOnlyList<MusicEditorTrack> tracks);

    /// <summary>The same, made surer (or less sure) by what MusicBrainz, or a backup source, has.</summary>
    Task<MusicSuggestions> SuggestOnlineAsync(string folder, IReadOnlyList<MusicEditorTrack> tracks, CancellationToken cancellationToken = default);
}

/// <summary>
/// Edit an album's tags by hand: find it by name, change any track's
/// title, artist or number and the album's own tags, and save them into
/// the files, the way the Metadata tab writes them.
/// </summary>
public sealed class MusicEditorService : IMusicEditorService
{
    private const int UndosKept = 50;

    private readonly ISettingsService _settings;
    private readonly IJellyfinClient? _jellyfin;
    private readonly MusicTagTarget _tagTarget;
    private readonly ITorrentClient? _torrents;
    private readonly IMusicBrainzClient? _musicBrainz;
    private readonly IReadOnlyList<IMusicAlbumSource> _backups;
    private readonly MusicListener? _listener;
    private readonly string _undoFile;
    private readonly object _sync = new();

    private List<MusicEditorAlbum>? _albums;
    private List<MusicEditorUndo>? _undos;

    public MusicEditorService(
        ISettingsService settings,
        IJellyfinClient? jellyfin = null,
        ITorrentClient? torrents = null,
        string? dataFolder = null,
        IMusicBrainzClient? musicBrainz = null,
        IReadOnlyList<IMusicAlbumSource>? backups = null,
        MusicListener? listener = null)
    {
        _listener = listener;
        _settings = settings;
        _jellyfin = jellyfin;
        _tagTarget = new MusicTagTarget(settings, jellyfin, dataFolder);
        _torrents = torrents;
        _musicBrainz = musicBrainz;
        _backups = backups ?? [];
        _undoFile = Path.Combine(dataFolder ?? AppPaths.DataDirectory, "music-editor-undo.json");
    }

    public void Refresh()
    {
        lock (_sync)
        {
            _albums = null;
        }
    }

    public async Task<IReadOnlyList<MusicEditorAlbum>> SearchAsync(string text, int most = 20)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(MusicAnalyzer.Key).Where(word => word.Length > 0).ToList();

        if (words.Count == 0)
        {
            return [];
        }

        var albums = await AlbumsAsync();

        return albums
            .Select(album => (Album: album, Name: MusicAnalyzer.Key(album.Name), Artist: MusicAnalyzer.Key(album.Artist)))
            .Where(entry => words.All(word => entry.Name.Contains(word, StringComparison.Ordinal) || entry.Artist.Contains(word, StringComparison.Ordinal)))
            .OrderByDescending(entry => entry.Name.StartsWith(words[0], StringComparison.Ordinal) || entry.Artist.StartsWith(words[0], StringComparison.Ordinal))
            .ThenBy(entry => entry.Album.Artist, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Album.Name, StringComparer.OrdinalIgnoreCase)
            .Take(most)
            .Select(entry => entry.Album)
            .ToList();
    }

    public async Task<IReadOnlyList<MusicEditorTrack>> ReadAsync(string folder)
    {
        if (!Directory.Exists(folder))
        {
            throw new InvalidOperationException("Its folder isn't there any more.");
        }

        var seeding = await SeedingCheck.CreateAsync(_torrents);
        var toJellyfin = await _tagTarget.ToJellyfinAsync();

        return await Task.Run(() =>
            // The album's own folder and disc folders: not other albums below it.
            Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Where(file => MusicFormats.IsAudio(Path.GetExtension(file)) && MusicAnalyzer.InAlbum(folder, Path.GetDirectoryName(file) ?? folder))
                .Select(file =>
                {
                    var tags = _tagTarget.Read(file);

                    return new MusicEditorTrack(file, tags, MusicTagTarget.CantWrite(toJellyfin, file, tags, seeding.Check(file).State));
                })
                .OrderBy(track => track.Tags.Disc ?? 1)
                .ThenBy(track => track.Tags.Track ?? int.MaxValue)
                .ThenBy(track => track.Path, StringComparer.OrdinalIgnoreCase)
                .ToList());
    }

    public async Task<IReadOnlyList<string>> SaveAsync(string folder, IReadOnlyList<(string Path, MusicTags Tags)> edited)
    {
        var problems = new List<string>();
        var seeding = await SeedingCheck.CreateAsync(_torrents);
        var undo = new MusicEditorUndo { Folder = folder, Name = Path.GetFileName(folder) };
        var writes = new List<(string Path, MusicTags Tags, MusicTagParts Parts, MusicTags Old)>();

        foreach (var (path, wanted) in edited)
        {
            var name = Path.GetFileName(path);

            if (!PathContainment.IsPathUnderRoot(path, folder) || !MusicAnalyzer.InAlbum(folder, Path.GetDirectoryName(path) ?? string.Empty) || !File.Exists(path))
            {
                problems.Add($"{name} isn't in the album any more.");

                continue;
            }

            // What it has now, in case something changed it since it was opened.
            var now = _tagTarget.Read(path);

            if (now.Problem is not null)
            {
                problems.Add($"{name}: {now.Problem}.");

                continue;
            }

            var parts = Differs(now, wanted);

            if (parts == MusicTagParts.None)
            {
                continue;
            }

            var tags = now.Copy();
            Take(tags, wanted, parts);
            writes.Add((path, tags, parts, now));
        }

        var left = await _tagTarget.WriteAsync(writes.Select(write => (write.Path, write.Tags, write.Parts)).ToList(), seeding);

        foreach (var write in writes)
        {
            if (left.TryGetValue(write.Path, out var problem))
            {
                problems.Add($"{Path.GetFileName(write.Path)}: {problem}");
            }
            else
            {
                undo.Tracks.Add(new MetadataUndoTags { Path = write.Path, Parts = write.Parts, Old = write.Old });
            }
        }

        if (undo.Tracks.Count > 0)
        {
            lock (_sync)
            {
                var undos = LoadUndos();
                undos.Insert(0, undo);

                if (undos.Count > UndosKept)
                {
                    undos.RemoveRange(UndosKept, undos.Count - UndosKept);
                }

                JsonFileStore.Save(_undoFile, undos, indented: true);
            }

            AppLog.Info($"Music editor: saved the tags of {undo.Tracks.Count} track(s) in {folder}.");
            await TellJellyfinAsync(folder);
        }

        return problems;
    }

    public IReadOnlyList<MusicEditorUndo> Undos
    {
        get
        {
            lock (_sync)
            {
                return LoadUndos().ToList();
            }
        }
    }

    public async Task<IReadOnlyList<string>> UndoAsync(string id)
    {
        MusicEditorUndo? undo;

        lock (_sync)
        {
            undo = LoadUndos().FirstOrDefault(entry => entry.Id == id);
        }

        if (undo is null)
        {
            return ["That save isn't in the list any more."];
        }

        var problems = new List<string>();
        var seeding = await SeedingCheck.CreateAsync(_torrents);

        var there = undo.Tracks.Where(track => File.Exists(track.Path)).ToList();

        problems.AddRange(undo.Tracks.Except(there).Select(track => $"{Path.GetFileName(track.Path)} isn't there any more."));

        var left = await _tagTarget.WriteAsync(there.Select(track => (track.Path, track.Old, track.Parts)).ToList(), seeding);

        problems.AddRange(left.Select(pair => $"{Path.GetFileName(pair.Key)}: {pair.Value}"));

        if (problems.Count == 0)
        {
            lock (_sync)
            {
                var undos = LoadUndos();
                undos.RemoveAll(entry => entry.Id == id);
                JsonFileStore.Save(_undoFile, undos, indented: true);
            }
        }

        await TellJellyfinAsync(undo.Folder);

        return problems;
    }

    public MusicSuggestions Suggest(string folder, IReadOnlyList<MusicEditorTrack> tracks) =>
        MusicSuggester.Local(folder, AsTracks(tracks));

    public async Task<MusicSuggestions> SuggestOnlineAsync(string folder, IReadOnlyList<MusicEditorTrack> tracks, CancellationToken cancellationToken = default)
    {
        var album = AsTracks(tracks);
        var suggestions = MusicSuggester.Local(folder, album);
        var matches = new List<MusicMatch>();
        var answer = new MusicLookupAnswer();

        if (album.Count == 0)
        {
            suggestions.Online = true;

            return suggestions;
        }

        // The release already in its tags first: someone chose it.
        var known = album.Select(track => track.Tags.MbAlbumId?.Trim()).Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (_musicBrainz is { } musicBrainz)
        {
            if (known.Count == 1 && await musicBrainz.GetReleaseAsync(known[0]!, answer) is { } release)
            {
                matches.Add(MusicBrainzMatcher.Match(album, release, chosen: true));
            }

            cancellationToken.ThrowIfCancellationRequested();

            foreach (var searchFor in Searches(suggestions, album, folder))
            {
                if (answer.Unanswered || matches.Count > (known.Count == 1 ? 1 : 0))
                {
                    break;
                }

                matches.AddRange((await MusicAlbumLookup.FindAsync(musicBrainz, album, folder, max: 4, answer, cancellationToken: cancellationToken, searchFor: searchFor))
                    .Where(match => matches.All(had => had.Release.Id != match.Release.Id)));
            }
        }

        // Nothing from MusicBrainz: the backups, the first that has it.
        if (matches.Count == 0)
        {
            foreach (var backup in _backups)
            {
                foreach (var searchFor in Searches(suggestions, album, folder))
                {
                    matches.AddRange(await MusicAlbumLookup.FindAsync(backup, album, folder, max: 3, new MusicLookupAnswer(), cancellationToken: cancellationToken, searchFor: searchFor));

                    if (matches.Count > 0)
                    {
                        break;
                    }
                }

                if (matches.Count > 0)
                {
                    break;
                }
            }
        }

        // The tracks' sound: each track's own recording, and the releases most of them are on.
        var hearing = MusicHearing.None;

        if (_listener is not null && await _listener.CantListenAsync() is null)
        {
            hearing = await _listener.HearAsync(album, cancellationToken);

            if (hearing.Tracks.Count > 0 && _musicBrainz is { } brainz)
            {
                var recordings = hearing.Recordings;

                for (var index = 0; index < matches.Count; index++)
                {
                    if (matches[index].Release.Source == MusicAlbumSources.MusicBrainz)
                    {
                        matches[index] = MusicBrainzMatcher.Match(album, matches[index].Release, chosen: index == 0 && known.Count == 1, recordings);
                    }
                }

                foreach (var id in hearing.Releases.Where(id => matches.All(match => !string.Equals(match.Release.Id, id, StringComparison.OrdinalIgnoreCase))).Take(2))
                {
                    if (await brainz.GetReleaseAsync(id, answer) is { } release && MusicBrainzMatcher.Match(album, release, heard: recordings) is { Tracks.Count: > 0 } heardOn)
                    {
                        matches.Add(heardOn);
                    }
                }
            }
        }

        MusicSuggester.AddOnline(suggestions, album, matches.OrderByDescending(match => match.Score).ToList());
        MusicSuggester.AddHeard(suggestions, hearing);

        suggestions.OnlineNote =
            matches.Count > 0 || hearing.Tracks.Count > 0 ? hearing.Problem is { } trouble ? $"Not listened to: {trouble}" : null
            : _musicBrainz is null ? "MusicBrainz isn't available."
            : answer.Unanswered ? "MusicBrainz didn't answer, so these are only what the files say. Try again later."
            : "It wasn't found online, so these are only what the files say.";

        return suggestions;
    }

    /// <summary>
    /// What to search for, in turn, until something is found: what the tags
    /// agree on, then the likeliest other names the local guesses give (a
    /// misspelt tag hides the album; the folder's name often has it right).
    /// Three searches at most.
    /// </summary>
    private static IEnumerable<(string Artist, string Album, string? Year)> Searches(MusicSuggestions suggestions, IReadOnlyList<MusicTrack> album, string folder)
    {
        var first = MusicAlbumLookup.Guess(album, folder);
        var tried = new HashSet<string>(StringComparer.Ordinal) { MusicAnalyzer.Key(first.Artist) + "|" + MusicAnalyzer.Key(first.Album) };

        yield return first;

        var artists = suggestions.For(MusicFields.AlbumArtist).Select(suggestion => suggestion.Value).Take(2).DefaultIfEmpty(first.Artist).ToList();
        var count = 1;

        foreach (var name in suggestions.For(MusicFields.Album).Select(suggestion => suggestion.Value).Take(3))
        {
            foreach (var artist in artists)
            {
                if (count < 3 && tried.Add(MusicAnalyzer.Key(artist) + "|" + MusicAnalyzer.Key(name)))
                {
                    count++;

                    yield return (artist, name, first.Year);
                }
            }
        }
    }

    private static List<MusicTrack> AsTracks(IReadOnlyList<MusicEditorTrack> tracks) =>
        tracks.Where(track => track.Tags.Problem is null)
            .Select(track => new MusicTrack { Path = track.Path, Folder = Path.GetDirectoryName(track.Path) ?? string.Empty, Extension = Path.GetExtension(track.Path), Tags = track.Tags })
            .ToList();

    /// <summary>The tag parts that differ: blank and missing are the same.</summary>
    public static MusicTagParts Differs(MusicTags now, MusicTags wanted)
    {
        static bool Same(string? one, string? other) =>
            string.Equals(string.IsNullOrWhiteSpace(one) ? null : one.Trim(), string.IsNullOrWhiteSpace(other) ? null : other.Trim(), StringComparison.Ordinal);

        var parts = MusicTagParts.None;

        if (!Same(now.Title, wanted.Title)) parts |= MusicTagParts.Title;
        if (!Same(now.Artist, wanted.Artist)) parts |= MusicTagParts.Artist;
        if (!Same(now.AlbumArtist, wanted.AlbumArtist)) parts |= MusicTagParts.AlbumArtist;
        if (!Same(now.Album, wanted.Album)) parts |= MusicTagParts.Album;
        if (now.Track != wanted.Track) parts |= MusicTagParts.Track;
        if (now.Disc != wanted.Disc) parts |= MusicTagParts.Disc;
        if (!Same(now.Year, wanted.Year)) parts |= MusicTagParts.Year;
        if (!Same(now.Genre, wanted.Genre)) parts |= MusicTagParts.Genre;

        if (!Same(now.MbAlbumId, wanted.MbAlbumId) ||
            !Same(now.MbReleaseGroupId, wanted.MbReleaseGroupId) ||
            !Same(now.MbReleaseTrackId, wanted.MbReleaseTrackId))
        {
            parts |= MusicTagParts.Ids;
        }

        return parts;
    }

    private static void Take(MusicTags target, MusicTags source, MusicTagParts parts)
    {
        static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

        if (parts.HasFlag(MusicTagParts.Title)) target.Title = Clean(source.Title);
        if (parts.HasFlag(MusicTagParts.Artist)) target.Artist = Clean(source.Artist);
        if (parts.HasFlag(MusicTagParts.AlbumArtist)) target.AlbumArtist = Clean(source.AlbumArtist);
        if (parts.HasFlag(MusicTagParts.Album)) target.Album = Clean(source.Album);
        if (parts.HasFlag(MusicTagParts.Track)) target.Track = source.Track;
        if (parts.HasFlag(MusicTagParts.Disc)) target.Disc = source.Disc;
        if (parts.HasFlag(MusicTagParts.Year)) target.Year = Clean(source.Year);
        if (parts.HasFlag(MusicTagParts.Genre)) target.Genre = Clean(source.Genre);

        if (parts.HasFlag(MusicTagParts.Ids))
        {
            target.MbAlbumId = Clean(source.MbAlbumId);
            target.MbReleaseGroupId = Clean(source.MbReleaseGroupId);
            target.MbReleaseTrackId = Clean(source.MbReleaseTrackId);
        }
    }

    /// <summary>
    /// A MusicBrainz release's id from what was typed: the id itself or its
    /// page's address. Null when there's none in it.
    /// </summary>
    public static string? ReleaseId(string? typed) =>
        System.Text.RegularExpressions.Regex.Match(typed ?? string.Empty, "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}") is { Success: true } found
            ? found.Value.ToLowerInvariant()
            : null;

    /// <summary>
    /// Says the album is this MusicBrainz release: its id goes on every
    /// track, and the old release's own ids (its release group, its tracks')
    /// come off, so the next Metadata check fills them from the new one.
    /// </summary>
    public static void SetRelease(MusicTags tags, string? releaseId)
    {
        if (string.Equals(tags.MbAlbumId, releaseId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        tags.MbAlbumId = releaseId;
        tags.MbReleaseGroupId = null;
        tags.MbReleaseTrackId = null;
    }

    private async Task<List<MusicEditorAlbum>> AlbumsAsync()
    {
        lock (_sync)
        {
            if (_albums is not null)
            {
                return _albums;
            }
        }

        var settings = await _settings.GetSettingsAsync();
        var roots = MusicCleanupService.LibraryRoots(settings);

        var albums = await Task.Run(() =>
            roots.Where(Directory.Exists)
                .SelectMany(root =>
                {
                    try
                    {
                        return Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System })
                            .Where(file => MusicFormats.IsAudio(Path.GetExtension(file)))
                            .Select(file => Path.GetDirectoryName(file)!)
                            // Disc folders ("CD1") belong to their album.
                            .Select(MusicAnalyzer.AlbumFolder)
                            .Where(folder => !string.Equals(Path.TrimEndingDirectorySeparator(folder), root, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        AppLog.Warn($"Music editor couldn't read {root}: {exception.Message}");

                        return [];
                    }
                })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(folder => new MusicEditorAlbum(folder, Path.GetFileName(Path.GetDirectoryName(folder)) ?? string.Empty, Path.GetFileName(folder)))
                .ToList());

        lock (_sync)
        {
            _albums = albums;
        }

        return albums;
    }

    private List<MusicEditorUndo> LoadUndos() =>
        _undos ??= JsonFileStore.Load<List<MusicEditorUndo>>(_undoFile) ?? [];

    private async Task TellJellyfinAsync(string folder)
    {
        // A fix sent to Jellyfin is there already; only changed files need reading again.
        if (_jellyfin is null || await _tagTarget.ToJellyfinAsync())
        {
            return;
        }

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
