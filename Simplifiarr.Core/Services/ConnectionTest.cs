namespace Simplifiarr.Core.Services;

/// <summary>Settings' "Test" buttons: does an app answer at this address?</summary>
public static class ConnectionTest
{
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    /// <summary>Null when the app answered; otherwise what went wrong, in words.</summary>
    public static async Task<string?> TryGetAsync(HttpClient client, Uri uri, string? apiKey)
    {
        using var timeout = new CancellationTokenSource(Wait);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);

            if (apiKey is not null)
            {
                request.Headers.Add("X-Api-Key", apiKey);
            }

            using var response = await client.SendAsync(request, timeout.Token);

            if (response.IsSuccessStatusCode)
            {
                return null;
            }

            return (int)response.StatusCode is 401 or 403
                ? "It answered, but refused the request. Check the API key."
                : $"It answered with an error: {(int)response.StatusCode} {response.ReasonPhrase}.";
        }
        catch (TaskCanceledException)
        {
            return $"No answer within {Wait.TotalSeconds:0} seconds. Check the address and that the app is running.";
        }
        catch (HttpRequestException exception)
        {
            return $"Couldn't reach it: {exception.Message}";
        }
    }
}
