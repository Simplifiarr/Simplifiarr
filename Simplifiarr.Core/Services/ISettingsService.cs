using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services;

public interface ISettingsService
{
    /// <summary>
    /// A copy of the settings that is the caller's own to change; nothing is
    /// kept until it is saved.
    /// </summary>
    Task<SimplifiarrSettings> GetSettingsAsync();

    Task<List<DriveProfile>> GetEnabledDriveProfilesAsync();

    /// <summary>
    /// Saves every setting as given. Only the Settings page, which shows them
    /// all, should use this; a page that changes a few should use
    /// <see cref="UpdateAsync"/>, so it can't undo what was changed elsewhere
    /// since it loaded.
    /// </summary>
    Task SaveSettingsAsync(
        SimplifiarrSettings settings);

    /// <summary>
    /// Reads the settings as they are now, makes a change and saves them, with
    /// nothing else saving in between.
    /// </summary>
    async Task UpdateAsync(
        Action<SimplifiarrSettings> change)
    {
        var settings = await GetSettingsAsync();

        change(settings);

        await SaveSettingsAsync(settings);
    }
}
