using System.Globalization;
using System.Net;
using System.Text.Json;
using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services;

/// <summary>What a tracker site says about your account.</summary>
public sealed record TrackerAccount(int? HitAndRuns, bool? HitAndRunWarned, bool? Warned, double? Ratio, int? Seeding);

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
        if (Problem(site) is { } problem)
        {
            return (null, problem);
        }

        var root = site.Url.Trim().TrimEnd('/');

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            site.Kind == TrackerSiteKind.DigitalCore ? $"{root}/api/v1/status" : $"{root}/api/user");

        request.Headers.Accept.ParseAdd("application/json");

        if (site.Kind == TrackerSiteKind.DigitalCore)
        {
            request.Headers.Add("Cookie", $"uid={site.CookieUid.Trim()}; pass={site.CookiePass.Trim()}");
        }
        else
        {
            // In a header rather than the address, so it can't end up in a log.
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", site.ApiKey.Trim());
        }

        try
        {
            using var response = await _http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
                body.TrimStart().StartsWith('<'))
            {
                return (null, site.Kind == TrackerSiteKind.DigitalCore
                    ? "DigitalCore didn't accept the cookies. Log in there and copy uid and pass again."
                    : "The site didn't accept the API key, or doesn't have UNIT3D's API.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return (null, $"The site answered HTTP {(int)response.StatusCode}.");
            }

            var account = site.Kind == TrackerSiteKind.DigitalCore ? ParseDigitalCore(body) : ParseUnit3d(body);

            return account is null ? (null, "The site's answer wasn't what was expected.") : (account, null);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return (null, exception is TaskCanceledException
                ? "The site didn't answer in time."
                : "Couldn't reach the site. Check the address, and that it's up.");
        }
    }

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

    /// <summary>UNIT3D's /api/user: flat, or wrapped in "data" on some sites; numbers may come as strings.</summary>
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
                (int?)Number(user, "myseedstotal"));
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
