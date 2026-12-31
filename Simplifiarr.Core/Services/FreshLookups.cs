namespace Simplifiarr.Core.Services;

/// <summary>
/// While one item is checked again because someone asked, answers a site gave
/// before then aren't used: the site is asked again, once per question. The
/// rest of the app keeps using them meanwhile. OMDb and AniDB aren't part of
/// it: one has a daily allowance, the other bans for asking the same twice a day.
/// </summary>
public static class FreshLookups
{
    private static readonly AsyncLocal<DateTime?> Since = new();

    /// <summary>Whether this runs as part of such a check.</summary>
    public static bool Active => Since.Value is not null;

    /// <summary>Starts one, for the calling async method and what it awaits.</summary>
    public static void Begin() => Since.Value = DateTime.UtcNow;

    /// <summary>Whether an answer kept since <paramref name="keptUtc"/> may be used.</summary>
    public static bool Allows(DateTime keptUtc) => Since.Value is not { } since || keptUtc >= since;
}
