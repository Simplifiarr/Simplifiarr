using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services;

/// <summary>
/// One value a field on the Edit form could take: where it came from and
/// how sure that is (0 to 1). <see cref="Label"/> is what's shown when the
/// value itself isn't readable, such as a release's id.
/// </summary>
public sealed record FieldSuggestion(string Value, string From, double Score)
{
    public string? Label { get; init; }

    public string Shown => Label ?? Value;
}

/// <summary>The Edit form's music fields, as suggestions name them.</summary>
public static class MusicFields
{
    public const string Album = "album";
    public const string AlbumArtist = "albumartist";
    public const string Year = "year";
    public const string Genre = "genre";
    public const string Release = "release";

    public const string Title = "title";
    public const string Artist = "artist";
    public const string Track = "track";
    public const string Disc = "disc";
}

/// <summary>Suggestions for an album's own fields and for each of its tracks'.</summary>
public sealed class MusicSuggestions
{
    /// <summary>The most shown under one field.</summary>
    public const int Most = 5;

    private readonly Dictionary<string, List<FieldSuggestion>> _album = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, List<FieldSuggestion>>> _tracks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Why nothing came from online, when nothing did (not answering, not found).</summary>
    public string? OnlineNote { get; set; }

    /// <summary>Whether the online sources have been asked yet.</summary>
    public bool Online { get; set; }

    /// <summary>The album field's suggestions, surest first, without the one it already has.</summary>
    public IReadOnlyList<FieldSuggestion> For(string field, string? current = null) =>
        Top(_album.GetValueOrDefault(field), current);

    /// <summary>One track's field's suggestions, surest first, without the one it already has.</summary>
    public IReadOnlyList<FieldSuggestion> For(string path, string field, string? current) =>
        Top(_tracks.GetValueOrDefault(path)?.GetValueOrDefault(field), current);

    internal List<FieldSuggestion> AlbumList(string field) =>
        _album.TryGetValue(field, out var list) ? list : _album[field] = [];

    internal List<FieldSuggestion> TrackList(string path, string field)
    {
        if (!_tracks.TryGetValue(path, out var fields))
        {
            _tracks[path] = fields = new Dictionary<string, List<FieldSuggestion>>(StringComparer.Ordinal);
        }

        return fields.TryGetValue(field, out var list) ? list : fields[field] = [];
    }

    internal IEnumerable<List<FieldSuggestion>> AllLists() =>
        _album.Values.Concat(_tracks.Values.SelectMany(fields => fields.Values));

    private static IReadOnlyList<FieldSuggestion> Top(List<FieldSuggestion>? list, string? current) =>
        list is null
            ? []
            : list.Where(suggestion => !string.Equals(suggestion.Value.Trim(), current?.Trim() ?? string.Empty, StringComparison.Ordinal))
                .OrderByDescending(suggestion => suggestion.Score)
                .ThenBy(suggestion => suggestion.Value, StringComparer.OrdinalIgnoreCase)
                .Take(Most)
                .ToList();
}

/// <summary>
/// Guesses for the Edit form's fields. The local ones come first, from the
/// tags, the file names and the folder names, each with a confidence score;
/// what the online sources found then raises the guesses it agrees with and
/// lowers the ones it doesn't. Pure: nothing is read or written.
/// </summary>
public static class MusicSuggester
{
    /// <summary>What the tracks and their folders say, before anything is looked up.</summary>
    public static MusicSuggestions Local(string albumFolder, IReadOnlyList<MusicTrack> tracks)
    {
        var suggestions = new MusicSuggestions();
        var (folderArtist, folderAlbum, folderYear) = MusicAlbumLookup.FromFolderName(Path.GetFileName(Path.TrimEndingDirectorySeparator(albumFolder)));
        var parent = Path.GetFileName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(albumFolder)));

        // The values the tracks' tags hold, the more tracks agree the surer.
        void FromTags(string field, Func<MusicTags, string?> pick, double least, double most, string from = "its tags")
        {
            var values = tracks.Select(track => pick(track.Tags)?.Trim()).Where(value => !string.IsNullOrEmpty(value)).ToList();

            foreach (var group in values.GroupBy(value => value!, StringComparer.Ordinal))
            {
                Add(suggestions.AlbumList(field), group.Key, from, least + (most - least) * group.Count() / Math.Max(1, tracks.Count));
            }
        }

        FromTags(MusicFields.Album, tags => tags.Album, 0.3, 0.75);
        Add(suggestions.AlbumList(MusicFields.Album), folderAlbum, "the folder's name", 0.35);

        if (suggestions.AlbumList(MusicFields.Album).OrderByDescending(suggestion => suggestion.Score).FirstOrDefault() is { } album &&
            MusicAnalyzer.WithoutEdition(album.Value) is { Length: > 0 } plain && plain != album.Value)
        {
            Add(suggestions.AlbumList(MusicFields.Album), plain, "without its edition", 0.2);
        }

        FromTags(MusicFields.AlbumArtist, tags => tags.AlbumArtist, 0.3, 0.75);
        FromTags(MusicFields.AlbumArtist, tags => tags.Artist, 0.15, 0.5, "the tracks' artist");
        Add(suggestions.AlbumList(MusicFields.AlbumArtist), folderArtist, "the folder's name", 0.35);
        Add(suggestions.AlbumList(MusicFields.AlbumArtist), parent, "the artist folder", 0.3);

        FromTags(MusicFields.Year, tags => tags.Year, 0.3, 0.7);
        Add(suggestions.AlbumList(MusicFields.Year), folderYear, "the folder's name", 0.4);

        FromTags(MusicFields.Genre, tags => tags.Genre, 0.3, 0.6);

        var albumArtist = suggestions.AlbumList(MusicFields.AlbumArtist).OrderByDescending(suggestion => suggestion.Score).FirstOrDefault()?.Value;

        foreach (var track in tracks)
        {
            var name = Path.GetFileNameWithoutExtension(track.Path);
            var fromName = MusicAnalyzer.TitleFromFileName(track.Path);

            Add(suggestions.TrackList(track.Path, MusicFields.Title), track.Tags.Title, "its tags", 0.5);
            Add(suggestions.TrackList(track.Path, MusicFields.Title), fromName, "the file's name", 0.4);

            Add(suggestions.TrackList(track.Path, MusicFields.Artist), track.Tags.Artist, "its tags", 0.5);

            // "01 - Low Tide - Pier": the artist sits between the number and the title.
            var pieces = name.Split(" - ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

            if (pieces.Length >= 3 || (pieces.Length == 2 && MusicBrainzMatcher.NumberInName(track.Path) is null))
            {
                Add(suggestions.TrackList(track.Path, MusicFields.Artist), pieces[^2], "the file's name", 0.35);
            }

            Add(suggestions.TrackList(track.Path, MusicFields.Artist), albumArtist, "the album artist", 0.25);

            Add(suggestions.TrackList(track.Path, MusicFields.Track), track.Tags.Track?.ToString(), "its tags", 0.5);
            Add(suggestions.TrackList(track.Path, MusicFields.Track), MusicBrainzMatcher.NumberInName(track.Path)?.ToString(), "the file's name", 0.45);

            Add(suggestions.TrackList(track.Path, MusicFields.Disc), track.Tags.Disc?.ToString(), "its tags", 0.5);
            Add(suggestions.TrackList(track.Path, MusicFields.Disc), MusicAnalyzer.DiscNumber(Path.GetDirectoryName(track.Path) ?? string.Empty)?.ToString(), "its disc folder", 0.5);
        }

        return suggestions;
    }

    /// <summary>
    /// Adds what the online sources found: each release's details, scored by
    /// how well it fits the folder. A local guess an online source agrees
    /// with gets surer; one a good fit disagrees with gets less sure.
    /// Tracks are filled one by one: a release that fits only some of them
    /// still suggests their titles, and a track it couldn't line up by title
    /// is offered the release's track at its number, less surely.
    /// </summary>
    public static void AddOnline(MusicSuggestions suggestions, IReadOnlyList<MusicTrack> tracks, IReadOnlyList<MusicMatch> matches)
    {
        suggestions.Online = true;

        if (matches.Count == 0)
        {
            return;
        }

        var local = suggestions.AllLists().ToDictionary(list => list, list => list.ToList());
        var online = new Dictionary<List<FieldSuggestion>, double>();

        void Found(List<FieldSuggestion> list, string? value, string from, double score, string? label = null)
        {
            if (Add(list, value, from, score, label))
            {
                online[list] = Math.Max(online.GetValueOrDefault(list), score);
            }
        }

        foreach (var match in matches)
        {
            var release = match.Release;
            var sure = Math.Clamp(match.Score, 0, 1) * (release.Source == MusicAlbumSources.MusicBrainz ? 1.0 : 0.85);
            var from = release.Source;

            Found(suggestions.AlbumList(MusicFields.Album), release.Title, from, sure * 0.95);
            Found(suggestions.AlbumList(MusicFields.AlbumArtist), release.Artist, from, sure * 0.95);
            Found(suggestions.AlbumList(MusicFields.Year), release.Year, from, sure * 0.9);

            if (release.Genres.Count > 0)
            {
                Found(suggestions.AlbumList(MusicFields.Genre), release.Genres[0], from, sure * 0.7);

                if (release.Genres.Count > 1)
                {
                    Found(suggestions.AlbumList(MusicFields.Genre), string.Join("; ", release.Genres.Take(3)), from, sure * 0.6);
                }
            }

            if (release.Source == MusicAlbumSources.MusicBrainz && release.Id.Length > 0)
            {
                var details = string.Join(", ", new[] { release.Year, release.Country, $"{release.TrackCount} tracks", release.Disambiguation }.Where(part => !string.IsNullOrWhiteSpace(part)));

                Found(suggestions.AlbumList(MusicFields.Release), release.Id, from, sure, $"{release.Title} ({details})");
            }

            var lined = match.Tracks.ToDictionary(track => track.Path, StringComparer.OrdinalIgnoreCase);
            var all = release.Media.SelectMany(medium => medium.Tracks.Select(track => (Medium: medium.Position, Track: track))).ToList();

            foreach (var track in tracks)
            {
                if (lined.TryGetValue(track.Path, out var proposal))
                {
                    // Lined up by number only: the titles differ, so less sure.
                    var trackSure = proposal.By == MusicTrackMatchedBy.Sound ? Math.Max(sure, 0.9) : sure * (proposal.By == MusicTrackMatchedBy.Number ? 0.7 : 1.0);

                    Found(suggestions.TrackList(track.Path, MusicFields.Title), proposal.NewTags.Title, from, trackSure);
                    Found(suggestions.TrackList(track.Path, MusicFields.Artist), proposal.NewTags.Artist, from, trackSure * 0.95);
                    Found(suggestions.TrackList(track.Path, MusicFields.Track), proposal.NewTags.Track?.ToString(), from, trackSure * 0.9);
                    Found(suggestions.TrackList(track.Path, MusicFields.Disc), proposal.NewTags.Disc?.ToString(), from, trackSure * 0.9);

                    continue;
                }

                // Not lined up: the release's track at its number, as a guess.
                var number = track.Tags.Track ?? MusicBrainzMatcher.NumberInName(track.Path);
                var disc = track.Tags.Disc ?? MusicAnalyzer.DiscNumber(Path.GetDirectoryName(track.Path) ?? string.Empty) ?? 1;

                if (number is { } at && all.FirstOrDefault(candidate => candidate.Medium == disc && candidate.Track.Position == at) is { Track: not null } there)
                {
                    Found(suggestions.TrackList(track.Path, MusicFields.Title), there.Track.Title, $"{from}, by its number", sure * 0.45);
                    Found(suggestions.TrackList(track.Path, MusicFields.Artist), there.Track.Artist, $"{from}, by its number", sure * 0.4);
                }
            }
        }

        // A good online fit that disagrees makes the local guesses it didn't
        // confirm less sure.
        foreach (var (list, best) in online)
        {
            if (!local.TryGetValue(list, out var before))
            {
                continue;
            }

            for (var index = 0; index < list.Count; index++)
            {
                var suggestion = list[index];

                if (before.Contains(suggestion))
                {
                    list[index] = suggestion with { Score = suggestion.Score * (1 - best * 0.5) };
                }
            }
        }
    }

    /// <summary>
    /// Adds what each track sounds like: the title and artist of the
    /// recording AcoustID heard it as, as sure as the sound is alike.
    /// </summary>
    public static void AddHeard(MusicSuggestions suggestions, MusicHearing hearing)
    {
        foreach (var (path, heard) in hearing.Tracks)
        {
            var recording = heard.Recordings[0];
            var sure = Math.Clamp(heard.Score, 0, 1) * 0.9;

            Add(suggestions.TrackList(path, MusicFields.Title), recording.Title, "AcoustID, by its sound", sure);
            Add(suggestions.TrackList(path, MusicFields.Artist), recording.Artist, "AcoustID, by its sound", sure * 0.95);
        }
    }

    /// <summary>
    /// Adds a value, or makes one already there surer: two sources that
    /// agree are surer than either alone. Values that differ only in case or
    /// spacing are the same suggestion; the surest spelling is kept.
    /// </summary>
    private static bool Add(List<FieldSuggestion> list, string? value, string from, double score, string? label = null)
    {
        value = value?.Trim();

        if (string.IsNullOrEmpty(value) || score <= 0)
        {
            return false;
        }

        var key = MusicAnalyzer.Key(value);
        var index = list.FindIndex(suggestion => MusicAnalyzer.Key(suggestion.Value) == key && (key.Length > 0 || suggestion.Value == value));

        if (index < 0)
        {
            list.Add(new FieldSuggestion(value, from, Math.Clamp(score, 0, 1)) { Label = label });

            return true;
        }

        var there = list[index];
        var combined = 1 - (1 - there.Score) * (1 - Math.Clamp(score, 0, 1));
        var froms = there.From.Split(", ").Contains(from, StringComparer.Ordinal) ? there.From : $"{there.From}, {from}";

        // The exact spelling with case: an online source's over a guess's.
        list[index] = new FieldSuggestion(score > there.Score ? value : there.Value, froms, combined) { Label = there.Label ?? label };

        return true;
    }
}
