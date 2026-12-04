using System.Collections.Concurrent;

namespace Simplifiarr.Core.Utilities;

/// <summary>How one online source has answered since a point in time.</summary>
public sealed record SourceCount(string Source, int Answered, int Refused, int NotFound, int Failed, int Remembered)
{
    public int Asked => Answered + Refused + NotFound + Failed;
}

/// <summary>
/// Counts what the metadata sources answer (MusicBrainz, AcoustID, Deezer,
/// Apple and the rest), so a check can show them live: "MusicBrainz: 205
/// answered, 13 refused". Every request through the app's HTTP clients is
/// counted; a check takes a <see cref="Snapshot"/> when it starts and shows
/// what came after it.
/// </summary>
public static class SourceTally
{
    public const string Answered = "answered";
    public const string Refused = "refused";
    public const string NotFound = "not found";
    public const string Failed = "failed";

    /// <summary>Known without asking: a track's sound kept from an earlier check.</summary>
    public const string Remembered = "remembered";

    public const string AcoustId = "AcoustID";

    private static readonly ConcurrentDictionary<string, int> Counts = new(StringComparer.Ordinal);

    // Asked in this order on the page.
    private static readonly string[] Order = ["MusicBrainz", AcoustId, "Deezer", "Apple", "Cover Art Archive"];

    public static void Add(string source, string what) =>
        Counts.AddOrUpdate(source + "|" + what, 1, (_, count) => count + 1);

    /// <summary>One request and its answer: a status code, or null when it got none.</summary>
    public static void Request(Uri? address, int? status)
    {
        if (SourceOf(address) is { } source)
        {
            Add(source, Outcome(status));
        }
    }

    public static string? SourceOf(Uri? address)
    {
        var host = address?.Host.ToLowerInvariant();

        return host switch
        {
            null => null,
            "coverartarchive.org" or "archive.org" => "Cover Art Archive",
            _ when host == "musicbrainz.org" || host.EndsWith(".musicbrainz.org", StringComparison.Ordinal) => "MusicBrainz",
            _ when host.EndsWith("acoustid.org", StringComparison.Ordinal) => AcoustId,
            _ when host.EndsWith("deezer.com", StringComparison.Ordinal) => "Deezer",
            _ when host == "itunes.apple.com" => "Apple",
            _ => null
        };
    }

    /// <summary>Busy or limiting (429, 503) is "refused"; 404 is "not found"; any other error, or no answer, "failed".</summary>
    public static string Outcome(int? status) =>
        status switch
        {
            null => Failed,
            429 or 503 => Refused,
            404 => NotFound,
            >= 400 => Failed,
            _ => Answered
        };

    public static IReadOnlyDictionary<string, int> Snapshot() => new Dictionary<string, int>(Counts);

    /// <summary>Each source's counts since <paramref name="snapshot"/>, only the sources asked since.</summary>
    public static IReadOnlyList<SourceCount> Since(IReadOnlyDictionary<string, int> snapshot)
    {
        var bySource = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);

        foreach (var (key, count) in Counts)
        {
            var more = count - snapshot.GetValueOrDefault(key);

            if (more <= 0)
            {
                continue;
            }

            var split = key.IndexOf('|');
            var source = key[..split];

            if (!bySource.TryGetValue(source, out var kinds))
            {
                bySource[source] = kinds = new Dictionary<string, int>(StringComparer.Ordinal);
            }

            kinds[key[(split + 1)..]] = more;
        }

        return bySource
            .Select(pair => new SourceCount(
                pair.Key,
                pair.Value.GetValueOrDefault(Answered),
                pair.Value.GetValueOrDefault(Refused),
                pair.Value.GetValueOrDefault(NotFound),
                pair.Value.GetValueOrDefault(Failed),
                pair.Value.GetValueOrDefault(Remembered)))
            .OrderBy(count => Array.IndexOf(Order, count.Source) is var at and >= 0 ? at : Order.Length)
            .ThenBy(count => count.Source, StringComparer.Ordinal)
            .ToList();
    }
}
