using System.Text;
using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>
/// Everything Simplifiarr has done. Kept as one line per record
/// (history.jsonl beside the History file in Settings), so recording an
/// action adds a line rather than rewriting every record before it, and a
/// read can never see a half-replaced file. The records are kept in memory
/// once read.
///
/// The older history.json (one big list) is read once, copied into the
/// new file and then left exactly as it was, so a downgrade still finds it.
/// </summary>
public class HistoryService : IHistoryService
{
    private static readonly JsonSerializerOptions LineOptions = new();

    private readonly ISettingsService _settingsService;

    // One change at a time; reads take a copy of the list under it.
    private readonly SemaphoreSlim _lock = new(1, 1);

    private string? _loadedPath;
    private List<HistoryRecord> _records = [];

    public HistoryService(
        ISettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    public async Task<IReadOnlyList<HistoryRecord>> GetHistoryAsync()
    {
        var path = await GetJournalPathAsync();

        await _lock.WaitAsync();

        try
        {
            EnsureLoaded(path);

            return _records.ToArray();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task AddRecordAsync(
        HistoryRecord record)
    {
        var path = await GetJournalPathAsync();

        await _lock.WaitAsync();

        try
        {
            EnsureLoaded(path);

            if (Append(path, [record]))
            {
                _records.Add(record);
            }

            // Everything Simplifiarr changes on disk also goes in the log, so
            // a log someone sends in tells the whole story.
            var line = $"{record.ActionType}: {record.Message}";

            if (record.Success)
            {
                AppLog.Info(line);
            }
            else
            {
                AppLog.Warn(line);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task ClearHistoryAsync()
    {
        var path = await GetJournalPathAsync();

        await _lock.WaitAsync();

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, string.Empty);

            _records = [];
            _loadedPath = path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Error($"Could not clear '{path}'.", exception);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Where the records are kept for the History file named in Settings.
    /// </summary>
    public static string JournalPathFor(string historyFile) =>
        historyFile.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            ? historyFile
            : Path.ChangeExtension(historyFile, ".jsonl");

    private async Task<string> GetJournalPathAsync()
    {
        var settings =
            await _settingsService.GetSettingsAsync();

        return JournalPathFor(
            string.IsNullOrWhiteSpace(settings.HistoryPath)
                ? AppPaths.DefaultHistoryFile
                : settings.HistoryPath);
    }

    // Called with the lock held.
    private void EnsureLoaded(string path)
    {
        if (string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!File.Exists(path))
        {
            _records = [];

            // First run with this file: bring the old list across.
            var legacy = Path.ChangeExtension(path, ".json");

            if (!string.Equals(legacy, path, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(legacy))
            {
                if (!JsonFileStore.TryLoad<List<HistoryRecord>>(legacy, out var old))
                {
                    // Not now; try again next time rather than start an
                    // empty history beside the real one.
                    throw new IOException($"Could not read the history in '{legacy}'.");
                }

                if (old is { Count: > 0 } && !Append(path, old))
                {
                    throw new IOException($"Could not copy the history into '{path}'.");
                }

                _records = old ?? [];

                AppLog.Info($"History moved to '{path}' ({_records.Count:N0} records). '{legacy}' is left as it was.");
            }

            _loadedPath = path;

            return;
        }

        _records = ReadLines(path);
        _loadedPath = path;
    }

    private static List<HistoryRecord> ReadLines(string path)
    {
        var text = JsonFileStore.ReadText(path)
                   ?? throw new IOException($"Could not read the history in '{path}'.");

        var records = new List<HistoryRecord>();
        var bad = 0;

        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();

            if (trimmed.Length == 0)
            {
                continue;
            }

            try
            {
                if (JsonSerializer.Deserialize<HistoryRecord>(trimmed, LineOptions) is { } record)
                {
                    records.Add(record);
                }
            }
            catch (JsonException)
            {
                // A line cut short by a crash or power cut mid-write.
                bad++;
            }
        }

        if (bad > 0)
        {
            AppLog.Warn($"{bad} line(s) of '{path}' couldn't be read and were skipped.");
        }

        return records;
    }

    private static bool Append(string path, IEnumerable<HistoryRecord> records)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            var text = new StringBuilder();

            foreach (var record in records)
            {
                text.Append(JsonSerializer.Serialize(record, LineOptions)).Append('\n');
            }

            using var stream =
                new FileStream(
                    path,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.Read);

            // A last line cut short by a crash has no line end; start on a
            // new line so this record isn't joined onto it.
            if (stream.Length > 0)
            {
                stream.Seek(-1, SeekOrigin.End);

                if (stream.ReadByte() != '\n')
                {
                    text.Insert(0, '\n');
                }
            }

            stream.Seek(0, SeekOrigin.End);

            var bytes = Encoding.UTF8.GetBytes(text.ToString());

            stream.Write(bytes);
            stream.Flush(flushToDisk: true);

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Error($"Could not add to '{path}'.", exception);

            return false;
        }
    }
}
