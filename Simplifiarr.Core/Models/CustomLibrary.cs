using System.Text.Json.Serialization;

namespace Simplifiarr.Core.Models;

/// <summary>What a custom library holds, and so how every tool treats it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CustomLibraryKind>))]
public enum CustomLibraryKind
{
    /// <summary>Films, named and foldered like the Movies library ("Holiday").</summary>
    Movies,

    /// <summary>Shows, like the TV library ("Holiday TV").</summary>
    Tv,

    /// <summary>
    /// Videos that aren't films or episodes (music videos, YouTube): linked
    /// in as they are, keeping the folder they came in.
    /// </summary>
    Videos
}

/// <summary>
/// A library of your own, like "Holiday" or "Music videos": defined once,
/// then given a library folder (and a downloads folder) on each drive.
/// </summary>
public sealed class CustomLibrary
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = string.Empty;

    public CustomLibraryKind Kind { get; set; } = CustomLibraryKind.Movies;
}

/// <summary>One drive's folders for a custom library.</summary>
public sealed class CustomLibraryFolders
{
    public string LibraryPath { get; set; } = string.Empty;

    /// <summary>What lands here is linked into this library and nowhere else.</summary>
    public string DownloadPath { get; set; } = string.Empty;
}
