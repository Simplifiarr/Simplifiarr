using System.Text.Json;

namespace Simplifiarr.Core.Utilities;

/// <summary>
/// The single way Simplifiarr reads and writes its JSON files. Writes go
/// to a temporary file first and are then swapped in, so a crash or power
/// cut mid-write can never leave a half-written file behind. Failures are
/// logged rather than thrown: a cache that can't be read is treated as
/// empty, and a cache that can't be saved is rebuilt by the next scan.
/// </summary>
public static class JsonFileStore
{
    private static readonly JsonSerializerOptions Compact = new();

    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true
    };

    // While a save swaps the new file in, Windows holds the old one for a
    // moment and a read then fails with "being used by another process".
    // That passes in milliseconds, so a read tries a few times first.
    private const int ReadTries = 6;
    private static readonly TimeSpan ReadPause = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Returns null when the file is missing, empty or unreadable. Use
    /// <see cref="TryLoad{T}"/> when "missing" and "couldn't be read" must
    /// be told apart - before saving over the file, say.
    /// </summary>
    public static T? Load<T>(string path)
        where T : class =>
        TryLoad<T>(path, out var value) ? value : null;

    /// <summary>
    /// False when the file is there but couldn't be read or understood.
    /// True otherwise, with <paramref name="value"/> null when the file is
    /// missing or empty.
    /// </summary>
    public static bool TryLoad<T>(string path, out T? value)
        where T : class
    {
        value = null;

        if (!File.Exists(path))
        {
            return true;
        }

        var text = ReadText(path);

        if (text is null)
        {
            return false;
        }

        if (text.Length == 0)
        {
            return true;
        }

        try
        {
            value = JsonSerializer.Deserialize<T>(text, Compact);

            return true;
        }
        catch (JsonException exception)
        {
            AppLog.Error($"Could not read '{path}'.", exception);

            return false;
        }
    }

    /// <summary>
    /// The file's text: empty when it is missing, null when it is there but
    /// couldn't be read (after a few tries).
    /// </summary>
    public static string? ReadText(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return string.Empty;
                }

                // Sharing everything means a save can swap the file in even
                // while it's being read; this read keeps the old one.
                using var stream =
                    new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);

                using var reader = new StreamReader(stream);

                return reader.ReadToEnd();
            }
            catch (IOException exception) when (attempt < ReadTries && exception is not FileNotFoundException and not DirectoryNotFoundException)
            {
                Thread.Sleep(ReadPause);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Error($"Could not read '{path}'.", exception);

                return null;
            }
        }
    }

    /// <summary>
    /// Returns false (after logging) when the file could not be written.
    /// Use <paramref name="indented"/> for files people open by hand.
    /// </summary>
    public static bool Save<T>(
        string path,
        T value,
        bool indented = false) =>
        Write(path, stream => JsonSerializer.Serialize(stream, value, indented ? Indented : Compact));

    /// <summary>
    /// JSON already turned into bytes, written the same safe way as
    /// <see cref="Save{T}"/>.
    /// </summary>
    public static bool SaveBytes(
        string path,
        byte[] json) =>
        Write(path, stream => stream.Write(json));

    /// <summary>
    /// Serialized the way <see cref="Save{T}"/> writes it (not indented).
    /// </summary>
    public static byte[] ToBytes<T>(T value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, Compact);

    private static bool Write(
        string path,
        Action<Stream> write)
    {
        var temporaryPath = path + ".tmp";

        try
        {
            var directory = Path.GetDirectoryName(path);

            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using (var stream =
                   new FileStream(
                       temporaryPath,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None))
            {
                write(stream);
            }

            MoveIntoPlace(temporaryPath, path);

            return true;
        }
        catch (Exception exception)
        {
            AppLog.Error($"Could not save '{path}'.", exception);

            try
            {
                File.Delete(temporaryPath);
            }
            catch
            {
                // Nothing more to do - the original file is still intact.
            }

            return false;
        }
    }

    // A reader that opened the file without sharing (a virus scanner, a
    // backup) blocks the swap for a moment too.
    private static void MoveIntoPlace(string temporaryPath, string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temporaryPath, path, overwrite: true);

                return;
            }
            catch (Exception exception) when (attempt < ReadTries && exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(ReadPause);
            }
        }
    }
}
