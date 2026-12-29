namespace Simplifiarr.Core.Models;

/// <summary>One file of a lost title: the finished download it is, and where it goes in the title's folder.</summary>
public sealed record LostFile(string DownloadPath, string RelativePath, long SizeBytes);

/// <summary>
/// A movie or show Radarr or Sonarr says has files, whose folder is gone or
/// empty, and what can be done about it.
/// </summary>
public sealed record LostTitle
{
    public string Kind { get; init; } = string.Empty;

    public string Source { get; init; } = string.Empty;

    public int ItemId { get; init; }

    public string Title { get; init; } = string.Empty;

    public int? Year { get; init; }

    /// <summary>The folder the app has for it, which is gone or empty.</summary>
    public string OldFolder { get; init; } = string.Empty;

    /// <summary>The library folder that was in.</summary>
    public string OldLibrary { get; init; } = string.Empty;

    public bool FolderIsEmpty { get; init; }

    /// <summary>How many files the app says it has.</summary>
    public int FilesOnRecord { get; init; }

    /// <summary>The finished download of each file that has exactly one.</summary>
    public IReadOnlyList<LostFile> Files { get; init; } = [];

    public string? NewLibrary { get; init; }

    public string? NewFolder { get; init; }

    /// <summary>Why it can't be fixed; null when it can.</summary>
    public string? Reason { get; init; }

    /// <summary>Why it is only fixed when you press Fix; null when it is certain enough to be fixed by itself.</summary>
    public string? OnlyByHand { get; init; }

    public bool CanFix => Reason is null && NewFolder is not null && Files.Count > 0;

    public bool CanFixByItself => CanFix && OnlyByHand is null;
}

/// <summary>
/// A folder one of Jellyfin's libraries reads that is empty or gone.
/// Jellyfin skips it until something is in it, so whatever it listed there
/// stays listed and doesn't play.
/// </summary>
/// <param name="Waiting">Why it has to stay as it is for now; null when it can be finished.</param>
public sealed record EmptiedLibrary(string Path, string? Waiting)
{
    /// <summary>The Jellyfin library that reads it.</summary>
    public string Library { get; init; } = string.Empty;

    /// <summary>Not there at all, rather than empty.</summary>
    public bool Missing { get; init; }

    /// <summary>None of its library's folders is there.</summary>
    public bool WholeLibrary { get; init; }

    /// <summary>What Jellyfin still lists in it.</summary>
    public IReadOnlyList<string> Listed { get; init; } = [];

    /// <summary>The movies and shows among those that Jellyfin has nowhere else.</summary>
    public IReadOnlyList<string> OnlyHere { get; init; } = [];

    /// <summary>What to know before finishing it.</summary>
    public string? Note { get; init; }

    /// <summary>A repair emptied it and nothing points there, so it needs no asking.</summary>
    public bool ByItself { get; init; }

    public string Describe()
    {
        static string Few(IReadOnlyList<string> names) =>
            string.Join(", ", names.Take(5)) + (names.Count > 5 ? $" and {names.Count - 5} more" : string.Empty);

        return
            $"{Path} {(Missing ? "isn't there" : "is empty")}" +
            (Listed.Count > 0 ? $", but Jellyfin still lists {Listed.Count:N0} title(s) in it: {Few(Listed)}." : ".") +
            (OnlyHere.Count > 0 ? $" Jellyfin has no other copy of {Few(OnlyHere)}." : string.Empty) +
            (Note is null ? string.Empty : $" {Note}") +
            (Waiting is null ? string.Empty : $" {Waiting}");
    }
}

public sealed class LostTitlesResult
{
    public DateTime CheckedUtc { get; set; } = DateTime.UtcNow;

    public List<LostTitle> Titles { get; set; } = [];

    /// <summary>Drives that are off, with how many titles on them weren't checked.</summary>
    public List<string> DrivesOff { get; set; } = [];

    public List<EmptiedLibrary> Emptied { get; set; } = [];

    /// <summary>What couldn't be asked, in words.</summary>
    public List<string> Problems { get; set; } = [];
}

/// <summary>What a repair did, kept in History so it can be undone.</summary>
public sealed record LostTitleRepair(
    string Kind,
    int ItemId,
    string Source,
    string Title,
    string OldFolder,
    string OldLibrary,
    string NewFolder,
    string NewLibrary,
    IReadOnlyList<LostFile> Files);

public sealed record LostTitleOutcome(string Title, bool Succeeded, string Message);
