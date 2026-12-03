using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

/// <summary>Starts the downloaded installer. Windows-service specific, so it lives in the web app.</summary>
public interface IUpdateLauncher
{
    InstallInfo Describe();

    /// <summary>
    /// Runs the installer on its own. It stops this service, replaces the
    /// files and starts it again, so this process ends soon after.
    /// </summary>
    void Launch(string setupPath, string logPath);
}

public interface IUpdateService
{
    event Action? Changed;

    string CurrentVersion { get; }

    UpdateState State { get; }

    InstallInfo Install { get; }

    /// <summary>A newer release than this one, if the last check found one.</summary>
    ReleaseInfo? Available { get; }

    bool IsChecking { get; }

    /// <summary>"Downloading 40%..." while an update is under way; otherwise null.</summary>
    string? Progress { get; }

    /// <summary>Said once after a restart: "Updated to 1.2.0" or why it didn't.</summary>
    string? LastResult { get; }

    void SavePreferences(bool checkAutomatically, bool installAutomatically, string installTime);

    /// <summary>Switches between published releases and nightly builds, then checks again.</summary>
    Task SetChannelAsync(string channel);

    /// <summary>The running version is a nightly build.</summary>
    bool OnNightly { get; }

    Task CheckAsync();

    /// <summary>Downloads, checks and starts the installer. Returns a problem, or null once it has started.</summary>
    Task<string?> InstallAsync();
}

public class UpdateService : IUpdateService
{
    public const string Repository = "Simplifiarr/Simplifiarr";

    private static readonly string StateFile = AppPaths.DataFile("updates.json");

    private readonly HttpClient _http;
    private readonly IUpdateLauncher _launcher;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private readonly object _saveLock = new();

    public UpdateService(HttpClient http, IUpdateLauncher launcher)
    {
        _launcher = launcher;

        CurrentVersion = VersionOf(Assembly.GetEntryAssembly());

        _http = http;
        _http.Timeout = TimeSpan.FromMinutes(10);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"Simplifiarr/{CurrentVersion}");
        State = JsonFileStore.Load<UpdateState>(StateFile) ?? new UpdateState();
        Install = launcher.Describe();
        LastResult = ResultOfLastInstall();
    }

    public event Action? Changed;

    public string CurrentVersion { get; }

    public UpdateState State { get; }

    public InstallInfo Install { get; }

    /// <summary>
    /// What can be installed: a newer version, or, for a nightly build
    /// whose channel is back on Stable, the newest release even though
    /// it's older.
    /// </summary>
    public ReleaseInfo? Available =>
        State.Latest is { } latest && Offers(latest.Version, CurrentVersion, State.Channel) ? latest : null;

    /// <summary>Whether <paramref name="latest"/> is offered to <paramref name="current"/> on this channel.</summary>
    public static bool Offers(string latest, string current, string channel) =>
        IsNewer(latest, current) ||
        channel == UpdateChannels.Stable && IsPreRelease(current) && !IsPreRelease(latest) && NormalizeVersion(latest) != NormalizeVersion(current);

    public bool OnNightly => IsPreRelease(CurrentVersion);

    public bool IsChecking { get; private set; }

    public string? Progress { get; private set; }

    public string? LastResult { get; }

    public void SavePreferences(bool checkAutomatically, bool installAutomatically, string installTime)
    {
        State.CheckAutomatically = checkAutomatically;
        State.InstallAutomatically = installAutomatically;
        State.InstallTime = TimeOnly.TryParse(installTime, out var time) ? time.ToString("HH:mm") : State.InstallTime;
        Save();
    }

    public async Task SetChannelAsync(string channel)
    {
        State.Channel = channel == UpdateChannels.Nightly ? UpdateChannels.Nightly : UpdateChannels.Stable;
        State.Latest = null;
        Save();
        Changed?.Invoke();

        await CheckAsync();
    }

    public async Task CheckAsync()
    {
        if (!await _busy.WaitAsync(0))
        {
            return;
        }

        IsChecking = true;
        Changed?.Invoke();

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");

            using var response = await _http.SendAsync(request);

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // No release published yet.
                State.Latest = null;
                State.LastError = null;
            }
            else
            {
                response.EnsureSuccessStatusCode();

                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                State.Latest = ParseRelease(json.RootElement);
                State.LastError = null;

                // The nightly build, for its list of changes on any channel; a
                // failure here only leaves the last one read.
                try
                {
                    State.Nightly = await NightlyAsync();
                }
                catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException)
                {
                    AppLog.Warn("Reading the nightly build from GitHub failed.", exception);
                }

                // Nightly: the newest build when it's newer than the newest release.
                if (State.Channel == UpdateChannels.Nightly && State.Nightly is { } nightly &&
                    (State.Latest is not { } stable || IsNewer(nightly.Version, stable.Version)))
                {
                    State.Latest = nightly;
                }

                await LoadHistoryAsync();
            }
        }
        catch (Exception exception)
        {
            State.LastError = $"Couldn't reach GitHub: {exception.Message}";
            AppLog.Warn("Checking for updates failed.", exception);
        }
        finally
        {
            State.LastCheckedUtc = DateTime.UtcNow;
            Save();

            IsChecking = false;
            _busy.Release();
            Changed?.Invoke();
        }
    }

    public async Task<string?> InstallAsync()
    {
        if (!Install.CanUpdateItself)
        {
            return Install.WhyNot;
        }

        if (Available is not { } release)
        {
            return "There's no newer version to install.";
        }

        if (release.SetupUrl is null || release.SetupName is null || release.ChecksumsUrl is null)
        {
            return "This release has no installer attached, so it can't be installed from here.";
        }

        if (!await _busy.WaitAsync(0))
        {
            return "An update check or install is already running.";
        }

        var (problem, replaced) = await DownloadAndLaunchAsync(release);

        // A nightly is replaced by the next one, and its installer goes with
        // it: what's newest now is looked up, ready to install.
        if (replaced)
        {
            await CheckAsync();

            return Available is { } newer && newer.Version != release.Version
                ? $"{release.Version} was replaced by {newer.Version} on GitHub. Update again to install {newer.Version}."
                : problem;
        }

        return problem;
    }

    /// <summary>
    /// Holds the busy lock (the caller took it). Whatever happens, the
    /// "Downloading..." note is cleared unless the installer was started.
    /// </summary>
    private async Task<(string? Problem, bool Replaced)> DownloadAndLaunchAsync(ReleaseInfo release)
    {
        var started = false;

        try
        {
            var folder = Path.Combine(AppPaths.DataRoot, "Updates");
            Directory.CreateDirectory(folder);

            foreach (var old in Directory.EnumerateFiles(folder, "*.exe"))
            {
                File.Delete(old);
            }

            var setupPath = Path.Combine(folder, release.SetupName!);

            SetProgress("Downloading...");

            var sums = await _http.GetStringAsync(release.ChecksumsUrl);

            if (ChecksumFor(sums, release.SetupName!) is not { } expected)
            {
                AppLog.Warn($"Update {release.Version}: its installer isn't in the checksum list (replaced by a newer build?).");

                return ("The release's checksum list doesn't include the installer, so it wasn't trusted.", IsPreRelease(release.Version));
            }

            await DownloadAsync(_http, release.SetupUrl!, setupPath, release.SetupBytes);

            SetProgress("Checking the download...");

            string actual;

            await using (var file = File.OpenRead(setupPath))
            {
                actual = Convert.ToHexString(await SHA256.HashDataAsync(file));
            }

            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(setupPath);
                return ("The download didn't match the release's checksum, so it was thrown away. Try again later.", false);
            }

            State.InstallingVersion = release.Version;
            State.InstallFromVersion = CurrentVersion;
            State.InstallStartedUtc = DateTime.UtcNow;
            Save();

            SetProgress($"Installing {release.Version}. Simplifiarr will restart; this page reconnects by itself in a minute or two.");
            AppLog.Info($"Installing update {release.Version} (from {CurrentVersion}).");

            _launcher.Launch(setupPath, Path.Combine(AppPaths.LogsDirectory, "update-setup.log"));
            started = true;

            return (null, false);
        }
        catch (HttpRequestException exception) when (exception.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            AppLog.Warn($"Update {release.Version}: its installer is no longer on GitHub.", exception);

            return ("Its installer is no longer on GitHub.", IsPreRelease(release.Version));
        }
        catch (Exception exception)
        {
            AppLog.Warn("Installing the update failed.", exception);
            return ($"The update couldn't be installed: {exception.Message}", false);
        }
        finally
        {
            if (!started)
            {
                SetProgress(null);
            }

            _busy.Release();
        }
    }

    /// <summary>A download that stops sending for this long is given up on.</summary>
    public static readonly TimeSpan DownloadStall = TimeSpan.FromSeconds(60);

    private async Task DownloadAsync(HttpClient client, string url, string path, long expectedBytes)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength ?? expectedBytes;

        await using var source = await response.Content.ReadAsStreamAsync();
        await using var target = File.Create(path);

        var buffer = new byte[81920];
        long done = 0;
        var lastPercent = -1;
        int read;

        while (true)
        {
            // HttpClient's timeout stops once the headers are in; a stream that
            // goes quiet (a dropped VPN, a sleeping network) would wait forever.
            using (var stall = new CancellationTokenSource(DownloadStall))
            {
                try
                {
                    read = await source.ReadAsync(buffer, stall.Token);
                }
                catch (OperationCanceledException) when (stall.IsCancellationRequested)
                {
                    throw new TimeoutException($"The download stopped for {DownloadStall.TotalSeconds:0} seconds.");
                }
            }

            if (read == 0)
            {
                break;
            }

            await target.WriteAsync(buffer.AsMemory(0, read));
            done += read;

            var percent = total > 0 ? (int)(done * 100 / total) : 0;

            if (percent != lastPercent)
            {
                lastPercent = percent;
                SetProgress($"Downloading {percent}%...");
            }
        }
    }

    /// <summary>The nightly build, or null when there isn't one (or it has no version in its name).</summary>
    private async Task<ReleaseInfo?> NightlyAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/tags/{NightlyTag}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");

        using var response = await _http.SendAsync(request);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var nightly = ParseRelease(json.RootElement);

        return IsPreRelease(nightly.Version) ? nightly : null;
    }

    /// <summary>The tag the nightly build is published under, replaced with each build.</summary>
    public const string NightlyTag = "nightly";

    /// <summary>The notes of recent releases, for the update log. A failure here only leaves the old log.</summary>
    private async Task LoadHistoryAsync()
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases?per_page={HistoryCount}");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");

            using var response = await _http.SendAsync(request);
            response.EnsureSuccessStatusCode();

            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            State.History = ParseReleases(json.RootElement);
        }
        catch (Exception exception)
        {
            AppLog.Warn("Reading the update log from GitHub failed.", exception);
        }
    }

    private void SetProgress(string? text)
    {
        Progress = text;
        Changed?.Invoke();
    }

    private void Save()
    {
        lock (_saveLock)
        {
            JsonFileStore.Save(StateFile, State, indented: true);
        }
    }

    private string? ResultOfLastInstall()
    {
        if (State.InstallingVersion is not { } wanted || State.InstallStartedUtc is not { } started)
        {
            return null;
        }

        // Say it once, then forget it.
        var from = State.InstallFromVersion;
        State.InstallingVersion = null;
        State.InstallFromVersion = null;
        State.InstallStartedUtc = null;
        Save();

        if (DateTime.UtcNow - started > TimeSpan.FromDays(1))
        {
            return null;
        }

        if (string.Equals(NormalizeVersion(wanted), NormalizeVersion(CurrentVersion), StringComparison.OrdinalIgnoreCase))
        {
            return $"Updated to {CurrentVersion}" + (from is null ? "." : $" from {from}.");
        }

        return $"The update to {wanted} didn't finish, so {CurrentVersion} is still running. Its log is Logs\\update-setup.log in the data folder.";
    }

    // ------------------------------------------------------------ Pure helpers

    /// <summary>"1.2.0" from the assembly; "0.0.0" if it has none.</summary>
    public static string VersionOf(Assembly? assembly)
    {
        var informational = assembly?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(informational))
        {
            return informational.Split('+')[0];
        }

        return assembly?.GetName().Version is { } version ? $"{version.Major}.{version.Minor}.{version.Build}" : "0.0.0";
    }

    /// <summary>"v1.2" -> "1.2.0"; anything after a "-" (a pre-release) kept.</summary>
    public static string NormalizeVersion(string version)
    {
        var text = version.Trim().TrimStart('v', 'V');
        var dash = text.IndexOf('-');
        var core = dash < 0 ? text : text[..dash];
        var suffix = dash < 0 ? string.Empty : text[dash..];

        return Version.TryParse(core.Contains('.') ? core : core + ".0", out var parsed)
            ? $"{parsed.Major}.{parsed.Minor}.{Math.Max(0, parsed.Build)}{suffix}"
            : text;
    }

    /// <summary>True when <paramref name="latest"/> is a later version than <paramref name="current"/>.</summary>
    public static bool IsNewer(string latest, string current)
    {
        static (Version Core, string? PreRelease)? Parse(string text)
        {
            var normal = NormalizeVersion(text);
            var dash = normal.IndexOf('-');

            return Version.TryParse(dash < 0 ? normal : normal[..dash], out var version)
                ? (version, dash >= 0 ? normal[(dash + 1)..] : null)
                : null;
        }

        if (Parse(latest) is not { } a || Parse(current) is not { } b)
        {
            return false;
        }

        var compared = a.Core.CompareTo(b.Core);

        if (compared != 0)
        {
            return compared > 0;
        }

        // 1.2.0 is newer than 1.2.0-beta; nightly.42 is newer than nightly.41.
        return (a.PreRelease, b.PreRelease) switch
        {
            (null, null) => false,
            (null, _) => true,
            (_, null) => false,
            _ => ComparePreRelease(a.PreRelease, b.PreRelease) > 0
        };
    }

    /// <summary>A version with something after a "-": a nightly build or beta, not a release.</summary>
    public static bool IsPreRelease(string version) => NormalizeVersion(version).Contains('-');

    // As semantic versioning orders them: part by part, numbers as numbers and below words.
    private static int ComparePreRelease(string one, string other)
    {
        var left = one.Split('.');
        var right = other.Split('.');

        for (var index = 0; index < Math.Min(left.Length, right.Length); index++)
        {
            var leftNumber = long.TryParse(left[index], out var l);
            var rightNumber = long.TryParse(right[index], out var r);

            var compared =
                (leftNumber, rightNumber) switch
                {
                    (true, true) => l.CompareTo(r),
                    (true, false) => -1,
                    (false, true) => 1,
                    _ => string.CompareOrdinal(left[index], right[index])
                };

            if (compared != 0)
            {
                return compared;
            }
        }

        return left.Length.CompareTo(right.Length);
    }

    public const int HistoryCount = 20;

    /// <summary>
    /// Release notes for reading on a page: lines a tag message wrapped are
    /// joined back into their paragraph (list items keep their own line),
    /// and a first line that only names the release is left out.
    /// </summary>
    public static string ReadableNotes(string notes, string version)
    {
        var lines = notes.Replace("\r\n", "\n").Split('\n').Select(line => line.TrimEnd()).ToList();

        if (lines.Count > 0 &&
            lines[0].Trim().TrimStart('#').Trim() is var first &&
            (first.Length == 0 ||
             string.Equals(first, $"Simplifiarr {version}", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(first, $"v{version}", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(first, version, StringComparison.OrdinalIgnoreCase)))
        {
            lines.RemoveAt(0);
        }

        static bool StartsItem(string line) =>
            line.TrimStart() is var text &&
            (text.StartsWith("- ") || text.StartsWith("* ") || text.StartsWith('#') ||
             (text.Length > 2 && char.IsDigit(text[0]) && (text[1] == '.' || text[1] == ')')));

        var result = new System.Text.StringBuilder();

        foreach (var line in lines)
        {
            if (line.Length == 0)
            {
                // A blank line ends a paragraph; never more than one in a row.
                if (result.Length > 0 && !result.ToString().EndsWith("\n\n"))
                {
                    result.Append(result[^1] == '\n' ? "\n" : "\n\n");
                }

                continue;
            }

            if (result.Length == 0 || result[^1] == '\n' || StartsItem(line))
            {
                if (result.Length > 0 && result[^1] != '\n')
                {
                    result.Append('\n');
                }

                result.Append(line.Trim());
            }
            else
            {
                result.Append(' ').Append(line.Trim());
            }
        }

        return result.ToString().Trim();
    }

    /// <summary>GitHub's list of releases, without drafts and pre-releases, newest version first.</summary>
    public static List<ReleaseInfo> ParseReleases(JsonElement releases)
    {
        if (releases.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        static bool Flag(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

        var list =
            releases.EnumerateArray()
                .Where(release => !Flag(release, "draft") && !Flag(release, "prerelease"))
                .Select(ParseRelease)
                .ToList();

        list.Sort((a, b) => IsNewer(a.Version, b.Version) ? -1 : IsNewer(b.Version, a.Version) ? 1 : 0);

        return list;
    }

    /// <summary>Reads GitHub's release JSON.</summary>
    public static ReleaseInfo ParseRelease(JsonElement release)
    {
        string Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

        JsonElement? setup = null;
        JsonElement? sums = null;

        if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = Text(asset, "name");

                if (name.StartsWith("Simplifiarr-Setup-", StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    setup = asset;
                }
                else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                {
                    sums = asset;
                }
            }
        }

        var tag = Text(release, "tag_name");
        var title = Text(release, "name");

        // The nightly build's tag is just "nightly": its version is in its
        // title, "Simplifiarr 1.4.0-nightly.42".
        var version = char.IsAsciiDigit(tag.TrimStart('v', 'V').FirstOrDefault()) ? tag : title.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? tag;

        return new ReleaseInfo(
            NormalizeVersion(version),
            title.Length > 0 ? title : tag,
            Text(release, "body").Trim(),
            Text(release, "html_url"),
            DateTime.TryParse(Text(release, "published_at"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal, out var published) ? published : null,
            setup is { } s ? Text(s, "browser_download_url") : null,
            setup is { } n ? Text(n, "name") : null,
            setup is { } b && b.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number ? size.GetInt64() : 0,
            sums is { } c ? Text(c, "browser_download_url") : null);
    }

    /// <summary>The hash for <paramref name="fileName"/> in a "hash  name" list, as sha256sum writes it.</summary>
    public static string? ChecksumFor(string sums, string fileName)
    {
        foreach (var line in sums.Split('\n'))
        {
            var parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length == 2 &&
                parts[0].Length == 64 &&
                string.Equals(parts[1].Trim().TrimStart('*'), fileName, StringComparison.OrdinalIgnoreCase))
            {
                return parts[0];
            }
        }

        return null;
    }

    /// <summary>The program part of a service command line: "C:\X\app.exe" --a=b -> C:\X\app.exe.</summary>
    public static string? ProgramOf(string imagePath)
    {
        var text = Environment.ExpandEnvironmentVariables(imagePath.Trim());

        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end] : null;
        }

        var exeEnd = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exeEnd > 0 ? text[..(exeEnd + 4)] : null;
    }
}
