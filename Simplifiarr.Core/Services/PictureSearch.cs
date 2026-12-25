namespace Simplifiarr.Core.Services;

/// <summary>A search site, and how its picture search is asked ("{0}" is the words).</summary>
public sealed record PictureSearchSite(string Key, string Name, string Address);

/// <summary>
/// Picture searches on the web. A page can't see which search engine a
/// browser uses, so it starts on the one that browser comes with, and the
/// one picked instead is remembered in that browser.
/// </summary>
public static class PictureSearch
{
    public static readonly IReadOnlyList<PictureSearchSite> Sites =
    [
        new("google", "Google", "https://www.google.com/search?udm=2&q={0}"),
        new("bing", "Bing", "https://www.bing.com/images/search?q={0}"),
        new("duckduckgo", "DuckDuckGo", "https://duckduckgo.com/?iax=images&ia=images&q={0}"),
        new("brave", "Brave", "https://search.brave.com/images?q={0}"),
        new("yahoo", "Yahoo", "https://images.search.yahoo.com/search/images?p={0}"),
        new("ecosia", "Ecosia", "https://www.ecosia.org/images?q={0}")
    ];

    /// <summary>The site with this key; Google for one that isn't known.</summary>
    public static PictureSearchSite Find(string? key) =>
        Sites.FirstOrDefault(site => string.Equals(site.Key, key, StringComparison.OrdinalIgnoreCase)) ?? Sites[0];

    public static string Url(string? key, string words) =>
        string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            Find(key).Address,
            Uri.EscapeDataString(string.Join(' ', words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))));
}
