using System.Net;
using System.Text.Json;

namespace Simplifiarr.Core.Services;

/// <summary>A MusicBrainz recording a fingerprint was heard as, and the releases it's on.</summary>
public sealed record HeardRecording(string Id, string? Title, string? Artist, IReadOnlyList<string> ReleaseIds);

/// <summary>What AcoustID heard one track as: how alike the sound is (0 to 1), and the recordings it could be.</summary>
public sealed record HeardTrack(double Score, IReadOnlyList<HeardRecording> Recordings);

public interface IAcoustIdClient
{
    /// <summary>
    /// What a fingerprint is, best first; null when AcoustID doesn't know it.
    /// Throws <see cref="InvalidOperationException"/> when a key is refused,
    /// and marks <paramref name="answer"/> when no answer came.
    /// </summary>
    Task<HeardTrack?> LookupAsync(string appKey, string? userKey, string fingerprint, int seconds, MusicLookupAnswer? answer = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// Asks AcoustID (free for non-commercial use) what a Chromaprint
/// fingerprint is. Its rule: about three requests a second, slower when
/// asked to.
/// </summary>
public sealed class AcoustIdClient(HttpClient http) : IAcoustIdClient
{
    private const string Lookup = "https://api.acoustid.org/v2/lookup";

    private static readonly TimeSpan Gap = TimeSpan.FromMilliseconds(350);
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);
    private static DateTime _lastUtc = DateTime.MinValue;

    public async Task<HeardTrack?> LookupAsync(string appKey, string? userKey, string fingerprint, int seconds, MusicLookupAnswer? answer = null, CancellationToken cancellationToken = default)
    {
        // Turned away (too busy): wait, then once more, a little longer.
        foreach (var wait in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5) })
        {
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, cancellationToken);
            }

            await OneAtATime.WaitAsync(cancellationToken);

            HttpResponseMessage response;

            try
            {
                var since = DateTime.UtcNow - _lastUtc;

                if (since < Gap)
                {
                    await Task.Delay(Gap - since, cancellationToken);
                }

                using var request = new HttpRequestMessage(HttpMethod.Post, Lookup)
                {
                    Content = new FormUrlEncodedContent(
                        new Dictionary<string, string>
                        {
                            ["format"] = "json",
                            ["meta"] = "recordings releaseids",
                            ["duration"] = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ["fingerprint"] = fingerprint
                        })
                };

                // Headers, not the address: keys stay out of logs.
                request.Headers.Add("Acoustid-App-Key", appKey.Trim());

                if (!string.IsNullOrWhiteSpace(userKey))
                {
                    request.Headers.Add("Acoustid-User-Key", userKey.Trim());
                }

                response = await http.SendAsync(request, cancellationToken);
            }
            catch (HttpRequestException)
            {
                MarkUnanswered(answer);

                return null;
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                MarkUnanswered(answer);

                return null;
            }
            finally
            {
                _lastUtc = DateTime.UtcNow;
                OneAtATime.Release();
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);

                if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                {
                    continue;
                }

                return Parse(body);
            }
        }

        MarkUnanswered(answer);

        return null;
    }

    /// <summary>
    /// A lookup's answer: the best result that names a recording. Throws
    /// <see cref="InvalidOperationException"/> with AcoustID's own words
    /// when it refused (a wrong key, a key it needs).
    /// </summary>
    public static HeardTrack? Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        if (Text(root, "status") != "ok")
        {
            var message = root.TryGetProperty("error", out var error) ? Text(error, "message") : null;

            throw new InvalidOperationException($"AcoustID refused it: {message ?? "no reason given"}.");
        }

        if (!root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var result in results.EnumerateArray().OrderByDescending(result => result.TryGetProperty("score", out var score) ? score.GetDouble() : 0))
        {
            if (!result.TryGetProperty("recordings", out var recordings) || recordings.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var heard =
                recordings.EnumerateArray()
                    .Where(recording => Text(recording, "id") is not null)
                    .Select(recording => new HeardRecording(
                        Text(recording, "id")!,
                        Text(recording, "title"),
                        recording.TryGetProperty("artists", out var artists) && artists.ValueKind == JsonValueKind.Array
                            ? string.Join(", ", artists.EnumerateArray().Select(artist => Text(artist, "name")).Where(name => name is not null)) is { Length: > 0 } names ? names : null
                            : null,
                        recording.TryGetProperty("releases", out var releases) && releases.ValueKind == JsonValueKind.Array
                            ? releases.EnumerateArray().Select(release => release.ValueKind == JsonValueKind.String ? release.GetString() : Text(release, "id")).OfType<string>().Distinct().ToList()
                            : []))
                    .ToList();

            if (heard.Count > 0)
            {
                return new HeardTrack(result.TryGetProperty("score", out var score) ? score.GetDouble() : 0, heard);
            }
        }

        return null;
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void MarkUnanswered(MusicLookupAnswer? answer)
    {
        if (answer is not null)
        {
            answer.Unanswered = true;
        }
    }
}
