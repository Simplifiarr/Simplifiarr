using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Utilities;

/// <summary>
/// Reads many tracks' tags, keeping them on disk so a file that hasn't
/// changed (same size, same time) isn't read again. Music cleanup and the
/// Metadata Fixer share the one file.
/// </summary>
public static class MusicTagCache
{
    private static readonly object OneAtATime = new();

    private sealed class Entry
    {
        public long Size { get; set; }
        public DateTime WriteUtc { get; set; }

        /// <summary>The reader that read it; an older one's tags are read again.</summary>
        public int Version { get; set; }

        public MusicTags Tags { get; set; } = new();
    }

    /// <summary>
    /// Every file's tags, by its full path. Only the files given are kept
    /// in the cache afterwards, unless <paramref name="keepOthers"/>.
    /// </summary>
    public static Dictionary<string, MusicTags> Read(
        string cacheFile,
        IReadOnlyList<FileInfo> files,
        Action<int, int>? progress = null,
        bool keepOthers = false,
        CancellationToken cancellationToken = default)
    {
        lock (OneAtATime)
        {
            var cache = JsonFileStore.Load<Dictionary<string, Entry>>(cacheFile) ?? [];
            cache = new Dictionary<string, Entry>(cache, StringComparer.OrdinalIgnoreCase);

            var fresh =
                keepOthers
                    ? new Dictionary<string, Entry>(cache, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

            var tags = new Dictionary<string, MusicTags>(StringComparer.OrdinalIgnoreCase);
            var done = 0;

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (++done % 200 == 0)
                {
                    progress?.Invoke(done, files.Count);
                }

                var read =
                    cache.TryGetValue(file.FullName, out var cached) &&
                    cached.Size == file.Length &&
                    cached.WriteUtc == file.LastWriteTimeUtc &&
                    cached.Version == MusicTagReader.Version
                        ? cached.Tags
                        : MusicTagReader.Read(file.FullName);

                fresh[file.FullName] = new Entry { Size = file.Length, WriteUtc = file.LastWriteTimeUtc, Version = MusicTagReader.Version, Tags = read };
                tags[file.FullName] = read;
            }

            JsonFileStore.Save(cacheFile, fresh);

            return tags;
        }
    }
}
