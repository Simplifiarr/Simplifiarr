using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>What listening to some tracks found: each track heard, and why nothing was, when nothing was.</summary>
public sealed record MusicHearing(IReadOnlyDictionary<string, HeardTrack> Tracks, string? Problem = null)
{
    public static readonly MusicHearing None = new(new Dictionary<string, HeardTrack>());

    /// <summary>The recordings each track was heard as, for lining tracks up with a release.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> Recordings =>
        Tracks.ToDictionary(
            entry => entry.Key,
            entry => (IReadOnlySet<string>)entry.Value.Recordings.Select(recording => recording.Id).ToHashSet(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>The releases the tracks were heard on, the one most of them are on first.</summary>
    public IReadOnlyList<string> Releases =>
        Tracks.Values
            .SelectMany(track => track.Recordings.SelectMany(recording => recording.ReleaseIds).Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(id => id, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count())
            .Select(group => group.Key)
            .ToList();
}

/// <summary>One track's fingerprint and what it was heard as, kept until the file changes.</summary>
public sealed class MusicFingerprint
{
    public long Size { get; set; }

    public DateTime WriteUtc { get; set; }

    public string? Fingerprint { get; set; }

    public int Seconds { get; set; }

    public HeardTrack? Heard { get; set; }

    /// <summary>When AcoustID was last asked; never when it hasn't been yet.</summary>
    public DateTime? AskedUtc { get; set; }
}

/// <summary>
/// Knows a track by its sound: a fingerprint made by ffmpeg, looked up on
/// AcoustID, gives the MusicBrainz recording without reading any name.
/// Each track is listened to and looked up once; both are kept in a file
/// next to the music tag list until the track changes. Does nothing without
/// an AcoustID key, or with an ffmpeg that can't make fingerprints.
/// </summary>
public sealed class MusicListener
{
    /// <summary>How alike the sound must be for a track to count as heard.</summary>
    public const double SureEnough = 0.7;

    /// <summary>A track AcoustID didn't know is asked about again after this long.</summary>
    private static readonly TimeSpan AskAgain = TimeSpan.FromDays(30);

    private readonly IAcoustIdClient _acoustId;
    private readonly ISettingsService _settings;
    private readonly string _file;
    private readonly Func<string?> _findFfmpeg;
    private readonly Func<string, string, (string Fingerprint, int Seconds)?> _fingerprint;
    private readonly Func<string, bool> _supported;
    private readonly object _sync = new();
    private Dictionary<string, MusicFingerprint>? _known;
    private bool _pruned;

    public MusicListener(
        IAcoustIdClient acoustId,
        ISettingsService settings,
        string? dataFolder = null,
        Func<string?>? findFfmpeg = null,
        Func<string, string, (string Fingerprint, int Seconds)?>? fingerprint = null,
        Func<string, bool>? supported = null)
    {
        _acoustId = acoustId;
        _settings = settings;
        _file = Path.Combine(dataFolder ?? AppPaths.DataDirectory, "music-fingerprints.json");
        _findFfmpeg = findFfmpeg ?? FfprobeLocator.FindFfmpeg;
        _fingerprint = fingerprint ?? Chromaprint.Fingerprint;
        _supported = supported ?? Chromaprint.Supported;
    }

    /// <summary>Why tracks can't be listened to now; null when they can.</summary>
    public async Task<string?> CantListenAsync()
    {
        var settings = await _settings.GetSettingsAsync();

        if (string.IsNullOrWhiteSpace(settings.AcoustIdApiKey))
        {
            return "No AcoustID key is set in Settings.";
        }

        var ffmpeg = _findFfmpeg();

        return ffmpeg is null ? "ffmpeg isn't installed."
            : !_supported(ffmpeg) ? "This ffmpeg can't make audio fingerprints (it was built without Chromaprint)."
            : null;
    }

    /// <summary>Whether every track is to be listened to (Settings), and can be.</summary>
    public async Task<bool> EveryTrackAsync() =>
        (await _settings.GetSettingsAsync()).ListenToEveryTrack && await CantListenAsync() is null;

    /// <summary>
    /// Tracks whose sound says they're another song than their tags: heard
    /// as recordings that aren't the one in their tags, or none with their
    /// title. A track without a title, or one about to get the title it was
    /// heard as (<paramref name="newTitles"/>), isn't one.
    /// </summary>
    public static List<MetadataSoundMismatch> Mismatches(IReadOnlyList<MusicTrack> tracks, MusicHearing hearing, IReadOnlyDictionary<string, string?>? newTitles = null)
    {
        var mismatches = new List<MetadataSoundMismatch>();

        foreach (var track in tracks)
        {
            if (!hearing.Tracks.TryGetValue(track.Path, out var heard) || track.Tags.Title is not { Length: > 0 } title)
            {
                continue;
            }

            var titles = heard.Recordings.Select(recording => recording.Title).OfType<string>().ToList();

            bool Same(string one) =>
                titles.Any(other => MusicAnalyzer.NameMatches(other, one) || MusicAnalyzer.NameMatches(one, other) ||
                                    MusicAnalyzer.Key(MusicAnalyzer.WithoutEdition(other)) == MusicAnalyzer.Key(MusicAnalyzer.WithoutEdition(one)));

            var differs =
                track.Tags.MbRecordingId is { Length: > 0 } recording
                    ? heard.Recordings.All(heardAs => !string.Equals(heardAs.Id, recording, StringComparison.OrdinalIgnoreCase)) && !Same(title)
                    : titles.Count > 0 && !Same(title);

            if (differs && !(newTitles?.GetValueOrDefault(track.Path) is { } becoming && Same(becoming)))
            {
                var best = heard.Recordings.FirstOrDefault(heardAs => heardAs.Title is not null) ?? heard.Recordings[0];

                mismatches.Add(new MetadataSoundMismatch(track.Path, title, best.Artist is { } artist ? $"{best.Title} ({artist})" : best.Title ?? best.Id));
            }
        }

        return mismatches;
    }

    /// <summary>What the tracks sound like they are. Tracks it can't tell are left out.</summary>
    public async Task<MusicHearing> HearAsync(IReadOnlyList<MusicTrack> tracks, CancellationToken cancellationToken = default)
    {
        if (tracks.Count == 0)
        {
            return MusicHearing.None;
        }

        if (await CantListenAsync() is { } cant)
        {
            return new MusicHearing(new Dictionary<string, HeardTrack>(), cant);
        }

        var settings = await _settings.GetSettingsAsync();
        var ffmpeg = _findFfmpeg()!;
        var heard = new Dictionary<string, HeardTrack>(StringComparer.OrdinalIgnoreCase);
        string? problem = null;
        var changed = false;

        foreach (var track in tracks)
        {
            cancellationToken.ThrowIfCancellationRequested();

            FileInfo file;

            try
            {
                file = new FileInfo(track.Path);

                if (!file.Exists)
                {
                    continue;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            var entry = Known(track.Path);

            // A changed file is a new one: listened to and asked about again.
            if (entry is null || entry.Size != file.Length || entry.WriteUtc != file.LastWriteTimeUtc)
            {
                entry = new MusicFingerprint { Size = file.Length, WriteUtc = file.LastWriteTimeUtc };

                if (await Task.Run(() => _fingerprint(ffmpeg, track.Path), cancellationToken) is { } made)
                {
                    (entry.Fingerprint, entry.Seconds) = made;
                }

                Remember(track.Path, entry);
                changed = true;
            }

            if (entry.Fingerprint is null)
            {
                continue;
            }

            var remembered = entry.Heard is not null || entry.AskedUtc is not null && DateTime.UtcNow - entry.AskedUtc <= AskAgain;

            if (remembered)
            {
                SourceTally.Add(SourceTally.AcoustId, SourceTally.Remembered);
            }

            if (entry.Heard is null && (entry.AskedUtc is null || DateTime.UtcNow - entry.AskedUtc > AskAgain) && problem is null)
            {
                var answer = new MusicLookupAnswer();

                try
                {
                    var found = await _acoustId.LookupAsync(settings.AcoustIdApiKey, settings.AcoustIdUserKey, entry.Fingerprint, entry.Seconds, answer, cancellationToken);

                    if (answer.Unanswered)
                    {
                        problem = "AcoustID didn't answer. Try again later.";
                    }
                    else
                    {
                        entry.Heard = found;
                        entry.AskedUtc = DateTime.UtcNow;
                        changed = true;
                    }
                }
                catch (InvalidOperationException exception)
                {
                    // A refused key is refused for every track: stop asking.
                    problem = exception.Message;
                }
            }

            if (entry.Heard is { } sound && sound.Score >= SureEnough)
            {
                heard[track.Path] = sound;
            }
        }

        if (changed)
        {
            Save();
        }

        return new MusicHearing(heard, heard.Count == 0 ? problem : null);
    }

    /// <summary>
    /// How long each track is, in seconds, from its fingerprint (made now
    /// when it has none; no AcoustID key needed). Empty when ffmpeg can't.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, int>> LengthsAsync(IReadOnlyList<MusicTrack> tracks, CancellationToken cancellationToken = default)
    {
        var lengths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        if (_findFfmpeg() is not { } ffmpeg || !_supported(ffmpeg))
        {
            return lengths;
        }

        var changed = false;

        foreach (var track in tracks)
        {
            cancellationToken.ThrowIfCancellationRequested();

            FileInfo file;

            try
            {
                file = new FileInfo(track.Path);

                if (!file.Exists)
                {
                    continue;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            var entry = Known(track.Path);

            if (entry is null || entry.Size != file.Length || entry.WriteUtc != file.LastWriteTimeUtc)
            {
                entry = new MusicFingerprint { Size = file.Length, WriteUtc = file.LastWriteTimeUtc };

                if (await Task.Run(() => _fingerprint(ffmpeg, track.Path), cancellationToken) is { } made)
                {
                    (entry.Fingerprint, entry.Seconds) = made;
                }

                Remember(track.Path, entry);
                changed = true;
            }

            if (entry.Seconds > 0)
            {
                lengths[track.Path] = entry.Seconds;
            }
        }

        if (changed)
        {
            Save();
        }

        return lengths;
    }

    private MusicFingerprint? Known(string path)
    {
        lock (_sync)
        {
            return Load().GetValueOrDefault(path);
        }
    }

    private void Remember(string path, MusicFingerprint entry)
    {
        lock (_sync)
        {
            Load()[path] = entry;
        }
    }

    private void Save()
    {
        lock (_sync)
        {
            // Tracks that are gone are forgotten, once a run: looking for
            // every one of them on each save would be slow.
            if (!_pruned)
            {
                _pruned = true;

                foreach (var gone in Load().Keys.Where(path => !File.Exists(path)).ToList())
                {
                    _known!.Remove(gone);
                }
            }

            JsonFileStore.Save(_file, _known!);
        }
    }

    private Dictionary<string, MusicFingerprint> Load() =>
        _known ??= new Dictionary<string, MusicFingerprint>(
            JsonFileStore.Load<Dictionary<string, MusicFingerprint>>(_file) ?? [],
            StringComparer.OrdinalIgnoreCase);
}
