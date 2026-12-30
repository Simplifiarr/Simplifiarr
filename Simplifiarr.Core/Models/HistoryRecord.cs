using System.Text.Json.Serialization;

namespace Simplifiarr.Core.Models;

public class HistoryRecord
{
    public Guid Id { get; set; } =
        Guid.NewGuid();

    public DateTime TimestampUtc { get; set; } =
        DateTime.UtcNow;

    public HistoryActionType ActionType { get; set; }

    public string FileName { get; set; } =
        string.Empty;

    public string LibraryPath { get; set; } =
        string.Empty;

    public string DownloadPath { get; set; } =
        string.Empty;

    public string QuarantinePath { get; set; } =
        string.Empty;

    public long SizeBytes { get; set; }

    public bool Success { get; set; }

    public string Message { get; set; } =
        string.Empty;

    /// <summary>For a lost title that was fixed: all an undo needs.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LostTitleRepair? LostTitle { get; set; }

    /// <summary>For a double episode that was fixed: all an undo needs.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DoubleEpisodeFix? DoubleEpisode { get; set; }

    /// <summary>For episode copies that were put together: all an undo needs.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EpisodeVersionsMoved? EpisodeVersions { get; set; }

    /// <summary>For an undo: the record it undid.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? UndoOf { get; set; }
}
