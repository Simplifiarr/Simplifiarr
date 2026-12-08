using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

public class SettingsService : ISettingsService
{
    // One save at a time, and no read-change-save can be cut into by another.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly string _path;

    // The file as last read, and when it was written, so it isn't read from
    // disk again until it changes. Each caller still gets its own copy.
    private readonly object _sync = new();
    private string? _json;
    private DateTime _writtenUtc;
    private long _length;

    public SettingsService()
        : this(AppPaths.SettingsFile)
    {
    }

    public SettingsService(string path)
    {
        _path = path;
    }

    public Task<SimplifiarrSettings> GetSettingsAsync() =>
        Task.FromResult(Read());

    private SimplifiarrSettings Read()
    {
        var file = new FileInfo(_path);

        if (!file.Exists)
        {
            // A new install starts with the power-user tools tucked away;
            // one from before the switch existed keeps them (the property's default).
            var defaults = new SimplifiarrSettings { ShowAdvancedTools = false };

            // First run: write the defaults out so there is a file to look at.
            JsonFileStore.Save(_path, defaults, indented: true);
            LogSwitch.Apply(defaults);

            return defaults;
        }

        string? json;

        lock (_sync)
        {
            json =
                _json is not null && file.LastWriteTimeUtc == _writtenUtc && file.Length == _length
                    ? _json
                    : null;
        }

        if (json is null)
        {
            var text = JsonFileStore.ReadText(_path);

            // A file that reads but isn't settings (hand-edited, cut short):
            // put it to one side, where it can be looked at, and start from
            // the defaults - unless there is a good copy from earlier.
            if (text is not null && Parse(text) is null)
            {
                lock (_sync)
                {
                    json = _json;
                }

                if (json is null)
                {
                    var aside = $"{_path}.unreadable-{DateTime.UtcNow:yyyyMMddHHmmss}";

                    try
                    {
                        File.Copy(_path, aside, overwrite: true);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        AppLog.Error($"Couldn't keep a copy of the unreadable settings at '{aside}'.", exception);
                    }

                    AppLog.Warn($"The settings file couldn't be understood; a copy is at '{aside}' and the defaults are used.");

                    var defaults = new SimplifiarrSettings();
                    LogSwitch.Apply(defaults);

                    return defaults;
                }

                text = null;
            }

            if (text is not null)
            {
                lock (_sync)
                {
                    _json = text;
                    _writtenUtc = file.LastWriteTimeUtc;
                    _length = file.Length;
                }

                json = text;
            }
            else
            {
                lock (_sync)
                {
                    json = _json;
                }

                // Never hand out the defaults in place of settings that are
                // there but couldn't be read: a page that then saved would
                // write them over the real ones.
                if (json is null)
                {
                    throw new IOException(
                        $"Could not read the settings in '{_path}'. Nothing was changed; try again in a moment.");
                }

                AppLog.Warn($"Couldn't read '{_path}' just now; using the settings as they were last read.");
            }
        }

        var settings = Parse(json)!;

        LogSwitch.Apply(settings);

        return settings;
    }

    private static SimplifiarrSettings? Parse(string json)
    {
        try
        {
            return json.Length == 0 ? null : JsonSerializer.Deserialize<SimplifiarrSettings>(json);
        }
        catch (JsonException exception)
        {
            AppLog.Error("The settings file isn't valid JSON.", exception);

            return null;
        }
    }

    public async Task<List<DriveProfile>> GetEnabledDriveProfilesAsync()
    {
        var settings =
            await GetSettingsAsync();

        // Real drives only: a drive's custom libraries are covered when that
        // drive is scanned (SimplifiarrSettings.ProfilesFor).
        return settings.DriveProfiles
            .Where(profile => profile.Enabled)
            .ToList();
    }

    public async Task SaveSettingsAsync(
        SimplifiarrSettings settings)
    {
        await Gate.WaitAsync();

        try
        {
            Save(settings);
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task UpdateAsync(
        Action<SimplifiarrSettings> change)
    {
        await Gate.WaitAsync();

        try
        {
            var settings = Read();

            change(settings);

            Save(settings);
        }
        finally
        {
            Gate.Release();
        }
    }

    private void Save(SimplifiarrSettings settings)
    {
        if (!JsonFileStore.Save(
                _path,
                settings,
                indented: true))
        {
            // The Settings page shows this to the user, so it must not be
            // swallowed the way a failed cache save is.
            throw new IOException(
                $"Could not save settings to '{_path}'. Check that the folder exists and is writable.");
        }

        LogSwitch.Apply(settings);
    }
}
