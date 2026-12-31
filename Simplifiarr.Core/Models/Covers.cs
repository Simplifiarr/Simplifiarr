namespace Simplifiarr.Core.Models;

/// <summary>The kinds of title the Covers page finds covers for.</summary>
public enum CoverKind
{
    Album,
    Book,
    Audiobook,

    /// <summary>A music artist's own picture, shown on their page in Jellyfin.</summary>
    Artist,

    /// <summary>A book or audiobook author's own picture, shown on their page in Jellyfin.</summary>
    Author
}

/// <summary>How sure a found cover is the right one.</summary>
public enum CoverMatch
{
    /// <summary>Found by an id the title already has (Audible id, MusicBrainz id, ISBN).</summary>
    Exact,

    /// <summary>Found by name, and the name and author or artist agree.</summary>
    Close,

    /// <summary>Found by name, but something differs: worth a look first.</summary>
    Unsure
}

/// <summary>
/// One album, book or audiobook in Jellyfin, with what is known about it
/// for finding its cover.
/// </summary>
/// <param name="Path">The album's folder, or the book's or audiobook's file.</param>
/// <param name="Creator">The artist, or the author.</param>
/// <param name="FullTitle">An audiobook's whole title from its tags, subtitle and all.</param>
public sealed record CoverItem(
    string Id,
    CoverKind Kind,
    string Name,
    string Creator,
    string FullTitle,
    int? Year,
    string Path,
    bool HasCover)
{
    public string MusicBrainzReleaseGroup { get; init; } = string.Empty;

    public string MusicBrainzRelease { get; init; } = string.Empty;

    public string Isbn { get; init; } = string.Empty;

    /// <summary>An Audible id, from the title's tags or the "[B0...]" in its folder name.</summary>
    public string Asin { get; init; } = string.Empty;

    /// <summary>Jellyfin's tag for the cover it shows now; empty when there is none.</summary>
    public string CoverTag { get; init; } = string.Empty;

    /// <summary>
    /// Jellyfin lists a cover for it, but the picture is gone or can't be
    /// shown, so it counts as having none (<see cref="HasCover"/> is false).
    /// </summary>
    public bool IsBroken { get; init; }

    /// <summary>When Jellyfin added it, if it says.</summary>
    public DateTime? Added { get; init; }
}

/// <summary>One cover that could be used.</summary>
/// <param name="Url">The full-size picture.</param>
/// <param name="FoundAs">The title and author or artist it was found under.</param>
public sealed record CoverOption(
    string Source,
    string Url,
    string ThumbnailUrl,
    int? Width,
    int? Height,
    string FoundAs,
    CoverMatch Match)
{
    /// <summary>A smaller copy to use when the full one is too big to fetch.</summary>
    public string FallbackUrl { get; init; } = string.Empty;

    public bool IsSmall => Width is { } width && Height is { } height && Math.Max(width, height) < 1000;
}

/// <summary>The covers found for one title, best first.</summary>
public sealed record CoverSuggestion(
    CoverItem Item,
    IReadOnlyList<CoverOption> Options,
    IReadOnlyList<string> Notes)
{
    /// <summary>What the quick sites found, with a slower one (iTunes) still to come.</summary>
    public bool StillLooking { get; init; }

    /// <summary>
    /// The one to suggest: the surest that is big enough to look sharp, or
    /// else the surest; never one that is only a guess.
    /// </summary>
    public CoverOption? Best =>
        Options.FirstOrDefault(option => option.Match != CoverMatch.Unsure && !option.IsSmall) ??
        Options.FirstOrDefault(option => option.Match != CoverMatch.Unsure);
}

/// <summary>What adding a cover did.</summary>
/// <param name="SavedTo">The cover file written next to the title, if one was.</param>
public sealed record CoverResult(
    string ItemId,
    bool Done,
    string Message,
    string? SavedTo = null);
