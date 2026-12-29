using System.Diagnostics;
using System.Globalization;

namespace Simplifiarr.Core.Utilities;

/// <summary>How long a video is, from ffprobe.</summary>
public static class VideoLength
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <summary>Null when ffprobe isn't there or can't tell.</summary>
    public static async Task<TimeSpan?> ReadAsync(string path)
    {
        if (FfprobeLocator.Find() is not { } ffprobe || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var start = new ProcessStartInfo(ffprobe) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };

            foreach (var argument in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", path })
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(Patience);

            try
            {
                var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);

                await process.WaitForExitAsync(timeout.Token);

                return double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
                    ? TimeSpan.FromSeconds(seconds)
                    : null;
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);

                return null;
            }
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            AppLog.Warn($"Couldn't read how long '{path}' is.", exception);

            return null;
        }
    }
}
