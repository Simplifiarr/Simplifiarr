using System.Globalization;
using System.Net;
using System.Text.Json;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services;

/// <summary>What a tracker site says about your account.</summary>
/// <param name="RequiredRatio">Gazelle: the ratio you must keep, below which you're on ratio watch.</param>
/// <param name="HitAndRuns">Every hit-and-run the site has ever counted against you; it only goes up.</param>
/// <param name="ActiveHitAndRuns">Those still standing, when the site says; UNIT3D's API doesn't.</param>
public sealed record TrackerAccount(int? HitAndRuns, bool? HitAndRunWarned, bool? Warned, double? Ratio, int? Seeding, double? RequiredRatio = null, int? ActiveHitAndRuns = null);

/// <summary>Reads your account from a tracker site. Only reads.</summary>
public interface ITrackerSiteClient
{
    /// <summary>The account, or a problem in plain words. Keys and cookies never appear in the problem.</summary>
    Task<(TrackerAccount? Account, string? Problem)> ReadAsync(TrackerSite site);
}

public sealed class TrackerSiteClient : ITrackerSiteClient
{
    private readonly HttpClient _http;

    public TrackerSiteClient(HttpClient http)
    {
        _http = http;
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    public async Task<(TrackerAccount? Account, string? Problem)> ReadAsync(TrackerSite site)
    {
        if (Problem(site) is { } missing)
        {
            return (null, missing);
        }

        var root = site.Url.Trim().TrimEnd('/');

        try
        {
            switch (site.Kind)
            {
                case TrackerSiteKind.DigitalCore:
                {
                    var (body, problem) = await GetAsync($"{root}/api/v1/status", request =>
                        request.Headers.Add("Cookie", $"uid={site.CookieUid.Trim()}; pass={site.CookiePass.Trim()}"));

                    return problem is not null ? (null, Refused(site, problem))
                        : ParseDigitalCore(body!) is { } account ? (account, null)
                        : (null, Unexpected);
                }

                case TrackerSiteKind.Gazelle:
                    return await ReadGazelleAsync(root, site);

                default:
                {
                    var (body, problem) = await GetAsync($"{root}/api/user", request =>
                        // In a header rather than the address, so it can't end up in a log.
                        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", site.ApiKey.Trim()));

                    return problem is not null ? (null, Refused(site, problem))
                        : ParseUnit3d(body!) is { } account ? (account, null)
                        : (null, Unexpected);
                }
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return (null, exception is TaskCanceledException
                ? "The site didn't answer in time."
                : "Couldn't reach the site. Check the address, and that it's up.");
        }
    }

    private const string Unexpected = "The site's answer wasn't what was expected.";

    private const string NotAccepted = "refused";

    /// <summary>
    /// Gazelle: the index for the ratio and seeding, then the profile for a
    /// warning. Most sites want "token KEY"; a few take the key alone, which
    /// is tried when the first is refused.
    /// </summary>
    private async Task<(TrackerAccount? Account, string? Problem)> ReadGazelleAsync(string root, TrackerSite site)
    {
        var key = site.ApiKey.Trim();
        string? authorization = null;
        TrackerAccount? account = null;
        int? id = null;

        foreach (var style in new[] { $"token {key}", key })
        {
            var (body, problem) = await GetAsync($"{root}/ajax.php?action=index", request =>
                request.Headers.TryAddWithoutValidation("Authorization", style));

            if (problem is null && ParseGazelleIndex(body!) is { } index)
            {
                (account, id) = index;
                authorization = style;

                break;
            }

            if (problem is not null && problem != NotAccepted)
            {
                return (null, problem);
            }
        }

        if (account is null || authorization is null)
        {
            return (null, "The site didn't accept the API key, or doesn't have Gazelle's API.");
        }

        if (id is { } userId)
        {
            var (body, problem) = await GetAsync($"{root}/ajax.php?action=user&id={userId}", request =>
                request.Headers.TryAddWithoutValidation("Authorization", authorization));

            // The profile only adds a warning and a seeding count the index may not have.
            if (problem is null && ParseGazelleUser(body!) is { } user)
            {
                account = account with { Warned = user.Warned ?? account.Warned, Seeding = account.Seeding ?? user.Seeding };
            }
        }

        return (account, null);
    }

    /// <summary>The body, or a problem: <see cref="NotAccepted"/> when the site refused the login.</summary>
    private async Task<(string? Body, string? Problem)> GetAsync(string url, Action<HttpRequestMessage> sign)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        request.Headers.Accept.ParseAdd("application/json");
        sign(request);

        using var response = await _http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || body.TrimStart().StartsWith('<'))
        {
            return (null, NotAccepted);
        }

        return response.IsSuccessStatusCode ? (body, null) : (null, $"The site answered HTTP {(int)response.StatusCode}.");
    }

    private static string Refused(TrackerSite site, string problem) =>
        problem != NotAccepted ? problem
        : site.Kind == TrackerSiteKind.DigitalCore ? "DigitalCore didn't accept the cookies. Log in there and copy uid and pass again."
        : "The site didn't accept the API key, or doesn't have UNIT3D's API.";

    /// <summary>What's missing or wrong in a site's details, or null when it can be read.</summary>
    public static string? Problem(TrackerSite site)
    {
        if (!Uri.TryCreate(site.Url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return "The address must start with https://.";
        }

        if (site.Kind == TrackerSiteKind.DigitalCore)
        {
            return Cookie(site.CookieUid) && Cookie(site.CookiePass) ? null : "Paste the uid and pass cookies.";
        }

        return string.IsNullOrWhiteSpace(site.ApiKey) || site.ApiKey.Any(char.IsControl) ? "Paste the site's API key." : null;
    }

    // A cookie value can't hold a semicolon, a control character or anything
    // past Latin-1 (a sign the browser cut it short when copying).
    private static bool Cookie(string value) =>
        value.Trim() is { Length: > 0 } trimmed && trimmed.All(character => character is > ' ' and < '\u007F' and not ';');

    // ------------------------------------------------------------ reading

    /// <summary>
    /// UNIT3D's /api/user: flat, or wrapped in "data" on some sites; numbers
    /// may come as strings. Its hit_and_runs is the all-time count; which are
    /// still active is only on the site's own pages.
    /// </summary>
    public static TrackerAccount? ParseUnit3d(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var user = document.RootElement;

            if (user.ValueKind == JsonValueKind.Object && user.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                user = data;
            }

            if (user.ValueKind != JsonValueKind.Object || !user.TryGetProperty("hit_and_runs", out _) && !user.TryGetProperty("ratio", out _))
            {
                return null;
            }

            return new TrackerAccount(
                (int?)Number(user, "hit_and_runs"),
                null,
                null,
                Number(user, "ratio"),
                (int?)Number(user, "seeding"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Gazelle's ajax.php?action=index: "status" is "success", and the
    /// account is under response.userstats. Gazelle has no hit-and-runs; its
    /// warning sign is a ratio below the required ratio (ratio watch).
    /// </summary>
    public static (TrackerAccount Account, int? Id)? ParseGazelleIndex(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (!root.TryGetProperty("status", out var status) || status.GetString() != "success" ||
                !root.TryGetProperty("response", out var response) ||
                !response.TryGetProperty("userstats", out var stats) || stats.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var uploaded = Number(stats, "uploaded");
            var downloaded = Number(stats, "downloaded");

            // Worked out from the totals: Gazelle says -1 for an endless ratio.
            double? ratio = uploaded is { } up && downloaded is > 0 and var down ? up / down : Number(stats, "ratio") is >= 0 and var given ? given : null;

            return (
                new TrackerAccount(null, null, null, ratio, (int?)Number(stats, "seedingcount"), Number(stats, "requiredratio")),
                (int?)Number(response, "id"));
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Gazelle's ajax.php?action=user: response.personal.warned, and response.community.seeding when not hidden.</summary>
    public static (bool? Warned, int? Seeding)? ParseGazelleUser(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);

            if (!document.RootElement.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            bool? warned =
                response.TryGetProperty("personal", out var personal) && personal.TryGetProperty("warned", out var flag) &&
                flag.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? flag.GetBoolean()
                    : null;

            int? seeding = response.TryGetProperty("community", out var community) && community.ValueKind == JsonValueKind.Object
                ? (int?)Number(community, "seeding")
                : null;

            return (warned, seeding);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>DigitalCore's /api/v1/status: the account is under "user"; flags are "yes" or "no".</summary>
    public static TrackerAccount? ParseDigitalCore(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);

            if (!document.RootElement.TryGetProperty("user", out var user) || user.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var uploaded = Number(user, "uploaded");
            var downloaded = Number(user, "downloaded");

            return new TrackerAccount(
                (int?)Number(user, "hit_and_run_total"),
                Flag(user, "hnr_warned"),
                Flag(user, "warned"),
                uploaded is { } up && downloaded is > 0 and var down ? up / down : null,
                (int?)Number(user, "myseedstotal"),
                ActiveHitAndRuns: (int?)Number(user, "hnr"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.Number => value.GetDouble(),
                JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => null
            }
            : null;

    private static bool? Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? string.Equals(value.GetString(), "yes", StringComparison.OrdinalIgnoreCase)
            : null;
}
