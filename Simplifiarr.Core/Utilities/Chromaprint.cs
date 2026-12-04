using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Simplifiarr.Core.Utilities;

/// <summary>
/// Audio fingerprints the way AcoustID wants them (Chromaprint, compressed,
/// base64), made by ffmpeg itself: many ffmpeg builds have Chromaprint
/// built in. No other tool is used.
/// </summary>
public static partial class Chromaprint
{
    /// <summary>The most of a track that's listened to: what AcoustID's own tool takes.</summary>
    public const int Seconds = 120;

    private static readonly object Sync = new();
    private static readonly Dictionary<string, bool> Can = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether this ffmpeg can make fingerprints (asked once).</summary>
    public static bool Supported(string ffmpeg)
    {
        lock (Sync)
        {
            if (Can.TryGetValue(ffmpeg, out var known))
            {
                return known;
            }
        }

        var (output, _, _) = Run(ffmpeg, ["-hide_banner", "-muxers"], TimeSpan.FromSeconds(20));
        var can = output is not null && MuxerLine().IsMatch(output);

        lock (Sync)
        {
            Can[ffmpeg] = can;
        }

        return can;
    }

    /// <summary>A track's fingerprint and its whole length in seconds; null when ffmpeg couldn't make one.</summary>
    public static (string Fingerprint, int Seconds)? Fingerprint(string ffmpeg, string path)
    {
        var (output, errors, exit) = Run(ffmpeg, ["-hide_banner", "-nostdin", "-i", path, "-t", Seconds.ToString(CultureInfo.InvariantCulture), "-vn", "-f", "chromaprint", "-fp_format", "base64", "-"], TimeSpan.FromMinutes(2));
        var fingerprint = output?.Trim();

        if (exit != 0 || string.IsNullOrEmpty(fingerprint) || Length(errors) is not { } seconds)
        {
            return null;
        }

        return (fingerprint, seconds);
    }

    /// <summary>The input's length from ffmpeg's "Duration: 00:04:44.40", rounded to whole seconds.</summary>
    public static int? Length(string? ffmpegOutput) =>
        ffmpegOutput is not null && DurationLine().Match(ffmpegOutput) is { Success: true } found
            ? (int)Math.Round(int.Parse(found.Groups[1].Value, CultureInfo.InvariantCulture) * 3600 +
                              int.Parse(found.Groups[2].Value, CultureInfo.InvariantCulture) * 60 +
                              double.Parse(found.Groups[3].Value, CultureInfo.InvariantCulture))
            : null;

    private static (string? Output, string? Errors, int Exit) Run(string ffmpeg, IReadOnlyList<string> arguments, TimeSpan most)
    {
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = ffmpeg,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start);

            if (process is null)
            {
                return (null, null, -1);
            }

            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(most))
            {
                process.Kill(entireProcessTree: true);

                return (null, null, -1);
            }

            return (output.Result, errors.Result, process.ExitCode);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (null, null, -1);
        }
    }

    [GeneratedRegex(@"^\s*E\S*\s+chromaprint\b", RegexOptions.Multiline)]
    private static partial Regex MuxerLine();

    [GeneratedRegex(@"Duration:\s*(\d+):(\d\d):(\d\d(?:\.\d+)?)")]
    private static partial Regex DurationLine();
}
