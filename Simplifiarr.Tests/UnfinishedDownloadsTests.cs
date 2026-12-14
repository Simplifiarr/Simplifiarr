using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

[TestClass]
public class UnfinishedDownloadsTests
{
    private static TorrentRecord Torrent(string contentPath, double progress, TorrentStatus status) =>
        new() { Name = Path.GetFileName(contentPath), ContentPath = contentPath, Progress = progress, Status = status };

    [TestMethod]
    public void Files_in_a_torrent_that_is_still_downloading_are_unfinished()
    {
        var unfinished = UnfinishedDownloads.From(
        [
            Torrent(@"X:\dl\Show.S01.1080p", 0.5, TorrentStatus.Downloading),
            Torrent(@"X:\dl\Film.2001.mkv", 1, TorrentStatus.Seeding)
        ]);

        Assert.IsTrue(unfinished.Contains(@"X:\dl\Show.S01.1080p\Show.S01E01.mkv"));
        Assert.IsFalse(unfinished.Contains(@"X:\dl\Film.2001.mkv"));
        Assert.IsFalse(unfinished.Contains(@"X:\dl\Show.S01.1080p.Other\Show.S01E01.mkv"));
    }

    [TestMethod]
    public void A_paused_torrent_that_is_not_complete_is_unfinished()
    {
        var unfinished = UnfinishedDownloads.From([Torrent(@"X:\dl\Film.2001.mkv", 0.7, TorrentStatus.Stopped)]);

        Assert.IsTrue(unfinished.Contains(@"X:\dl\Film.2001.mkv"));
    }

    [TestMethod]
    public void A_complete_torrent_being_checked_or_moved_is_unfinished()
    {
        Assert.IsTrue(UnfinishedDownloads.IsUnfinished(Torrent(@"X:\dl\a", 1, TorrentStatus.Checking)));
        Assert.IsTrue(UnfinishedDownloads.IsUnfinished(Torrent(@"X:\dl\a", 1, TorrentStatus.Moving)));
        Assert.IsFalse(UnfinishedDownloads.IsUnfinished(Torrent(@"X:\dl\a", 1, TorrentStatus.Stopped)));
    }

    // A pack of two films still downloading: the first is whole, the second isn't.
    private static (TorrentRecord Pack, FakeTorrentClient Client) Pack(TorrentStatus status)
    {
        var pack = new TorrentRecord
        {
            TorrentHash = "abc",
            Name = "Harbour.Collection",
            SavePath = @"X:\dl\Custom",
            ContentPath = @"X:\dl\Custom\Harbour.Collection",
            Progress = 0.6,
            Status = status
        };

        var client = new FakeTorrentClient();

        client.Files["abc"] =
        [
            (new TorrentContentFile(@"Harbour.Collection\Harbour.2019\Harbour.2019.mkv", 100, 1), []),
            (new TorrentContentFile(@"Harbour.Collection\Pier.2020\Pier.2020.mkv", 100, 0.4), [])
        ];

        return (pack, client);
    }

    [TestMethod]
    public async Task A_whole_film_of_a_pack_still_downloading_isnt_held_back()
    {
        var (pack, client) = Pack(TorrentStatus.Downloading);

        var unfinished = await UnfinishedDownloads.FromAsync([pack], client);

        Assert.IsFalse(unfinished.Contains(@"X:\dl\Custom\Harbour.Collection\Harbour.2019\Harbour.2019.mkv"), "Already whole: it can be offered.");
        Assert.IsTrue(unfinished.Contains(@"X:\dl\Custom\Harbour.Collection\Pier.2020\Pier.2020.mkv"), "Still coming.");
    }

    [TestMethod]
    public async Task A_pack_being_checked_is_held_back_whole()
    {
        var (pack, client) = Pack(TorrentStatus.Checking);

        var unfinished = await UnfinishedDownloads.FromAsync([pack], client);

        Assert.IsTrue(unfinished.Contains(@"X:\dl\Custom\Harbour.Collection\Harbour.2019\Harbour.2019.mkv"));
    }

    [TestMethod]
    public void No_client_means_nothing_is_held_back()
    {
        Assert.IsFalse(UnfinishedDownloads.From(null).Contains(@"X:\dl\Film.2001.mkv"));
    }
}
