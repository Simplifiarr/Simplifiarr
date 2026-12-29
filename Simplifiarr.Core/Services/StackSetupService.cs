using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

public enum SetupStatus
{
    /// <summary>Already set up the way Simplifiarr expects.</summary>
    Ok,

    /// <summary>Not yet; Simplifiarr can change it.</summary>
    CanFix,

    /// <summary>Not yet; it has to be changed by hand (the detail says how).</summary>
    Manual,

    /// <summary>Not checked: the app isn't set up, or there's nothing to compare with.</summary>
    Skipped
}

/// <summary>One thing about your apps, and whether it fits.</summary>
public sealed record SetupCheck(
    string Id,
    string App,
    string Title,
    SetupStatus Status,
    string Detail,
    string? FixLabel = null)
{
    /// <summary>What the fix does, to say yes to first. Such a fix is never part of "Fix everything".</summary>
    public string? Confirm { get; init; }
}

/// <summary>A Radarr movie or Sonarr show: where it lives and its tags.</summary>
public sealed record TaggedTitle(
    int Id,
    string Path,
    string RootFolder,
    IReadOnlyList<int> Tags);

/// <summary>Tags to take off and put on, by tag, so each title downloads to its own drive.</summary>
public sealed class RetagPlan
{
    public Dictionary<int, List<int>> Remove { get; } = [];

    public Dictionary<int, List<int>> Add { get; } = [];

    /// <summary>Titles that change.</summary>
    public int Titles { get; set; }

    /// <summary>Titles on a drive no download client saves to: left alone.</summary>
    public int NoClientForDrive { get; set; }
}

/// <summary>
/// Checks that the torrent client, Radarr, Sonarr, Seerr and Jellyfin are set up the
/// way Simplifiarr expects, and changes what it safely can:
///
///   - with a downloads drive, new downloads land on it and new titles are
///     added to a library there (so every import is a hardlink);
///   - with downloads on each drive, every drive with a library has a
///     download client saving to it, and new titles get its tag;
///   - each title already on another drive downloads to that drive, by its
///     tag (so its new episodes and upgrades are hardlinked too);
///   - Radarr and Sonarr hardlink rather than copy;
///   - the folders Jellyfin's libraries read are there.
///
/// Nothing that would move existing torrents is changed: that is left to you.
/// </summary>
public interface IStackSetupService
{
    Task<List<SetupCheck>> CheckAsync();

    /// <summary>Makes one change from <see cref="CheckAsync"/>. Null on success, otherwise why not.</summary>
    Task<string?> FixAsync(string id);

    /// <summary>
    /// After a title moved to another drive: gives it the tag that makes its
    /// downloads land there. Returns a note for the move's message, or null
    /// when nothing changed.
    /// </summary>
    Task<string?> FollowDriveAsync(string kind, int itemId, string newFolderPath);
}

public sealed class StackSetupService : IStackSetupService
{
    private readonly HttpClient _http;
    private readonly ISettingsService _settings;
    private readonly ITorrentClient _client;
    private readonly IJellyfinClient _jellyfin;
    private readonly ILostTitlesService? _lostTitles;

    public StackSetupService(HttpClient http, ISettingsService settings, ITorrentClient client, IJellyfinClient jellyfin, ILostTitlesService? lostTitles = null)
    {
        _lostTitles = lostTitles;
        _jellyfin = jellyfin;
        _http = http;
        _settings = settings;
        _client = client;
    }

    private sealed record ArrApp(string Kind, string Name, string Url, string Key, string Resource, string CategoryField, string IdsField);

    private static ArrApp? AppOf(SimplifiarrSettings settings, string kind) =>
        kind == StorageKinds.Tv
            ? Configured(settings.SonarrUrl, settings.SonarrApiKey) ? new ArrApp(kind, "Sonarr", settings.SonarrUrl, settings.SonarrApiKey, "series", "tvCategory", "seriesIds") : null
            : Configured(settings.RadarrUrl, settings.RadarrApiKey) ? new ArrApp(kind, "Radarr", settings.RadarrUrl, settings.RadarrApiKey, "movie", "movieCategory", "movieIds") : null;

    private static bool Configured(string url, string key) =>
        !string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(key);

    // ---------------------------------------------------------------- check

    public async Task<List<SetupCheck>> CheckAsync()
    {
        var settings = await _settings.GetSettingsAsync();
        var downloadsRoot = StorageService.DownloadsDriveRoot(settings);
        var layout = await _client.GetLayoutAsync();
        var checks = new List<SetupCheck>();

        // Blank is a choice of its own (each drive has its own downloads);
        // only a picked drive that can't be used is a problem.
        if (downloadsRoot is null && !EachDriveHasDownloads(settings))
        {
            checks.Add(new SetupCheck(
                "downloads-drive", "Simplifiarr", "The downloads drive can be used", SetupStatus.Manual,
                $"\"{settings.DownloadsDrive}\" is picked, but it's turned off, removed or has no folders. Pick another under Settings, Drives, or \"Each drive has its own downloads\"."));
        }

        checks.Add(TorrentClientCheck(settings, downloadsRoot, layout));

        // Only matters when a category is meant for another drive.
        if (layout is { IgnoresCategoryFolders: true } &&
            layout.Categories.Keys.Where(category => !SameDrive(layout.FolderOf(category), layout.DefaultSavePath)).ToList() is { Count: > 0 } ignored)
        {
            checks.Add(new SetupCheck(
                "client-categories", _client.Name, "New torrents go to their category's folder", SetupStatus.CanFix,
                $"Every new torrent goes to {layout.DefaultSavePath}, even in {Quoted(ignored)}, which have a folder on another drive. " +
                "Torrents already there stay where they are.",
                "Use category folders"));
        }

        foreach (var kind in new[] { StorageKinds.Movies, StorageKinds.Tv })
        {
            if (AppOf(settings, kind) is not { } app)
            {
                checks.Add(new SetupCheck($"{Key(kind)}-setup", kind == StorageKinds.Tv ? "Sonarr" : "Radarr", "Connected", SetupStatus.Skipped, "Not set up in Settings, so not checked."));
                continue;
            }

            try
            {
                checks.AddRange(await ArrChecksAsync(settings, app, downloadsRoot, layout));
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
            {
                checks.Add(new SetupCheck($"{Key(kind)}-setup", app.Name, "Reachable", SetupStatus.Manual, $"Couldn't ask {app.Name}: {exception.Message}"));
            }
        }

        if (Configured(settings.SeerrUrl, settings.SeerrApiKey))
        {
            foreach (var kind in new[] { StorageKinds.Movies, StorageKinds.Tv })
            {
                try
                {
                    checks.Add(await SeerrCheckAsync(settings, kind, downloadsRoot));
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
                {
                    checks.Add(new SetupCheck($"seerr-{Key(kind)}", "Seerr", "Reachable", SetupStatus.Manual, $"Couldn't ask Seerr: {exception.Message}"));
                }
            }
        }
        else
        {
            checks.Add(new SetupCheck("seerr-setup", "Seerr", "Connected", SetupStatus.Skipped, "Not set up in Settings, so not checked."));
        }

        checks.AddRange(await JellyfinChecksAsync(settings));

        return checks;
    }

    private async Task<List<SetupCheck>> JellyfinChecksAsync(SimplifiarrSettings settings)
    {
        if (!Configured(settings.JellyfinUrl, settings.JellyfinApiKey))
        {
            return [new SetupCheck("jellyfin-setup", "Jellyfin", "Connected", SetupStatus.Skipped, "Not set up in Settings, so not checked.")];
        }

        try
        {
            return await JellyfinFolderCheck.CheckAsync(
                await _jellyfin.GetLibrariesAsync(), Directory.Exists, _jellyfin.CountInLibraryAsync,
                _lostTitles is null ? null : await _lostTitles.FindEmptiedAsync());
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return [new SetupCheck("jellyfin-setup", "Jellyfin", "Reachable", SetupStatus.Manual, $"Couldn't ask Jellyfin: {exception.Message}")];
        }
    }

    private SetupCheck TorrentClientCheck(SimplifiarrSettings settings, string? downloadsRoot, TorrentClientLayout? layout)
    {
        if (EachDriveHasDownloads(settings))
        {
            const string PerDrive = "Its categories' folders can be read";

            return layout is null
                ? new SetupCheck("client-save", _client.Name, PerDrive, SetupStatus.Manual, $"Couldn't read {_client.Name}'s settings. Check its address in Settings.")
                : new SetupCheck("client-save", _client.Name, PerDrive, SetupStatus.Ok, 
                    $"Each drive has its own downloads, so each category's folder decides the drive. Anything without one goes to {layout.DefaultSavePath}.");
        }

        const string Title = "New torrents are saved on the downloads drive";

        if (downloadsRoot is null)
        {
            return new SetupCheck("client-save", _client.Name, Title, SetupStatus.Skipped, "The picked downloads drive can't be used.");
        }

        if (layout is null)
        {
            return new SetupCheck("client-save", _client.Name, Title, SetupStatus.Manual, $"Couldn't read {_client.Name}'s settings. Check its address in Settings.");
        }

        if (SameDrive(layout.DefaultSavePath, downloadsRoot))
        {
            return new SetupCheck("client-save", _client.Name, Title, SetupStatus.Ok, $"Saves to {layout.DefaultSavePath}.");
        }

        // These follow the default folder, wherever they were meant to go.
        var followers = layout.Categories.Where(category => !Path.IsPathRooted(category.Value)).Select(category => category.Key).ToList();
        var also = followers.Count == 0 ? string.Empty : $" New ones in {Quoted(followers)} go there too, as they have no folder of their own.";

        return DownloadsFolder(settings) is { } folder
            ? new SetupCheck("client-save", _client.Name, Title, SetupStatus.CanFix,
                $"Saves to {layout.DefaultSavePath}. It should save to {folder}. Torrents already there stay where they are.{also}", $"Save to {folder}")
            : new SetupCheck("client-save", _client.Name, Title, SetupStatus.Manual,
                $"Saves to {layout.DefaultSavePath}. Set the downloads drive's downloads folder in Settings, then come back.");
    }

    private async Task<List<SetupCheck>> ArrChecksAsync(SimplifiarrSettings settings, ArrApp app, string? downloadsRoot, TorrentClientLayout? layout)
    {
        var checks = new List<SetupCheck>();
        var key = Key(app.Kind);

        // Hardlinks rather than copies.
        var media = await GetAsync(app, "/api/v3/config/mediamanagement") as JsonObject;
        var hardlinks = media?["copyUsingHardlinks"]?.GetValue<bool>() == true;

        checks.Add(
            hardlinks
                ? new SetupCheck($"{key}-hardlinks", app.Name, "Imports are hardlinked, not copied", SetupStatus.Ok, "\"Use Hardlinks instead of Copy\" is on.")
                : new SetupCheck($"{key}-hardlinks", app.Name, "Imports are hardlinked, not copied", SetupStatus.CanFix,
                    "\"Use Hardlinks instead of Copy\" is off, so every import takes the space twice.", "Turn it on"));

        // A library on the downloads drive, for new titles.
        var roots = await RootFoldersAsync(app);

        if (downloadsRoot is not null)
        {
            var library = LibraryOn(settings, app.Kind);

            checks.Add(
                roots.Any(root => SameDrive(root, downloadsRoot))
                    ? new SetupCheck($"{key}-root", app.Name, "Has a library on the downloads drive", SetupStatus.Ok,
                        $"{roots.First(root => SameDrive(root, downloadsRoot))}.")
                    : library is not null
                        ? new SetupCheck($"{key}-root", app.Name, "Has a library on the downloads drive", SetupStatus.CanFix,
                            $"None of its root folders is on {downloadsRoot}, so new titles can't be added there.", $"Add {library}")
                        : new SetupCheck($"{key}-root", app.Name, "Has a library on the downloads drive", SetupStatus.Manual,
                            $"None of its root folders is on {downloadsRoot}. Set the downloads drive's {app.Kind} library in Settings first."));
        }

        // The download client titles without a drive tag use.
        var clients = await ClientsAsync(app);
        var untagged = clients.Where(client => client.Tags.Count == 0).ToList();

        if (layout is null)
        {
            checks.Add(new SetupCheck($"{key}-client", app.Name, "Downloads land where they should", SetupStatus.Manual, $"Couldn't read {_client.Name}'s categories."));
            return checks;
        }

        var defaultDrive = DefaultDrive(downloadsRoot, clients, layout);

        checks.Add(AfterImportCheck(app, clients, layout));

        if (EachDriveHasDownloads(settings))
        {
            checks.Add(EachDriveClientCheck(settings, app, roots, clients, layout));
        }

        if (downloadsRoot is not null)
        {
            var wrong = untagged.Where(client => !SameDrive(layout.FolderOf(client.Category), downloadsRoot)).ToList();

            checks.Add(
                untagged.Count == 0
                    ? new SetupCheck($"{key}-client", app.Name, "New titles download to the downloads drive", SetupStatus.Manual,
                        $"Every {_client.Name} download client in {app.Name} has a tag, so a title without one can't download. Take the tags off one whose category saves to {downloadsRoot}.")
                    : wrong.Count == 0
                        ? new SetupCheck($"{key}-client", app.Name, "New titles download to the downloads drive", SetupStatus.Ok,
                            $"\"{untagged[0].Name}\" saves to {layout.FolderOf(untagged[0].Category)}.")
                        : new SetupCheck($"{key}-client", app.Name, "New titles download to the downloads drive", SetupStatus.Manual,
                            $"\"{wrong[0].Name}\" (no tags) uses the category \"{wrong[0].Category}\", which saves to {layout.FolderOf(wrong[0].Category)}. " +
                            $"In {_client.Name}, point that category at a folder on {downloadsRoot}. Simplifiarr doesn't change it: torrents in that category would move with it."));
        }

        // Each title downloads to the drive it lives on.
        if (clients.Count > 0)
        {
            var routing = Routing(clients, layout);
            var titles = await TitlesAsync(app);
            var plan = PlanRetag(titles, routing, defaultDrive);
            var tagWord = app.Kind == StorageKinds.Tv ? "show" : "movie";

            checks.Add(
                plan.Titles == 0
                    ? new SetupCheck($"{key}-tags", app.Name, "Each title downloads to its own drive", SetupStatus.Ok,
                        plan.NoClientForDrive == 0
                            ? $"Every {tagWord}'s downloads land on the drive it lives on, so they're hardlinked."
                            : $"{plan.NoClientForDrive} {tagWord}(s) live on a drive no download client saves to, so what they still download is copied there instead of linked. Every other {tagWord}'s downloads land on its own drive.")
                    : new SetupCheck($"{key}-tags", app.Name, "Each title downloads to its own drive", SetupStatus.CanFix,
                        $"{plan.Titles} {tagWord}(s) download to a different drive than they live on, so their new episodes and upgrades are copied instead of linked. " +
                        "Their drive tags are changed to match; nothing on disk moves.",
                        $"Retag {plan.Titles}"));

            checks.Add(await NewTitlesCheckAsync(app, roots, titles, routing, defaultDrive));
        }

        return checks;
    }

    // Once a download is imported the app can give it another category, and
    // the client then moves it to that one's folder: on another drive, that
    // breaks the hardlink and takes the space twice.
    private SetupCheck AfterImportCheck(ArrApp app, IReadOnlyList<DownloadClient> clients, TorrentClientLayout layout)
    {
        var id = $"{Key(app.Kind)}-imported";
        const string Title = "Downloads stay on their drive after importing";

        var moved =
            !layout.MovesWithCategory
                ? []
                : clients
                    .Where(client =>
                        !string.IsNullOrWhiteSpace(client.ImportedCategory) &&
                        !SameDrive(layout.FolderOf(client.Category), layout.FolderOf(client.ImportedCategory)))
                    .ToList();

        return moved.Count == 0
            ? new SetupCheck(id, app.Name, Title, SetupStatus.Ok, $"{_client.Name} leaves them where they were downloaded.")
            : new SetupCheck(id, app.Name, Title, SetupStatus.Manual,
                string.Join(" ", moved.Select(client =>
                    $"\"{client.Name}\" downloads to {layout.FolderOf(client.Category)}, but its Post-Import Category \"{client.ImportedCategory}\" is in {layout.FolderOf(client.ImportedCategory)}, so {_client.Name} moves each download there once it's imported.")) +
                $" In {app.Name}, under Settings, Download Clients (with Show Advanced on), clear the Post-Import Category, or use one with a folder on the same drive. Move Seeds can bring back downloads that already moved.");
    }

    // With downloads on each drive: every drive the app has a library on
    // needs a download client saving there, and at most one drive can be the
    // one titles without a tag use.
    private SetupCheck EachDriveClientCheck(
        SimplifiarrSettings settings,
        ArrApp app,
        IReadOnlyList<string> roots,
        IReadOnlyList<DownloadClient> clients,
        TorrentClientLayout layout)
    {
        var id = $"{Key(app.Kind)}-client";
        const string Title = "Every drive with a library has a download client";

        if (clients.Count == 0)
        {
            return new SetupCheck(id, app.Name, Title, SetupStatus.Skipped, $"{app.Name} has no {_client.Name} download client turned on, so there's nothing to compare.");
        }

        var problems = new List<string>();

        var unserved =
            DrivesWithoutClient(roots, clients, layout)
                .Select(drive => (Drive: drive, Folder: DownloadsFolderOn(settings, app.Kind, drive)))
                .ToList();

        var addable = unserved.Where(entry => entry.Folder is not null).ToList();
        var noFolder = unserved.Where(entry => entry.Folder is null).Select(entry => entry.Drive).ToList();

        if (unserved.Count > 0)
        {
            problems.Add(
                $"Nothing downloads to {string.Join(", ", unserved.Select(entry => entry.Folder is null ? entry.Drive : $"{entry.Drive} ({entry.Folder})"))}, " +
                $"so what {app.Name} adds there is copied instead of linked.");
        }

        if (addable.Count > 0)
        {
            problems.Add(
                $"Simplifiarr can add a {_client.Name} category for each folder, and a download client in {app.Name} with a tag of its own that uses it, " +
                "then tag the titles on those drives. The download clients you have stay as they are, and nothing on disk moves.");
        }

        if (noFolder.Count > 0)
        {
            problems.Add($"Set a downloads folder for {string.Join(", ", noFolder)} under Settings, Drives first, so it can be added.");
        }

        var untagged = clients.Where(client => client.Tags.Count == 0).ToList();

        if (DrivesOf(untagged, layout).Count > 1)
        {
            problems.Add(
                $"{string.Join(", ", untagged.Select(client => $"\"{client.Name}\" ({layout.FolderOf(client.Category)})"))} have no tags but save to different drives, " +
                "so a title without a tag can land on any of them. Give all but one a tag of its own.");
        }

        return problems.Count == 0
            ? new SetupCheck(id, app.Name, Title, SetupStatus.Ok, $"Its download clients save to {string.Join(", ", DrivesOf(clients, layout))}.")
            : addable.Count > 0
                ? new SetupCheck(id, app.Name, Title, SetupStatus.CanFix, string.Join(" ", problems), $"Add {addable.Count} download client(s)")
                : new SetupCheck(id, app.Name, Title, SetupStatus.Manual, string.Join(" ", problems));
    }

    // The drives the app has a library on that none of its download clients saves to.
    private static List<string> DrivesWithoutClient(IEnumerable<string> roots, IReadOnlyList<DownloadClient> clients, TorrentClientLayout layout) =>
        roots
            .Where(root => !clients.Any(client => SameDrive(layout.FolderOf(client.Category), root)))
            .Select(RootOf)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    // A new title has no tag yet, so added to a library on another drive its
    // first download would go to the wrong one. The app's own auto tagging
    // gives it the drive's tag as it's added.
    private async Task<SetupCheck> NewTitlesCheckAsync(
        ArrApp app,
        IReadOnlyList<string> roots,
        IReadOnlyList<TaggedTitle> titles,
        IReadOnlyDictionary<int, string> routing,
        string? defaultDrive)
    {
        var id = $"{Key(app.Kind)}-autotag";
        const string Title = "New titles download to the drive they're added to";

        if (await AutoTagsAsync(app) is not { } rules)
        {
            return new SetupCheck(id, app.Name, Title, SetupStatus.Skipped,
                $"This version of {app.Name} has no auto tagging. Give each new title its drive's tag as you add it, or update {app.Name}.");
        }

        var missing = MissingAutoTags(roots, titles, routing, defaultDrive, rules);

        return missing.Count == 0
            ? new SetupCheck(id, app.Name, Title, SetupStatus.Ok, "Each library whose drive needs a tag gives it to new titles.")
            : new SetupCheck(id, app.Name, Title, SetupStatus.CanFix,
                $"A new title in {string.Join(", ", missing.Select(rule => rule.Root))} gets no drive tag, so its first download lands on another drive. " +
                $"An auto tagging rule in {app.Name} for each library puts the tag on.",
                $"Add {missing.Count} rule(s)");
    }

    private async Task<SetupCheck> SeerrCheckAsync(SimplifiarrSettings settings, string kind, string? downloadsRoot)
    {
        var key = Key(kind);
        var name = kind == StorageKinds.Tv ? "Sonarr" : "Radarr";
        var title = $"New {(kind == StorageKinds.Tv ? "shows" : "movies")} requested in Seerr land on the downloads drive";

        if (EachDriveHasDownloads(settings))
        {
            return await SeerrEachDriveCheckAsync(settings, kind);
        }

        if (downloadsRoot is null)
        {
            return new SetupCheck($"seerr-{key}", "Seerr", title, SetupStatus.Skipped, "The picked downloads drive can't be used.");
        }

        var server = (await SeerrServersAsync(settings, kind)).FirstOrDefault(IsDefaultServer);

        if (server is null)
        {
            return new SetupCheck($"seerr-{key}", "Seerr", title, SetupStatus.Skipped, $"Seerr has no default {name} server.");
        }

        var current = server["activeDirectory"]?.GetValue<string>() ?? string.Empty;

        if (SameDrive(current, downloadsRoot))
        {
            return new SetupCheck($"seerr-{key}", "Seerr", title, SetupStatus.Ok, $"Its default {name} server adds them to {current}.");
        }

        var target = await SeerrTargetAsync(settings, kind, downloadsRoot);

        return target is null
            ? new SetupCheck($"seerr-{key}", "Seerr", title, SetupStatus.Manual,
                $"Its default {name} server adds them to {current}. Give {name} a root folder on {downloadsRoot} first (above).")
            : new SetupCheck($"seerr-{key}", "Seerr", title, SetupStatus.CanFix,
                $"Its default {name} server adds them to {current}, so they download to {downloadsRoot} and get copied there.", $"Use {target}");
    }

    // Any library will do: the Radarr or Sonarr checks see to it that what's
    // added there downloads to the same drive.
    private async Task<SetupCheck> SeerrEachDriveCheckAsync(SimplifiarrSettings settings, string kind)
    {
        var id = $"seerr-{Key(kind)}";
        var name = kind == StorageKinds.Tv ? "Sonarr" : "Radarr";
        var title = $"New {(kind == StorageKinds.Tv ? "shows" : "movies")} requested in Seerr have a library to go to";

        if ((await SeerrServersAsync(settings, kind)).FirstOrDefault(IsDefaultServer) is not { } server)
        {
            return new SetupCheck(id, "Seerr", title, SetupStatus.Skipped, $"Seerr has no default {name} server.");
        }

        return NullIfBlank(server["activeDirectory"]?.GetValue<string>() ?? string.Empty) is { } folder
            ? new SetupCheck(id, "Seerr", title, SetupStatus.Ok, $"Its default {name} server adds them to {folder}. {name}'s checks cover which drive that downloads to.")
            : new SetupCheck(id, "Seerr", title, SetupStatus.Manual, $"Its default {name} server has no root folder. Pick one in Seerr's settings.");
    }

    // ------------------------------------------------------------------ fix

    public async Task<string?> FixAsync(string id)
    {
        var settings = await _settings.GetSettingsAsync();
        var downloadsRoot = StorageService.DownloadsDriveRoot(settings);

        try
        {
            if (id is "jellyfin-empty" or "jellyfin-folders" or "jellyfin-libraries" && _lostTitles is not null)
            {
                // Looked at again first: each has to be safe now, not when the page was opened.
                var outcomes =
                    await _lostTitles.FinishEmptiedAsync(folder =>
                        id == "jellyfin-empty" ? !folder.Missing : folder.Missing && folder.WholeLibrary == (id == "jellyfin-libraries"));

                return outcomes.Count == 0
                    ? "Nothing there can be cleared any more. Check again to see why."
                    : outcomes.Any(outcome => !outcome.Succeeded) ? string.Join(" ", outcomes.Select(outcome => outcome.Message)) : null;
            }

            if (id == "client-save")
            {
                return DownloadsFolder(settings) is { } folder
                    ? await LogResult(await _client.SetDefaultSavePathAsync(folder), $"{_client.Name} now saves new torrents to {folder}.")
                    : "Set the downloads drive's downloads folder in Settings first.";
            }

            if (id == "client-categories")
            {
                var refused = await _client.UseCategoryFoldersAsync();

                // An older version takes a setting it doesn't know without a word.
                return await LogResult(
                    refused ??
                    (await _client.GetLayoutAsync() is { IgnoresCategoryFolders: true }
                        ? $"{_client.Name} didn't take it. In its options, under Downloads, set Default Torrent Management Mode to Automatic."
                        : null),
                    $"{_client.Name} now saves new torrents in their category's folder.");
            }

            var parts = id.Split('-', 2);
            var kind = parts.Length == 2 && parts[1] == "tv" || parts[0] == "tv" ? StorageKinds.Tv : StorageKinds.Movies;

            if (id.StartsWith("seerr-", StringComparison.Ordinal))
            {
                return await FixSeerrAsync(settings, kind, downloadsRoot);
            }

            if (AppOf(settings, kind) is not { } app)
            {
                return "That app isn't set up in Settings.";
            }

            return parts[1] switch
            {
                "hardlinks" => await FixHardlinksAsync(app),
                "root" => await FixRootAsync(settings, app),
                "client" => await FixClientsAsync(settings, app),
                "tags" => await FixTagsAsync(app, downloadsRoot),
                "autotag" => await FixAutoTagsAsync(app, downloadsRoot),
                _ => "That can't be changed from here."
            };
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            AppLog.Warn($"Setup: couldn't change {id}.", exception);

            return $"It didn't work: {exception.Message}";
        }
    }

    private static Task<string?> LogResult(string? problem, string done)
    {
        if (problem is null)
        {
            AppLog.Info($"Setup: {done}");
        }

        return Task.FromResult(problem);
    }

    private async Task<string?> FixHardlinksAsync(ArrApp app)
    {
        if (await GetAsync(app, "/api/v3/config/mediamanagement") is not JsonObject media)
        {
            return $"Couldn't read {app.Name}'s media management settings.";
        }

        media["copyUsingHardlinks"] = true;

        return await LogResult(
            await SendAsync(app, HttpMethod.Put, $"/api/v3/config/mediamanagement/{media["id"]}", media),
            $"{app.Name} now hardlinks imports.");
    }

    private async Task<string?> FixRootAsync(SimplifiarrSettings settings, ArrApp app)
    {
        if (LibraryOn(settings, app.Kind) is not { } library)
        {
            return $"Set the downloads drive's {app.Kind} library in Settings first.";
        }

        Directory.CreateDirectory(library);

        return await LogResult(
            await SendAsync(app, HttpMethod.Post, "/api/v3/rootfolder", new JsonObject { ["path"] = library }),
            $"{app.Name} has a new root folder: {library}.");
    }

    // For each drive nothing downloads to: a category that saves there, a tag,
    // and a copy of a download client the app already has that uses both. What
    // an earlier try left is used again, so pressing it twice adds nothing twice.
    private async Task<string?> FixClientsAsync(SimplifiarrSettings settings, ArrApp app)
    {
        if (!EachDriveHasDownloads(settings))
        {
            return "That can't be changed from here.";
        }

        if (await _client.GetLayoutAsync() is not { } layout)
        {
            return $"Couldn't read {_client.Name}'s categories.";
        }

        var clients = await ClientsAsync(app);

        if (clients.Count == 0)
        {
            return $"{app.Name} has no {_client.Name} download client to copy. Add one there first.";
        }

        // The one titles without a tag use is the most likely to be set up with care.
        var model = clients.FirstOrDefault(client => client.Tags.Count == 0) ?? clients[0];

        if (Value(model.Source, "apiKey").Length > 0)
        {
            return $"\"{model.Name}\" in {app.Name} signs in with an API key, which {app.Name} doesn't show, so it can't be copied. Add the others in {app.Name}.";
        }

        var names = (await GetAsync(app, "/api/v3/downloadclient") as JsonArray ?? []).Select(node => node?["name"]?.GetValue<string>() ?? string.Empty).ToList();
        var tagsInUse = clients.SelectMany(client => client.Tags).ToHashSet();
        var added = new List<string>();
        string? problem = null;

        foreach (var drive in DrivesWithoutClient(await RootFoldersAsync(app), clients, layout))
        {
            if (DownloadsFolderOn(settings, app.Kind, drive) is not { } folder)
            {
                continue;
            }

            var word = DriveWord(drive);

            // Radarr's and Sonarr's apart, or each would see the other's downloads.
            var category =
                Unused(
                    $"{app.Name.ToLowerInvariant()}-{word}",
                    name => layout.Categories.ContainsKey(name) && !SamePath(layout.FolderOf(name), folder));

            if (!layout.Categories.ContainsKey(category) &&
                await _client.CreateCategoryAsync(category, folder) is { } noCategory)
            {
                problem = $"Couldn't add the category \"{category}\": {noCategory}";
                break;
            }

            var (tag, noTag) = await TagForDriveAsync(app, $"drive-{word}", tagsInUse);

            if (tag is not { } tagId)
            {
                problem = noTag;
                break;
            }

            var body = (JsonObject)model.Source.DeepClone();
            var name = Unused($"{model.Name} ({word.ToUpperInvariant()})", candidate => names.Contains(candidate, StringComparer.OrdinalIgnoreCase));

            body.Remove("id");
            body["name"] = name;
            body["tags"] = new JsonArray(tagId);
            SetValue(body, app.CategoryField, category);
            SetValue(body, ImportedCategoryField(app), string.Empty);

            // The app shows stars for a password; Simplifiarr's own login is for the same client.
            if (Value(body, "password").Length > 0)
            {
                SetValue(body, "username", settings.TorrentClientUsername);
                SetValue(body, "password", settings.TorrentClientPassword);
            }

            if (await AddClientAsync(app, body) is { } refused)
            {
                problem = $"{app.Name} didn't take the download client for {drive}: {refused}";
                break;
            }

            AppLog.Info($"Setup: {app.Name} has a new download client, {name}, saving to {folder}.");
            names.Add(name);
            tagsInUse.Add(tagId);
            added.Add(drive);
        }

        // The titles there, and new ones, use it from now on.
        if (added.Count > 0)
        {
            problem ??= await FixTagsAsync(app, null, added);

            if (problem is null && await AutoTagsAsync(app) is not null)
            {
                problem = await FixAutoTagsAsync(app, null, added);
            }
        }

        return problem is null
            ? added.Count > 0 ? null : "There was nothing to add. Check that each drive has a downloads folder in Settings."
            : added.Count > 0 ? $"Added for {string.Join(", ", added)}, then stopped. {problem}" : problem;
    }

    private async Task<(int? Id, string? Problem)> TagForDriveAsync(ArrApp app, string label, HashSet<int> inUse)
    {
        async Task<Dictionary<string, int>> TagsAsync() =>
            (await GetAsync(app, "/api/v3/tag") as JsonArray ?? [])
                .OfType<JsonObject>()
                .Where(tag => tag["label"] is not null && tag["id"] is not null)
                .GroupBy(tag => tag["label"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First()["id"]!.GetValue<int>(), StringComparer.OrdinalIgnoreCase);

        var tags = await TagsAsync();
        var name = Unused(label, candidate => tags.TryGetValue(candidate, out var id) && inUse.Contains(id));

        if (tags.TryGetValue(name, out var existing))
        {
            return (existing, null);
        }

        if (await SendAsync(app, HttpMethod.Post, "/api/v3/tag", new JsonObject { ["label"] = name }) is { } problem)
        {
            return (null, problem);
        }

        return (await TagsAsync()).TryGetValue(name, out var made)
            ? (made, null)
            : (null, $"{app.Name} didn't keep the tag \"{name}\".");
    }

    // The app tries the client before it keeps it. Something it only warns
    // about, which it also said of the one copied, doesn't stop it.
    private async Task<string?> AddClientAsync(ArrApp app, JsonObject body)
    {
        var (accepted, answer) = await PostAsync(app, "/api/v3/downloadclient", body);

        if (accepted)
        {
            return null;
        }

        var (messages, onlyWarnings) = ReadProblems(answer);

        if (onlyWarnings)
        {
            (accepted, answer) = await PostAsync(app, "/api/v3/downloadclient?forceSave=true", body);

            if (accepted)
            {
                return null;
            }

            (messages, _) = ReadProblems(answer);
        }

        return $"{messages} If it's about signing in, enter {_client.Name}'s login under Settings, Connections, and try again.";
    }

    private async Task<(bool Accepted, string Answer)> PostAsync(ArrApp app, string relative, JsonObject body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, app.Url.TrimEnd('/') + relative);
        request.Headers.Add("X-Api-Key", app.Key);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        using var response = await _http.SendAsync(request);

        return (response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    // Only the messages: the rest of the answer can repeat what was sent, a login included.
    private static (string Messages, bool OnlyWarnings) ReadProblems(string answer)
    {
        try
        {
            if (JsonNode.Parse(answer) is JsonArray { Count: > 0 } problems)
            {
                var entries = problems.OfType<JsonObject>().ToList();

                return (
                    string.Join(" ", entries.Select(entry => entry["errorMessage"]?.GetValue<string>()).Where(message => !string.IsNullOrWhiteSpace(message))),
                    entries.All(entry => entry["isWarning"]?.GetValue<bool>() == true));
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Not a list of problems.
        }

        return ("It gave no reason; its own log may say.", false);
    }

    /// <summary>"d" for "D:\", for names and tags, which take only letters, digits and dashes.</summary>
    private static string DriveWord(string drive) =>
        string.Join('-', new string(drive.ToLowerInvariant().Select(letter => char.IsAsciiLetterOrDigit(letter) ? letter : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)) is { Length: > 0 } word
            ? word
            : "other";

    // The name, or with the first number that isn't taken.
    private static string Unused(string name, Func<string, bool> taken)
    {
        var candidate = name;

        for (var number = 2; taken(candidate); number++)
        {
            candidate = $"{name}-{number}";
        }

        return candidate;
    }

    private async Task<string?> FixTagsAsync(ArrApp app, string? downloadsRoot, IReadOnlyList<string>? onlyDrives = null)
    {
        if (await _client.GetLayoutAsync() is not { } layout)
        {
            return $"Couldn't read {_client.Name}'s categories.";
        }

        var clients = await ClientsAsync(app);
        var titles = (await TitlesAsync(app)).Where(title => OnOneOf(title.Path, onlyDrives)).ToList();
        var plan = PlanRetag(titles, Routing(clients, layout), DefaultDrive(downloadsRoot, clients, layout));

        return await LogResult(await ApplyAsync(app, plan), $"{app.Name}: {plan.Titles} title(s) retagged to download to their own drive.");
    }

    private static bool OnOneOf(string path, IReadOnlyList<string>? drives) =>
        drives is null || drives.Any(drive => SameDrive(path, drive));

    private async Task<string?> FixAutoTagsAsync(ArrApp app, string? downloadsRoot, IReadOnlyList<string>? onlyDrives = null)
    {
        if (await _client.GetLayoutAsync() is not { } layout)
        {
            return $"Couldn't read {_client.Name}'s categories.";
        }

        if (await AutoTagsAsync(app) is not { } rules)
        {
            return $"This version of {app.Name} has no auto tagging.";
        }

        var clients = await ClientsAsync(app);

        var missing =
            MissingAutoTags(
                (await RootFoldersAsync(app)).Where(root => OnOneOf(root, onlyDrives)).ToList(),
                await TitlesAsync(app),
                Routing(clients, layout),
                DefaultDrive(downloadsRoot, clients, layout),
                rules);

        foreach (var (root, tag) in missing)
        {
            var name = $"Simplifiarr: {root}";

            // One made here before, for a tag that no longer fits, is put right:
            // the app takes each name once.
            var existing = rules.FirstOrDefault(rule => string.Equals(rule["name"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase));

            var body = new JsonObject
            {
                ["name"] = name,
                // Another library on the drive can share the tag, and the app
                // would take it off that one's titles.
                ["removeTagsAutomatically"] = false,
                ["tags"] = new JsonArray(tag),
                ["specifications"] = new JsonArray(
                    new JsonObject
                    {
                        ["name"] = "Library",
                        ["implementation"] = RootFolderRule,
                        ["negate"] = false,
                        ["required"] = false,
                        ["fields"] = new JsonArray(new JsonObject { ["name"] = "value", ["value"] = root })
                    })
            };

            if (existing?["id"]?.GetValue<int>() is { } id)
            {
                body["id"] = id;
            }

            var problem =
                existing is null
                    ? await SendAsync(app, HttpMethod.Post, "/api/v3/autotagging", body)
                    : await SendAsync(app, HttpMethod.Put, $"/api/v3/autotagging/{existing["id"]}", body);

            if (problem is not null)
            {
                return problem;
            }
        }

        return await LogResult(null, $"{app.Name}: {missing.Count} auto tagging rule(s) added, so new titles download to their own drive.");
    }

    private async Task<string?> ApplyAsync(ArrApp app, RetagPlan plan)
    {
        foreach (var (tag, ids) in plan.Remove)
        {
            if (await SendAsync(app, HttpMethod.Put, $"/api/v3/{app.Resource}/editor", Editor(app, ids, tag, "remove")) is { } problem)
            {
                return problem;
            }
        }

        foreach (var (tag, ids) in plan.Add)
        {
            if (await SendAsync(app, HttpMethod.Put, $"/api/v3/{app.Resource}/editor", Editor(app, ids, tag, "add")) is { } problem)
            {
                return problem;
            }
        }

        return null;
    }

    private static JsonObject Editor(ArrApp app, List<int> ids, int tag, string how) =>
        new()
        {
            [app.IdsField] = new JsonArray(ids.Select(id => (JsonNode)id).ToArray()),
            ["tags"] = new JsonArray(tag),
            ["applyTags"] = how
        };

    private async Task<string?> FixSeerrAsync(SimplifiarrSettings settings, string kind, string? downloadsRoot)
    {
        if (downloadsRoot is null)
        {
            return "Pick a downloads drive in Settings first.";
        }

        var server = (await SeerrServersAsync(settings, kind)).FirstOrDefault(IsDefaultServer);
        var target = await SeerrTargetAsync(settings, kind, downloadsRoot);

        if (server is null || target is null)
        {
            return "There's nothing to point it at yet.";
        }

        var id = server["id"]!.GetValue<int>();

        // Seerr takes the server back without its id, which is read-only.
        server.Remove("id");
        server["activeDirectory"] = target;

        var resource = kind == StorageKinds.Tv ? "sonarr" : "radarr";

        return await LogResult(
            await SeerrSendAsync(settings, HttpMethod.Put, $"/api/v1/settings/{resource}/{id}", server),
            $"Seerr's default {resource} server now adds to {target}.");
    }

    // --------------------------------------------------------- follow drive

    public async Task<string?> FollowDriveAsync(string kind, int itemId, string newFolderPath)
    {
        try
        {
            var settings = await _settings.GetSettingsAsync();

            if (AppOf(settings, kind) is not { } app || await _client.GetLayoutAsync() is not { } layout)
            {
                return null;
            }

            var clients = await ClientsAsync(app);
            var defaultDrive = DefaultDrive(StorageService.DownloadsDriveRoot(settings), clients, layout);

            if (await GetAsync(app, $"/api/v3/{app.Resource}/{itemId}") is not JsonObject item)
            {
                return null;
            }

            var title =
                new TaggedTitle(
                    itemId,
                    newFolderPath,
                    Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(newFolderPath)) ?? string.Empty,
                    TagsOf(item));

            // The other titles tell which of two tags for one drive to use.
            var others = (await TitlesAsync(app)).Where(other => other.Id != itemId).ToList();
            var plan = PlanRetag([.. others, title], Routing(clients, layout), defaultDrive, onlyId: itemId);

            if (plan.Titles == 0)
            {
                return null;
            }

            if (await ApplyAsync(app, plan) is { } problem)
            {
                AppLog.Warn($"Couldn't change {app.Name}'s tags after a move: {problem}");
                return null;
            }

            return $"Its {app.Name} tag now sends future downloads to {RootOf(newFolderPath)}.";
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            AppLog.Warn("Couldn't update tags after a move.", exception);
            return null;
        }
    }

    // ----------------------------------------------------------- planning

    /// <summary>
    /// The tags that make each title download to the drive it lives on.
    /// Tags for another drive come off, and ones that already fit stay.
    /// Titles on <paramref name="defaultDrive"/> need none (the client
    /// without tags saves there; null when no one drive is that). Elsewhere, a
    /// title without a fitting tag gets the one most titles in its root folder
    /// use for that drive. A drive no client saves to is left alone.
    /// </summary>
    public static RetagPlan PlanRetag(
        IReadOnlyList<TaggedTitle> titles,
        IReadOnlyDictionary<int, string> routing,
        string? defaultDrive,
        int? onlyId = null)
    {
        var plan = new RetagPlan();
        var used = UsedTags(titles, routing);

        foreach (var title in titles.Where(title => onlyId is null || title.Id == onlyId))
        {
            var have = title.Tags.Where(routing.ContainsKey).ToList();
            var wrong = have.Where(tag => !SameDrive(routing[tag], title.Path)).ToList();
            int? missing = null;

            if (wrong.Count == have.Count && !SameDrive(title.Path, defaultDrive))
            {
                missing = TagFor(title.Path, title.RootFolder, routing, used);

                if (missing is null)
                {
                    plan.NoClientForDrive++;
                    continue;
                }
            }

            if (wrong.Count == 0 && missing is null)
            {
                continue;
            }

            plan.Titles++;

            foreach (var tag in wrong)
            {
                Into(plan.Remove, tag).Add(title.Id);
            }

            if (missing is { } needed)
            {
                Into(plan.Add, needed).Add(title.Id);
            }
        }

        return plan;
    }

    // For each root folder, the fitting tags its titles have, most used first.
    private static Dictionary<string, List<int>> UsedTags(IReadOnlyList<TaggedTitle> titles, IReadOnlyDictionary<int, string> routing) =>
        titles
            .SelectMany(title => title.Tags
                .Where(tag => routing.TryGetValue(tag, out var drive) && SameDrive(drive, title.Path))
                .Select(tag => (Root: Normalize(title.RootFolder), Tag: tag)))
            .GroupBy(entry => entry.Root, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.GroupBy(entry => entry.Tag).OrderByDescending(tags => tags.Count()).Select(tags => tags.Key).ToList(),
                StringComparer.OrdinalIgnoreCase);

    // The tag that sends downloads to the drive a path is on, or null when no client saves there.
    private static int? TagFor(string path, string rootFolder, IReadOnlyDictionary<int, string> routing, Dictionary<string, List<int>> used)
    {
        var candidates = routing.Where(pair => SameDrive(pair.Value, path)).Select(pair => pair.Key).OrderBy(tag => tag).ToList();

        return candidates.Count == 0
            ? null
            : used.GetValueOrDefault(Normalize(rootFolder))?.Where(candidates.Contains).Select(tag => (int?)tag).FirstOrDefault() ?? candidates[0];
    }

    /// <summary>
    /// The root folders whose new titles need a drive tag that no auto tagging
    /// rule gives them, and the tag. One on <paramref name="defaultDrive"/>
    /// needs none, and one on a drive no client saves to can't have one.
    /// </summary>
    public static List<(string Root, int Tag)> MissingAutoTags(
        IReadOnlyList<string> rootFolders,
        IReadOnlyList<TaggedTitle> titles,
        IReadOnlyDictionary<int, string> routing,
        string? defaultDrive,
        IReadOnlyList<JsonObject> rules)
    {
        var used = UsedTags(titles, routing);
        var missing = new List<(string Root, int Tag)>();

        foreach (var root in rootFolders)
        {
            if (!SameDrive(root, defaultDrive) &&
                TagFor(root, root, routing, used) is { } tag &&
                !rules.Any(rule => TagsNewTitles(rule, root, routing)))
            {
                missing.Add((root, tag));
            }
        }

        return missing;
    }

    // The rule gives every title in this root folder a tag for its drive. One
    // with any other condition only covers some of them.
    private static bool TagsNewTitles(JsonObject rule, string root, IReadOnlyDictionary<int, string> routing)
    {
        var conditions = (rule["specifications"] as JsonArray ?? []).OfType<JsonObject>().ToList();

        return conditions.Count == 1 &&
            conditions[0]["implementation"]?.GetValue<string>() == RootFolderRule &&
            conditions[0]["negate"]?.GetValue<bool>() != true &&
            (conditions[0]["fields"] as JsonArray ?? [])
                .OfType<JsonObject>()
                .Any(field => field["name"]?.GetValue<string>() == "value" && SamePath(field["value"]?.GetValue<string>() ?? string.Empty, root)) &&
            TagsOf(rule).Any(tag => routing.TryGetValue(tag, out var drive) && SameDrive(drive, root));
    }

    private static List<int> Into(Dictionary<int, List<int>> map, int tag)
    {
        if (!map.TryGetValue(tag, out var ids))
        {
            ids = [];
            map[tag] = ids;
        }

        return ids;
    }

    private sealed record DownloadClient(string Name, string Category, string ImportedCategory, IReadOnlyList<int> Tags, JsonObject Source);

    // "tvImportedCategory" beside "tvCategory".
    private static string ImportedCategoryField(ArrApp app) =>
        app.CategoryField.Replace("Category", "ImportedCategory", StringComparison.Ordinal);

    private static JsonObject? Field(JsonObject client, string name) =>
        (client["fields"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(field => field["name"]?.GetValue<string>() == name);

    private static string Value(JsonObject client, string name) =>
        Field(client, name)?["value"]?.ToString() ?? string.Empty;

    private static void SetValue(JsonObject client, string name, string value)
    {
        if (Field(client, name) is { } field)
        {
            field["value"] = value;
        }
    }

    // Tag -> the drive its download client saves to.
    private static Dictionary<int, string> Routing(IEnumerable<DownloadClient> clients, TorrentClientLayout layout)
    {
        var routing = new Dictionary<int, string>();

        foreach (var client in clients)
        {
            foreach (var tag in client.Tags)
            {
                routing.TryAdd(tag, RootOf(layout.FolderOf(client.Category)));
            }
        }

        return routing;
    }

    private static List<string> DrivesOf(IEnumerable<DownloadClient> clients, TorrentClientLayout layout) =>
        clients
            .Select(client => RootOf(layout.FolderOf(client.Category)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    // The drive a title without a drive tag downloads to: the downloads
    // drive, or the one drive the clients without tags save to. Null when
    // there's no such client, or they save to several drives.
    private static string? DefaultDrive(string? downloadsRoot, IEnumerable<DownloadClient> clients, TorrentClientLayout layout) =>
        downloadsRoot ??
        (DrivesOf(clients.Where(client => client.Tags.Count == 0), layout) is [var only] ? only : null);

    // ------------------------------------------------------------- reading

    private async Task<List<DownloadClient>> ClientsAsync(ArrApp app)
    {
        var clients = new List<DownloadClient>();

        foreach (var node in (await GetAsync(app, "/api/v3/downloadclient") as JsonArray) ?? [])
        {
            if (node is not JsonObject client ||
                client["enable"]?.GetValue<bool>() != true ||
                !string.Equals(client["implementation"]?.GetValue<string>(), "QBittorrent", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            clients.Add(
                new DownloadClient(
                    client["name"]?.GetValue<string>() ?? "?",
                    Value(client, app.CategoryField),
                    Value(client, ImportedCategoryField(app)),
                    TagsOf(client),
                    client));
        }

        return clients;
    }

    private async Task<List<TaggedTitle>> TitlesAsync(ArrApp app) =>
        ((await GetAsync(app, $"/api/v3/{app.Resource}") as JsonArray) ?? [])
            .OfType<JsonObject>()
            .Where(item => !string.IsNullOrWhiteSpace(item["path"]?.GetValue<string>()))
            .Select(item => new TaggedTitle(
                item["id"]!.GetValue<int>(),
                item["path"]!.GetValue<string>(),
                item["rootFolderPath"]?.GetValue<string>() ?? Path.GetDirectoryName(item["path"]!.GetValue<string>()) ?? string.Empty,
                TagsOf(item)))
            .ToList();

    private async Task<List<string>> RootFoldersAsync(ArrApp app) =>
        ((await GetAsync(app, "/api/v3/rootfolder") as JsonArray) ?? [])
            .OfType<JsonObject>()
            .Select(root => root["path"]?.GetValue<string>())
            .OfType<string>()
            .ToList();

    // The condition Radarr and Sonarr call "Root Folder".
    private const string RootFolderRule = "RootFolderSpecification";

    // Null when the app is too old to have auto tagging.
    private async Task<List<JsonObject>?> AutoTagsAsync(ArrApp app)
    {
        try
        {
            return ((await GetAsync(app, "/api/v3/autotagging") as JsonArray) ?? []).OfType<JsonObject>().ToList();
        }
        catch (HttpRequestException exception) when (exception.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static List<int> TagsOf(JsonObject item) =>
        (item["tags"] as JsonArray ?? []).Select(tag => tag!.GetValue<int>()).ToList();

    private async Task<List<JsonObject>> SeerrServersAsync(SimplifiarrSettings settings, string kind) =>
        ((await SeerrGetAsync(settings, $"/api/v1/settings/{(kind == StorageKinds.Tv ? "sonarr" : "radarr")}") as JsonArray) ?? [])
            .OfType<JsonObject>()
            .ToList();

    private static bool IsDefaultServer(JsonObject server) =>
        server["isDefault"]?.GetValue<bool>() == true && server["is4k"]?.GetValue<bool>() != true;

    // The app's root folder on the downloads drive Seerr should add to:
    // the downloads drive's library when it is one of them.
    private async Task<string?> SeerrTargetAsync(SimplifiarrSettings settings, string kind, string downloadsRoot)
    {
        if (AppOf(settings, kind) is not { } app)
        {
            return null;
        }

        var roots = (await RootFoldersAsync(app)).Where(root => SameDrive(root, downloadsRoot)).ToList();
        var library = LibraryOn(settings, kind);

        return roots.FirstOrDefault(root => library is not null && SamePath(root, library)) ?? roots.FirstOrDefault();
    }

    // ---------------------------------------------------------------- http

    private async Task<JsonNode?> GetAsync(ArrApp app, string relative)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, app.Url.TrimEnd('/') + relative);
        request.Headers.Add("X-Api-Key", app.Key);

        using var response = await _http.SendAsync(request);

        response.EnsureSuccessStatusCode();

        return JsonNode.Parse(await response.Content.ReadAsStringAsync());
    }

    private async Task<string?> SendAsync(ArrApp app, HttpMethod method, string relative, JsonNode body)
    {
        using var request = new HttpRequestMessage(method, app.Url.TrimEnd('/') + relative);
        request.Headers.Add("X-Api-Key", app.Key);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        using var response = await _http.SendAsync(request);

        return response.IsSuccessStatusCode
            ? null
            : $"{app.Name} answered {(int)response.StatusCode}: {Shorten(await response.Content.ReadAsStringAsync())}";
    }

    private async Task<JsonNode?> SeerrGetAsync(SimplifiarrSettings settings, string relative)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, settings.SeerrUrl.TrimEnd('/') + relative);
        request.Headers.Add("X-Api-Key", settings.SeerrApiKey);

        using var response = await _http.SendAsync(request);

        response.EnsureSuccessStatusCode();

        return JsonNode.Parse(await response.Content.ReadAsStringAsync());
    }

    private async Task<string?> SeerrSendAsync(SimplifiarrSettings settings, HttpMethod method, string relative, JsonNode body)
    {
        using var request = new HttpRequestMessage(method, settings.SeerrUrl.TrimEnd('/') + relative);
        request.Headers.Add("X-Api-Key", settings.SeerrApiKey);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        using var response = await _http.SendAsync(request);

        return response.IsSuccessStatusCode
            ? null
            : $"Seerr answered {(int)response.StatusCode}: {Shorten(await response.Content.ReadAsStringAsync())}";
    }

    // ------------------------------------------------------------- helpers

    private static string Key(string kind) => kind == StorageKinds.Tv ? "tv" : "movies";

    private static bool EachDriveHasDownloads(SimplifiarrSettings settings) =>
        string.IsNullOrWhiteSpace(settings.DownloadsDrive);

    // The downloads folder set in Settings for this kind on a drive.
    private static string? DownloadsFolderOn(SimplifiarrSettings settings, string kind, string drive) =>
        settings.DriveProfiles
            .Where(profile => profile.Enabled)
            .Select(profile => kind == StorageKinds.Tv ? profile.TvDownloads : profile.MovieDownloads)
            .FirstOrDefault(folder => SameDrive(folder, drive));

    private static string? DownloadsFolder(SimplifiarrSettings settings) =>
        DownloadsProfile(settings) is { DownloadPath.Length: > 0 } profile ? profile.DownloadPath : null;

    private static string? LibraryOn(SimplifiarrSettings settings, string kind) =>
        DownloadsProfile(settings) is { } profile
            ? kind == StorageKinds.Tv
                ? NullIfBlank(profile.TvLibraryPath)
                : NullIfBlank(profile.MovieLibraryPath)
            : null;

    private static DriveProfile? DownloadsProfile(SimplifiarrSettings settings) =>
        settings.DriveProfiles.FirstOrDefault(profile =>
            profile.Enabled && string.Equals(profile.Name, settings.DownloadsDrive, StringComparison.OrdinalIgnoreCase));

    private static string Quoted(IEnumerable<string> names) =>
        string.Join(", ", names.Select(name => $"\"{name}\""));

    private static string? NullIfBlank(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>"C:\" for any path on drive C.</summary>
    public static string RootOf(string path)
    {
        try
        {
            return (Path.GetPathRoot(Path.GetFullPath(path.Replace('/', '\\'))) ?? path).ToUpperInvariant();
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private static bool SameDrive(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) &&
        string.Equals(RootOf(a), RootOf(b), StringComparison.OrdinalIgnoreCase);

    private static bool SamePath(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(path.Replace('/', '\\'));

    private static string Shorten(string text) =>
        text.Length <= 300 ? text : text[..300] + "...";
}
