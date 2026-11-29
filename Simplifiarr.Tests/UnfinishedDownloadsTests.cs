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

    [TestMethod]
    public void No_client_means_nothing_is_held_back()
    {
        Assert.IsFalse(UnfinishedDownloads.From(null).Contains(@"X:\dl\Film.2001.mkv"));
    }
}
