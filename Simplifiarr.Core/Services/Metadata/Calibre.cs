using System.Diagnostics;
using System.Text.Json;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>One book as Calibre's library lists it.</summary>
public sealed record CalibreBook(
    int Id,
    string Title,
    IReadOnlyList<string> Authors,
    string? Comments,
    IReadOnlyList<string> Tags,
    IReadOnlyDictionary<string, string> Identifiers,
    string? Publisher,
    string? PubDate,
    string? Series,
    double? SeriesIndex,
    string? CoverPath,
    IReadOnlyList<string> Formats);

/// <summary>
/// A Calibre library, through Calibre's own calibredb: its database is
/// the book's real record, and metadata.opf beside each book (what
/// Jellyfin reads) is Calibre's copy of it, so changes go through Calibre.
/// </summary>
public interface ICalibre
{
    /// <summary>calibredb, or null when Calibre isn't installed.</summary>
    string? Program { get; }

    /// <summary>Calibre (or its content server) is running: it keeps its own copy of the library and would overwrite changes made meanwhile.</summary>
    bool IsOpen { get; }

    /// <summary>The library's books (just one with <paramref name="id"/>), or null when calibredb couldn't be asked.</summary>
    Task<IReadOnlyList<CalibreBook>?> ListAsync(string library, int? id = null, CancellationToken cancellationToken = default);

    /// <summary>Sets fields ("tags:A,B") on one book. Null when done; otherwise why not.</summary>
    Task<string?> SetAsync(string library, int id, IReadOnlyList<string> fields, CancellationToken cancellationToken = default);

    /// <summary>Rewrites the books' metadata.opf from the library. Null when done; otherwise why not.</summary>
    Task<string?> WriteOpfAsync(string library, IReadOnlyList<int> ids, CancellationToken cancellationToken = default);

    /// <summary>Takes a book out of the library (into Calibre's own trash). Null when done; otherwise why not.</summary>
    Task<string?> RemoveAsync(string library, int id, CancellationToken cancellationToken = default);

    /// <summary>Adds one book from its files (each a format of it), with this title and these authors: its new id, or why not.</summary>
    Task<(int? Id, string? Problem)> AddAsync(string library, IReadOnlyList<string> files, string title, IReadOnlyList<string> authors, CancellationToken cancellationToken = default);
}

public sealed class Calibre : ICalibre
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    // One calibredb at a time: two writing to one library at once is what Calibre warns against.
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    private readonly Lazy<string?> _program = new(Find);

    public string? Program => _program.Value;

    public bool IsOpen =>
        new[] { "calibre", "calibre-server" }.Any(name =>
        {
            try
            {
                var running = System.Diagnostics.Process.GetProcessesByName(name);

                foreach (var process in running)
                {
                    process.Dispose();
                }

                return running.Length > 0;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        });

    /// <summary>A folder that is a Calibre library: it has Calibre's database.</summary>
    public static bool IsLibrary(string folder) => File.Exists(Path.Combine(folder, "metadata.db"));

    public async Task<IReadOnlyList<CalibreBook>?> ListAsync(string library, int? id = null, CancellationToken cancellationToken = default)
    {
        string[] arguments =
        [
            "--with-library", library, "list", "--for-machine", "--limit", "100000",
            "--fields", "title,authors,comments,tags,identifiers,publisher,pubdate,series,series_index,cover,formats",
            .. id is { } one ? new[] { "--search", $"id:{one}" } : []
        ];

        var (code, output, error) = await RunAsync(arguments, cancellationToken);

        if (code != 0)
        {
            AppLog.Warn($"calibredb couldn't list {library}: {LastLine(error)}");

            return null;
        }

        try
        {
            return ParseList(output);
        }
        catch (JsonException exception)
        {
            AppLog.Warn($"calibredb's list of {library} couldn't be read: {exception.Message}");

            return null;
        }
    }

    public async Task<string?> SetAsync(string library, int id, IReadOnlyList<string> fields, CancellationToken cancellationToken = default)
    {
        var arguments = new List<string> { "--with-library", library, "set_metadata" };

        foreach (var field in fields)
        {
            arguments.Add("--field");
            arguments.Add(field);
        }

        arguments.Add(id.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var (code, _, error) = await RunAsync(arguments, cancellationToken);

        return code == 0 ? null : $"Calibre didn't take it: {LastLine(error)}";
    }

    public async Task<string?> WriteOpfAsync(string library, IReadOnlyList<int> ids, CancellationToken cancellationToken = default)
    {
        var (code, _, error) =
            await RunAsync(["--with-library", library, "backup_metadata", .. ids.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture))], cancellationToken);

        return code == 0 ? null : $"Calibre didn't rewrite metadata.opf: {LastLine(error)}";
    }

    public async Task<string?> RemoveAsync(string library, int id, CancellationToken cancellationToken = default)
    {
        var (code, _, error) = await RunAsync(["--with-library", library, "remove", id.ToString(System.Globalization.CultureInfo.InvariantCulture)], cancellationToken);

        return code == 0 ? null : $"Calibre didn't remove it: {LastLine(error)}";
    }

    public async Task<(int? Id, string? Problem)> AddAsync(string library, IReadOnlyList<string> files, string title, IReadOnlyList<string> authors, CancellationToken cancellationToken = default)
    {
        if (files.Count == 0)
        {
            return (null, "There's no file to add.");
        }

        List<string> arguments = ["--with-library", library, "add", "--duplicates", "--title", title];

        if (authors.Count > 0)
        {
            arguments.AddRange(["--authors", string.Join(" & ", authors)]);
        }

        arguments.Add(files[0]);

        var (code, output, error) = await RunAsync(arguments, cancellationToken);

        if (code != 0 || AddedId(output) is not { } id)
        {
            return (null, $"Calibre didn't add it: {LastLine(code != 0 ? error : output)}");
        }

        foreach (var file in files.Skip(1))
        {
            var (formatCode, _, formatError) =
                await RunAsync(["--with-library", library, "add_format", id.ToString(System.Globalization.CultureInfo.InvariantCulture), file], cancellationToken);

            if (formatCode != 0)
            {
                return (id, $"Calibre didn't take {Path.GetFileName(file)}: {LastLine(formatError)}");
            }
        }

        return (id, null);
    }

    /// <summary>The id in calibredb add's "Added book ids: 345".</summary>
    public static int? AddedId(string output) =>
        System.Text.RegularExpressions.Regex.Match(output, @"Added book ids?:\s*(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } match
            ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)
            : null;

    /// <summary>calibredb's "list --for-machine" answer: JSON, sometimes with a plugin's chatter around it.</summary>
    public static List<CalibreBook> ParseList(string output)
    {
        var start = output.IndexOf('[');
        var end = output.LastIndexOf(']');

        if (start < 0 || end < start)
        {
            return [];
        }

        using var json = JsonDocument.Parse(output[start..(end + 1)]);

        static string? Text(JsonElement book, string name) =>
            book.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

        static List<string> List(JsonElement book, string name) =>
            book.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
                ? value.EnumerateArray().Where(entry => entry.ValueKind == JsonValueKind.String).Select(entry => entry.GetString()!).Where(text => text.Length > 0).ToList()
                : [];

        return json.RootElement.EnumerateArray()
            .Where(book => book.TryGetProperty("id", out var number) && number.ValueKind == JsonValueKind.Number)
            .Select(book => new CalibreBook(
                book.GetProperty("id").GetInt32(),
                Text(book, "title") ?? string.Empty,
                Authors(Text(book, "authors")),
                Text(book, "comments"),
                List(book, "tags"),
                book.TryGetProperty("identifiers", out var ids) && ids.ValueKind == JsonValueKind.Object
                    ? ids.EnumerateObject().Where(id => id.Value.ValueKind == JsonValueKind.String).ToDictionary(id => id.Name, id => id.Value.GetString()!, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(),
                Text(book, "publisher"),
                Text(book, "pubdate"),
                Text(book, "series"),
                book.TryGetProperty("series_index", out var index) && index.ValueKind == JsonValueKind.Number ? index.GetDouble() : null,
                Text(book, "cover"),
                List(book, "formats")))
            .ToList();
    }

    /// <summary>Calibre's authors, "A & B": "Unknown" is how it says there are none.</summary>
    public static List<string> Authors(string? text) =>
        (text ?? string.Empty).Split(" & ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(author => !author.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
            .ToList();

    private async Task<(int Code, string Output, string Error)> RunAsync(IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        if (Program is not { } program)
        {
            return (-1, string.Empty, "Calibre isn't installed (calibredb wasn't found).");
        }

        var start = new ProcessStartInfo
        {
            FileName = program,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        await OneAtATime.WaitAsync(cancellationToken);

        try
        {
            using var process = System.Diagnostics.Process.Start(start);

            if (process is null)
            {
                return (-1, string.Empty, "calibredb didn't start.");
            }

            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);

            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);

                throw;
            }

            return (process.ExitCode, await output, await error);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException)
        {
            return (-1, string.Empty, exception.Message);
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    // Its errors end with the line that says what went wrong; plugins' warnings come before.
    private static string LastLine(string error) =>
        error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(line => !line.Contains("SyntaxWarning", StringComparison.Ordinal) && !line.StartsWith("Integration status", StringComparison.Ordinal))
        ?? "no reason given";

    private static string? Find()
    {
        var names = OperatingSystem.IsWindows() ? new[] { "calibredb.exe" } : ["calibredb"];
        var folders =
            new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            }
            .Where(folder => folder.Length > 0)
            .SelectMany(folder => new[] { Path.Combine(folder, "Calibre2"), Path.Combine(folder, "Calibre") })
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            .Concat(OperatingSystem.IsWindows() ? [] : ["/usr/bin", "/opt/calibre", "/Applications/calibre.app/Contents/MacOS"]);

        return folders
            .SelectMany(folder => names.Select(name => Path.Combine(folder, name)))
            .FirstOrDefault(File.Exists);
    }
}
