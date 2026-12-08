using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

[TestClass]
public class SettingsServiceTests : TempFolderTest
{
    private string SettingsPath => Path.Combine(Folder, "settings.json");

    [TestMethod]
    public async Task Advanced_tools_are_hidden_on_a_new_install_but_kept_on_an_old_one()
    {
        Assert.IsFalse((await new SettingsService(SettingsPath).GetSettingsAsync()).ShowAdvancedTools, "A new install starts simple.");

        var old = Path.Combine(Folder, "old", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
        File.WriteAllText(old, """{ "MusicConvertOutputFolder": "M:\\Out" }""");

        Assert.IsTrue((await new SettingsService(old).GetSettingsAsync()).ShowAdvancedTools, "An update hides nothing.");
    }

    [TestMethod]
    public async Task Each_caller_gets_its_own_copy()
    {
        var service = new SettingsService(SettingsPath);
        await service.SaveSettingsAsync(new SimplifiarrSettings { MusicConvertOutputFolder = "M:\\Out" });

        var first = await service.GetSettingsAsync();
        first.MusicConvertOutputFolder = "changed, not saved";

        Assert.AreEqual("M:\\Out", (await service.GetSettingsAsync()).MusicConvertOutputFolder);
    }

    [TestMethod]
    public async Task An_update_keeps_what_was_saved_elsewhere_since()
    {
        var service = new SettingsService(SettingsPath);
        await service.SaveSettingsAsync(new SimplifiarrSettings());

        // A page opens, then another page saves a change.
        var openedEarlier = await service.GetSettingsAsync();
        await service.UpdateAsync(settings => settings.MetadataNoticeHidden = true);

        // The first page saves only what it changes.
        var output = "M:\\Pier";
        await service.UpdateAsync(settings => settings.MusicConvertOutputFolder = output);

        var now = await service.GetSettingsAsync();

        Assert.IsTrue(now.MetadataNoticeHidden);
        Assert.AreEqual(output, now.MusicConvertOutputFolder);
        Assert.IsFalse(openedEarlier.MetadataNoticeHidden);
    }

    [TestMethod]
    public async Task A_change_made_on_disk_is_seen()
    {
        var service = new SettingsService(SettingsPath);
        await service.SaveSettingsAsync(new SimplifiarrSettings());
        await service.GetSettingsAsync();

        var edited = new SimplifiarrSettings { MusicConvertOutputFolder = "M:\\By hand" };
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(edited));
        File.SetLastWriteTimeUtc(SettingsPath, DateTime.UtcNow.AddMinutes(1));

        Assert.AreEqual("M:\\By hand", (await service.GetSettingsAsync()).MusicConvertOutputFolder);
    }

    [TestMethod]
    public async Task Settings_locked_for_a_moment_are_never_swapped_for_the_defaults()
    {
        var service = new SettingsService(SettingsPath);
        await service.SaveSettingsAsync(new SimplifiarrSettings { MusicConvertOutputFolder = "M:\\Real" });
        await service.GetSettingsAsync();

        // Something holds the file without sharing it, and it has changed.
        File.SetLastWriteTimeUtc(SettingsPath, DateTime.UtcNow.AddMinutes(1));

        using (new FileStream(SettingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.AreEqual("M:\\Real", (await service.GetSettingsAsync()).MusicConvertOutputFolder);
        }
    }

    [TestMethod]
    public async Task Unreadable_settings_with_nothing_read_before_throw_rather_than_hand_out_defaults()
    {
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new SimplifiarrSettings()));
        var service = new SettingsService(SettingsPath);

        using (new FileStream(SettingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsExactlyAsync<IOException>(() => service.GetSettingsAsync());
        }
    }

    [TestMethod]
    public async Task A_broken_settings_file_is_kept_to_one_side()
    {
        File.WriteAllText(SettingsPath, "{ not settings");
        var service = new SettingsService(SettingsPath);

        var settings = await service.GetSettingsAsync();

        Assert.IsEmpty(settings.DriveProfiles);
        Assert.HasCount(1, Directory.GetFiles(Folder, "settings.json.unreadable-*"));
    }
}

[TestClass]
public class HistoryServiceTests : TempFolderTest
{
    private string HistoryFile => Path.Combine(Folder, "History", "history.json");

    private HistoryService NewService() =>
        new(new DriveSettings(new SimplifiarrSettings { HistoryPath = HistoryFile }));

    private static HistoryRecord Record(string name) =>
        new() { ActionType = HistoryActionType.PromotionSucceeded, FileName = name, Success = true, SizeBytes = 10 };

    [TestMethod]
    public async Task Records_are_kept_and_read_back_in_order()
    {
        var service = NewService();

        await service.AddRecordAsync(Record("Low Tide.mkv"));
        await service.AddRecordAsync(Record("Harbour Lights.mkv"));

        var again = await NewService().GetHistoryAsync();

        CollectionAssert.AreEqual(new[] { "Low Tide.mkv", "Harbour Lights.mkv" }, again.Select(record => record.FileName).ToArray());
    }

    [TestMethod]
    public async Task The_old_history_is_brought_across_and_left_as_it_was()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(HistoryFile)!);
        JsonFileStore.Save(HistoryFile, new List<HistoryRecord> { Record("Pier.mkv") }, indented: true);
        var before = File.ReadAllText(HistoryFile);

        var service = NewService();
        await service.AddRecordAsync(Record("Gulls.mkv"));

        CollectionAssert.AreEqual(new[] { "Pier.mkv", "Gulls.mkv" }, (await NewService().GetHistoryAsync()).Select(record => record.FileName).ToArray());
        Assert.AreEqual(before, File.ReadAllText(HistoryFile));
    }

    [TestMethod]
    public async Task An_old_history_that_cant_be_read_is_never_replaced_by_an_empty_one()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(HistoryFile)!);
        JsonFileStore.Save(HistoryFile, new List<HistoryRecord> { Record("Pier.mkv") });

        using (new FileStream(HistoryFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsExactlyAsync<IOException>(() => NewService().AddRecordAsync(Record("Gulls.mkv")));
        }

        Assert.IsFalse(File.Exists(HistoryService.JournalPathFor(HistoryFile)));
        Assert.HasCount(1, await NewService().GetHistoryAsync());
    }

    [TestMethod]
    public async Task A_line_cut_short_by_a_crash_is_skipped_and_the_next_record_still_lands()
    {
        var service = NewService();
        await service.AddRecordAsync(Record("Low Tide.mkv"));

        File.AppendAllText(HistoryService.JournalPathFor(HistoryFile), "{\"FileName\":\"Half");

        await NewService().AddRecordAsync(Record("Night Pier.mkv"));

        CollectionAssert.AreEqual(new[] { "Low Tide.mkv", "Night Pier.mkv" }, (await NewService().GetHistoryAsync()).Select(record => record.FileName).ToArray());
    }

    [TestMethod]
    public async Task Clearing_empties_it_and_doesnt_bring_the_old_file_back()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(HistoryFile)!);
        JsonFileStore.Save(HistoryFile, new List<HistoryRecord> { Record("Pier.mkv") });

        var service = NewService();
        await service.ClearHistoryAsync();

        Assert.IsEmpty(await service.GetHistoryAsync());
        Assert.IsEmpty(await NewService().GetHistoryAsync());
    }

    [TestMethod]
    public async Task Many_records_added_at_once_are_all_kept()
    {
        var service = NewService();

        await Task.WhenAll(Enumerable.Range(1, 40).Select(number => service.AddRecordAsync(Record($"Track {number}.flac"))));

        Assert.HasCount(40, await NewService().GetHistoryAsync());
    }
}

[TestClass]
public class JsonFileStoreSharingTests : TempFolderTest
{
    [TestMethod]
    public async Task Saving_waits_out_a_read_that_holds_the_file_for_a_moment()
    {
        var path = Path.Combine(Folder, "items.json");
        JsonFileStore.Save(path, new List<string> { "a" });

        var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var letGo = Task.Delay(120).ContinueWith(_ => reader.Dispose());

        Assert.IsTrue(JsonFileStore.Save(path, new List<string> { "b" }));
        await letGo;

        CollectionAssert.AreEqual(new List<string> { "b" }, JsonFileStore.Load<List<string>>(path));
    }

    [TestMethod]
    public void A_file_that_cant_be_read_is_told_apart_from_a_missing_one()
    {
        var path = Path.Combine(Folder, "items.json");
        JsonFileStore.Save(path, new List<string> { "a" });

        Assert.IsTrue(JsonFileStore.TryLoad<List<string>>(Path.Combine(Folder, "missing.json"), out var missing));
        Assert.IsNull(missing);

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.IsFalse(JsonFileStore.TryLoad<List<string>>(path, out _));
        }
    }
}
