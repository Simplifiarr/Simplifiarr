using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

[TestClass]
public class MusicConvertSeedingTests : TempFolderTest
{
    private MusicConvertService Service(FakeTorrentClient client) =>
        new(new FakeQuarantine(), new HistoryService(new DriveSettings(new SimplifiarrSettings())), client);

    private string Write(string relative)
    {
        var path = Path.Combine(Folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "music");
        return path;
    }

    [TestMethod]
    public async Task A_track_a_torrent_is_seeding_cannot_be_replaced_and_others_can()
    {
        var seeded = Write(@"music\Some Artist\Album One\01 First.flac");
        var plain = Write(@"music\Some Artist\Album One\02 Second.flac");
        var leftover = Write(@"music\Some Artist\Album Two\01 Third.flac");

        var torrentFolder = Path.Combine(Folder, "downloads", "Some Artist - Album One");
        Directory.CreateDirectory(torrentFolder);
        Assert.IsNull(NativeHardlinks.CreateHardlink(seeded, Path.Combine(torrentFolder, "01 First.flac")));

        // Hardlinked too, but no torrent uses the other name.
        Directory.CreateDirectory(Path.Combine(Folder, "old"));
        Assert.IsNull(NativeHardlinks.CreateHardlink(leftover, Path.Combine(Folder, "old", "01 Third.flac")));

        var client = new FakeTorrentClient();
        client.Torrents.Add(new TorrentRecord { Name = "Some Artist - Album One", ContentPath = torrentFolder, Progress = 1, Status = TorrentStatus.Seeding });

        var blocked = await Service(client).CannotReplaceAsync([seeded, plain, leftover]);

        Assert.HasCount(1, blocked);
        Assert.Contains(seeded, blocked);
    }

    [TestMethod]
    public async Task A_hardlinked_track_counts_as_seeding_when_the_client_cannot_be_asked()
    {
        var track = Write(@"music\Some Artist\Album One\01 First.flac");
        Directory.CreateDirectory(Path.Combine(Folder, "downloads"));
        Assert.IsNull(NativeHardlinks.CreateHardlink(track, Path.Combine(Folder, "downloads", "01 First.flac")));

        var blocked = await Service(new FakeTorrentClient { IsReachable = false }).CannotReplaceAsync([track]);

        Assert.Contains(track, blocked);
    }
}
