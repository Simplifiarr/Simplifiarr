using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Utilities;

/// <summary>
/// What a torrent is (films, TV, music, books) as the indexers' categories
/// say it: their top-level Newznab numbers. A tracker that carries only
/// films and TV is never asked for an album, nor a music tracker for a show.
/// </summary>
public static class CrossSeedKinds
{
    public const int Movies = 2000;
    public const int Audio = 3000;
    public const int Tv = 5000;
    public const int Books = 7000;

    /// <summary>The kinds the tracker list marks, in this order. Others (adult, games, software) aren't shown.</summary>
    public static readonly IReadOnlyList<int> Shown = [Movies, Tv, Audio, Books];

    private static readonly HashSet<string> Video =
        new(StringComparer.OrdinalIgnoreCase) { ".mkv", ".mp4", ".avi", ".m4v", ".ts", ".m2ts", ".wmv", ".mov", ".mpg", ".mpeg", ".webm" };

    private static readonly HashSet<string> Book =
        new(StringComparer.OrdinalIgnoreCase) { ".epub", ".mobi", ".azw", ".azw3", ".pdf", ".cbz", ".cbr", ".djvu", ".fb2" };

    private static readonly HashSet<string> AudioBook =
        new(StringComparer.OrdinalIgnoreCase) { ".m4b", ".aax" };

    public static string Label(int kind) =>
        kind switch
        {
            Movies => "Movies",
            Tv => "TV",
            Audio => "Music",
            Books => "Books",
            _ => kind.ToString()
        };

    /// <summary>A category's top level: 5070 (TV/Anime) is 5000. Trackers' own numbers (100000 and up) are none.</summary>
    public static int? Root(int category) =>
        category is >= 1000 and < 100000 ? category / 1000 * 1000 : null;

    /// <summary>
    /// The kinds an indexer may hold a torrent of these files under; null
    /// when they don't say (no files known, nothing it recognises), and then
    /// every tracker is asked. The kind with the most bytes wins; video is
    /// TV when the name says an episode, season or air date.
    /// </summary>
    public static IReadOnlySet<int>? Of(IEnumerable<(string Path, long Bytes)> files, ParsedRelease parsed)
    {
        long video = 0, audio = 0, audioBook = 0, book = 0;

        foreach (var (path, bytes) in files)
        {
            var extension = Path.GetExtension(path);

            if (Video.Contains(extension)) video += bytes;
            else if (AudioBook.Contains(extension)) audioBook += bytes;
            else if (MusicFormats.IsAudio(extension)) audio += bytes;
            else if (Book.Contains(extension)) book += bytes;
        }

        var most = new[] { video, audio, audioBook, book }.Max();
        var episodic = parsed.Season is not null || parsed.Episode is not null || parsed.AirDate is not null;

        if (most <= 0)
        {
            return null;
        }

        // Audiobooks are under Audio on some trackers and Books on others.
        return most == video ? new HashSet<int> { episodic ? Tv : Movies }
            : most == audioBook ? new HashSet<int> { Audio, Books }
            : most == audio ? new HashSet<int> { Audio }
            : new HashSet<int> { Books };
    }

    /// <summary>Whether a tracker is worth asking: it carries one of these kinds, or its categories aren't known.</summary>
    public static bool Carries(IReadOnlySet<int> carried, IReadOnlySet<int>? kinds) =>
        kinds is null || carried.Count == 0 || carried.Overlaps(kinds);
}
