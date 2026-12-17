using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// After the music history is reset, an album is looked up as if it were
/// new, instead of going by the MusicBrainz id an earlier fix put in its
/// files, until something is decided about it again. Kept on disk, so the
/// nightly check and a restart go on with it.
/// </summary>
public sealed class MusicFreshStart
{
    private sealed class Kept
    {
        public DateTime? ResetUtc { get; set; }

        /// <summary>Album folders applied, or matched or edited by hand, since the reset.</summary>
        public HashSet<string> Settled { get; set; } = [];
    }

    private readonly string _file;
    private readonly object _sync = new();
    private Kept? _kept;

    public MusicFreshStart(string folder) =>
        _file = Path.Combine(folder, "music-fresh-start.json");

    public void Begin()
    {
        lock (_sync)
        {
            _kept = new Kept { ResetUtc = DateTime.UtcNow };
            JsonFileStore.Save(_file, _kept, indented: true);
        }
    }

    /// <summary>Whether the album is to be looked up as if it were new.</summary>
    public bool For(string folder)
    {
        lock (_sync)
        {
            var kept = Load();

            return kept.ResetUtc is not null && !kept.Settled.Contains(Key(folder));
        }
    }

    /// <summary>Something was decided about the album: its id is gone by again.</summary>
    public void Settle(string folder)
    {
        lock (_sync)
        {
            var kept = Load();

            if (kept.ResetUtc is not null && kept.Settled.Add(Key(folder)))
            {
                JsonFileStore.Save(_file, kept, indented: true);
            }
        }
    }

    private Kept Load() => _kept ??= JsonFileStore.Load<Kept>(_file) ?? new Kept();

    private static string Key(string folder) => Path.TrimEndingDirectorySeparator(folder).ToLowerInvariant();
}
