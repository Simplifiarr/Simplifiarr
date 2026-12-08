using System.Text.RegularExpressions;

namespace Simplifiarr.Core.Utilities;

/// <summary>
/// How a music library's folders are named: Artist\Album (Year), with an
/// album's discs in "CD 01", "CD 02" folders inside it. Read from Lidarr's
/// naming settings when Lidarr is set up, so tidying puts albums where
/// Lidarr would and Lidarr never moves them back; Lidarr's own defaults
/// otherwise. Track file names aren't part of it: they're left as they are.
/// </summary>
public sealed partial record MusicLayout(string ArtistFormat, string AlbumFormat, string DiscFormat, string Source)
{
    /// <summary>Lidarr's own defaults.</summary>
    public static readonly MusicLayout Default = new("{Artist Name}", "{Album Title} ({Release Year})", "{Medium Format} {medium:00}", "Lidarr's standard naming");

    /// <summary>
    /// The layout in Lidarr's naming settings: its artist folder format, and
    /// the folders in front of the file name in its track formats. Default
    /// when they're empty or use something a folder can't be named from
    /// here (an album folder of two levels, a token only Lidarr knows).
    /// </summary>
    public static MusicLayout FromLidarr(string? artistFolderFormat, string? standardTrackFormat, string? multiDiscTrackFormat)
    {
        static string[] Folders(string? format) =>
            string.IsNullOrWhiteSpace(format) ? [] : format.Split('/', '\\')[..^1];

        var album = Folders(standardTrackFormat);
        var multi = Folders(multiDiscTrackFormat);

        var layout = new MusicLayout(
            string.IsNullOrWhiteSpace(artistFolderFormat) ? Default.ArtistFormat : artistFolderFormat.Trim(),
            album is [{ } one] ? one.Trim() : Default.AlbumFormat,
            multi is [_, { } disc] ? disc.Trim() : Default.DiscFormat,
            "Lidarr's naming");

        var unknown = new[] { layout.ArtistFormat, layout.AlbumFormat, layout.DiscFormat }.SelectMany(Tokens).Where(token => !Known(token)).ToList();

        return unknown.Count == 0
            ? layout
            : Default with { Source = $"Lidarr's standard naming (Lidarr's own uses {string.Join(", ", unknown.Distinct().Select(token => "{" + token + "}"))}, which tidying can't fill in)" };
    }

    public string ArtistFolder(string artist) =>
        Render(ArtistFormat, artist, null, null, null);

    public string AlbumFolder(string album, string? year, string? artist) =>
        Render(AlbumFormat, artist, album, year, null);

    /// <summary>A disc's folder inside its album: "CD 02". Tags don't say a disc's format, so it's a CD.</summary>
    public string DiscFolder(int disc) =>
        Render(DiscFormat, null, null, null, disc);

    private static IEnumerable<string> Tokens(string format) =>
        Token().Matches(format).Select(match => match.Groups[1].Value);

    private static bool Known(string token) =>
        Value(token, "a", "b", "2000", 1) is not null;

    // Lidarr's tokens, as far as tags can fill them in.
    private static string? Value(string token, string? artist, string? album, string? year, int? disc)
    {
        var (name, format) = token.Split(':', 2) is [var left, var right] ? (left, right) : (token, null);

        return name.Trim().ToLowerInvariant() switch
        {
            "artist name" or "artist cleanname" => artist ?? string.Empty,
            "artist namethe" => The(artist ?? string.Empty),
            "artist namefirstcharacter" => artist is { Length: > 0 } ? The(artist)[..1].ToUpperInvariant() : string.Empty,
            "album title" or "album cleantitle" => album ?? string.Empty,
            "album titlethe" => The(album ?? string.Empty),
            "release year" => year is { Length: >= 4 } && int.TryParse(year[..4], out _) ? year[..4] : string.Empty,
            "medium format" => disc is null ? string.Empty : "CD",
            "medium" => disc is null ? string.Empty : disc.Value.ToString(format ?? "0"),
            "album disambiguation" or "artist disambiguation" or "album type" => string.Empty,
            _ => null
        };
    }

    // "The Gulls" is "Gulls, The", as Lidarr writes it.
    private static string The(string name) =>
        name.StartsWith("The ", StringComparison.OrdinalIgnoreCase) ? $"{name[4..]}, {name[..3]}" : name;

    private static string Render(string format, string? artist, string? album, string? year, int? disc)
    {
        var text = Token().Replace(format, match => Value(match.Groups[1].Value, artist, album, year, disc) ?? string.Empty);

        // An empty year leaves "()" behind: "Harbour Lights ()" is "Harbour Lights".
        text = EmptyBrackets().Replace(text, string.Empty);
        text = Spaces().Replace(text, " ").Trim(' ', '-', '_');

        return Services.MusicAnalyzer.SafeName(text);
    }

    [GeneratedRegex(@"\{([^{}]+)\}")]
    private static partial Regex Token();

    [GeneratedRegex(@"\s*(\(\s*\)|\[\s*\])")]
    private static partial Regex EmptyBrackets();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();
}
