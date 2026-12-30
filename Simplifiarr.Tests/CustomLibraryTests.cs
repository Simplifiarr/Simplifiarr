using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

/// <summary>Settings with custom libraries, behaving like the real settings service.</summary>
internal sealed class CustomLibrarySettings(SimplifiarrSettings settings) : ISettingsService
{
    public SimplifiarrSettings Settings { get; } = settings;

    public Task<SimplifiarrSettings> GetSettingsAsync() => Task.FromResult(Settings);

    public Task<List<DriveProfile>> GetEnabledDriveProfilesAsync() =>
        Task.FromResult(Settings.ScanProfiles().Where(profile => profile.Enabled).ToList());

    public Task SaveSettingsAsync(SimplifiarrSettings settings) => Task.CompletedTask;
}

[TestClass]
public class CustomLibraryTests : TempFolderTest
{
    private static readonly CustomLibrary Holiday = new() { Id = "holiday", Name = "Holiday", Kind = CustomLibraryKind.Movies };
    private static readonly CustomLibrary Clips = new() { Id = "clips", Name = "Music videos", Kind = CustomLibraryKind.Videos };

    private SimplifiarrSettings Settings()
    {
        var drive = new DriveProfile
        {
            Name = "X Drive",
            DriveRoot = Folder,
            DownloadPath = Path.Combine(Folder, "Torrents"),
            MovieLibraryPath = Path.Combine(Folder, "Movies"),
            TvLibraryPath = Path.Combine(Folder, "TV"),
            CustomFolders =
            {
                ["holiday"] = new CustomLibraryFolders { LibraryPath = Path.Combine(Folder, "Holiday"), DownloadPath = Path.Combine(Folder, "Torrents", "Holiday") },
                ["clips"] = new CustomLibraryFolders { LibraryPath = Path.Combine(Folder, "Music Videos"), DownloadPath = Path.Combine(Folder, "Torrents", "Clips") }
            }
        };

        foreach (var path in new[] { drive.DownloadPath, drive.MovieLibraryPath, drive.TvLibraryPath }.Concat(drive.CustomFolders.Values.SelectMany(folders => new[] { folders.LibraryPath, folders.DownloadPath })))
        {
            Directory.CreateDirectory(path);
        }

        return new SimplifiarrSettings { DriveProfiles = [drive], CustomLibraries = [Holiday, Clips] };
    }

    [TestMethod]
    public void Each_custom_library_on_a_drive_becomes_an_entry_of_its_kind_and_only_its_folders_are_saved()
    {
        var settings = Settings();

        settings.CustomLibraries.Add(new CustomLibrary { Id = "unused", Name = "YouTube", Kind = CustomLibraryKind.Videos });

        var all = settings.ScanProfiles();

        Assert.HasCount(3, all, "The drive, plus Holiday and Music videos; YouTube has no folder here.");

        var holiday = all.Single(profile => profile.Name == "X Drive · Holiday");

        Assert.IsTrue(holiday.IsCustomLibrary);
        Assert.AreEqual("X Drive", holiday.ParentName);
        Assert.AreEqual(Path.Combine(Folder, "Holiday"), holiday.MovieLibraryPath);
        Assert.AreEqual(string.Empty, holiday.TvLibraryPath);
        Assert.AreEqual(Path.Combine(Folder, "Torrents", "Holiday"), holiday.MovieDownloads);

        var clips = all.Single(profile => profile.Name == "X Drive · Music videos");

        Assert.AreEqual(Path.Combine(Folder, "Music Videos"), clips.VideoLibraryPath);
        Assert.AreEqual(string.Empty, clips.MovieLibraryPath);

        var json = JsonSerializer.Serialize(settings);

        Assert.DoesNotContain("IsCustomLibrary", json, "The made-up entries are never saved.");
        Assert.HasCount(1, JsonSerializer.Deserialize<SimplifiarrSettings>(json)!.DriveProfiles);
        StringAssert.Contains(json, "Music Videos");
    }

    [TestMethod]
    public void A_new_drive_gets_every_folder_filled_in_custom_libraries_too()
    {
        var drive = DriveSetup.NewDrive(@"Q:\", [Holiday, Clips, new CustomLibrary { Id = "odd", Name = "What?Ifs" }]);

        Assert.AreEqual("Q Drive", drive.Name);
        Assert.AreEqual(@"Q:\", drive.DriveRoot);
        Assert.AreEqual(@"Q:\Torrents", drive.DownloadPath);
        Assert.AreEqual(@"Q:\Torrents\SeedOnly", drive.SeedOnlyPath);
        Assert.AreEqual(@"Q:\Movies", drive.MovieLibraryPath);
        Assert.AreEqual(@"Q:\Torrents\Music", drive.MusicDownloadPath);
        Assert.AreEqual(string.Empty, drive.MovieDownloadPath, "Movies are found in the main downloads folder.");
        Assert.AreEqual(@"Q:\Holiday", drive.CustomFolders["holiday"].LibraryPath);
        Assert.AreEqual(@"Q:\Torrents\Music videos", drive.CustomFolders["clips"].DownloadPath);
        Assert.AreEqual(@"Q:\WhatIfs", drive.CustomFolders["odd"].LibraryPath, "Characters a folder can't have are left out.");

        Assert.HasCount(17, DriveSetup.FoldersOf(drive).ToList(), "11 standard folders, and 2 for each custom library.");
    }

    [TestMethod]
    public void A_drives_missing_folders_can_all_be_made_downloads_included()
    {
        var torrents = Path.Combine(Folder, "Torrents");
        var movies = Path.Combine(Folder, "Movies");
        Directory.CreateDirectory(movies);

        var drive = new DriveProfile { DownloadPath = torrents, MovieLibraryPath = movies, TvLibraryPath = "TV" };
        drive.MovieDownloadPath = DriveSetup.OwnDownloads(drive, "Movies")!;

        CollectionAssert.AreEqual(
            new[] { torrents, Path.Combine(torrents, "Movies") },
            DriveSetup.MissingFolders(drive),
            "Not the one that's there, nor one without a full path.");

        foreach (var folder in DriveSetup.MissingFolders(drive))
        {
            Assert.IsNull(DriveSetup.Create(folder));
        }

        Assert.IsTrue(Directory.Exists(Path.Combine(torrents, "Movies")));
        Assert.IsEmpty(DriveSetup.MissingFolders(drive));
        Assert.IsNull(DriveSetup.OwnDownloads(new DriveProfile(), "Movies"), "Nothing to put it in without a main downloads folder.");
    }

    [TestMethod]
    public void A_folder_that_cant_be_made_says_why()
    {
        var file = WriteFile("Torrents");

        Assert.IsNotNull(DriveSetup.Create(Path.Combine(file, "Movies")));
    }

    [TestMethod]
    public void Pages_list_the_real_drives_and_a_drives_scan_covers_its_custom_libraries()
    {
        var settings = Settings();

        settings.DriveProfiles.Add(new DriveProfile { Name = "Y Drive", DriveRoot = Folder });

        CollectionAssert.AreEquivalent(new[] { "Y Drive" }, settings.ProfilesFor("Y Drive").Select(profile => profile.Name).ToList(), "A drive without custom folders is just itself.");

        CollectionAssert.AreEquivalent(
            new[] { "X Drive", "X Drive · Holiday", "X Drive · Music videos" },
            settings.ProfilesFor("X Drive").Select(profile => profile.Name).ToList());

        Assert.AreEqual("X Drive", SimplifiarrSettings.DriveOf(settings.ProfilesFor("X Drive").Single(profile => profile.IsCustomLibrary && profile.Name.EndsWith("Holiday"))));
    }

    [TestMethod]
    public async Task A_download_in_a_custom_librarys_folder_goes_to_that_library_not_the_drives_movies()
    {
        var settings = Settings();
        var resolver = new LibraryTargetResolver(new CustomLibrarySettings(settings), new FileScannerService());

        var release = new ParsedRelease { NormalizedTitle = "Snow Lantern", Year = 1983 };

        var holiday = await resolver.ResolveAsync(release, Path.Combine(Folder, "Torrents", "Holiday", "Snow.Lantern.1983.mkv"));
        var ordinary = await resolver.ResolveAsync(release, Path.Combine(Folder, "Torrents", "Snow.Lantern.1983.mkv"));

        StringAssert.StartsWith(holiday.TargetFilePath, Path.Combine(Folder, "Holiday"));
        StringAssert.StartsWith(ordinary.TargetFilePath, Path.Combine(Folder, "Movies"));
    }

    [TestMethod]
    public async Task A_plain_video_is_offered_for_its_library_keeping_its_folder_and_not_again_once_linked()
    {
        var settings = Settings();
        var service = Promotion(settings);

        var channel = Path.Combine(Folder, "Torrents", "Clips", "Some Channel");
        Directory.CreateDirectory(channel);
        var video = Path.Combine(channel, "A Song (Live).mp4");
        File.WriteAllText(video, "video");

        var found = await service.ScanAsync(MediaType.Video);

        var candidate = found.Single();

        Assert.AreEqual(Path.Combine(Folder, "Music Videos", "Some Channel", "A Song (Live).mp4"), candidate.Plan?.TargetFilePath);

        Directory.CreateDirectory(Path.Combine(Folder, "Music Videos", "Elsewhere"));
        Assert.IsNull(NativeHardlinks.CreateHardlink(video, Path.Combine(Folder, "Music Videos", "Elsewhere", "renamed.mp4")));

        Assert.IsEmpty(await service.ScanAsync(MediaType.Video), "Already linked into the library, under another name.");
    }

    private static MediaPromotionService Promotion(SimplifiarrSettings settings)
    {
        var service = new CustomLibrarySettings(settings);
        var catalog = new MediaCatalogService();

        return new MediaPromotionService(
            service,
            new FileInventoryCacheService(new FileScannerService()),
            catalog,
            new MediaCatalogPopulationService(catalog, new ReleaseParser(), new FfprobeMediaMetadataExtractor(service)),
            new IgnoredItemsService());
    }
}
