using System.Net;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;

namespace Simplifiarr.Tests;

[TestClass]
public class EpisodeVersionTests : TempFolderTest
{
    private sealed class Server(List<string> asked) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            asked.Add(request.RequestUri!.AbsolutePath);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"Version":"10.11.5"}""") });
        }
    }

    private readonly MatchingSonarr _sonarr = new();
    private readonly FakeTorrentClient _torrents = new();
    private readonly List<string> _jellyfin = [];
    private HistoryService _history = default!;
    private EpisodeVersionService _service = default!;
    private string _show = string.Empty;

    [TestInitialize]
    public void Build()
    {
        var settings = new DriveSettings(new SimplifiarrSettings { SonarrUrl = "http://sonarr.test", SonarrApiKey = "key", JellyfinUrl = "http://jellyfin.test", JellyfinApiKey = "key" });

        _history = new HistoryService(settings);
        _service = new EpisodeVersionService(new SonarrMatchClient(new HttpClient(_sonarr), settings), settings, _torrents, new JellyfinClient(new HttpClient(new Server(_jellyfin)), settings), _history);
        _show = _sonarr.Folder = Path.Combine(Folder, "TV", "Tide Tables");
    }

    private void Tracked(int number, string title, string file)
    {
        _sonarr.Add(number, title, file);
        Put(file, "web");
    }

    private void Put(string file, string text = "copy")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_show, file))!);
        File.WriteAllText(Path.Combine(_show, file), text);
    }

    private string[] Files() =>
        [.. Directory.EnumerateFileSystemEntries(_show, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(_show, path).Replace('\\', '/')).Order(StringComparer.Ordinal)];

    private async Task<string[]> NewNamesAsync() =>
        [.. (await _service.FindAsync()).Seasons.SelectMany(season => season.Moves).Select(move => Path.GetRelativePath(_show, move.NewPath).Replace('\\', '/'))];

    [TestMethod]
    public async Task Copies_in_another_season_folder_come_next_to_sonarrs_file_and_can_go_back()
    {
        Tracked(3, "The Lighthouse", "Season 1/Tide Tables - S01E03 - The Lighthouse WEBRip-1080p.mkv");
        Tracked(4, "Salt Marsh", "Season 1/Tide Tables - S01E04 - Salt Marsh WEBRip-1080p.mkv");
        Put("Season 01/Tide.Tables.S01E03.The.Lighthouse - DVD.avi", "dvd");
        Put("Season 01/Tide.Tables.S01E03.The.Lighthouse - DVD.en.srt");
        Put("Season 01/Tide.Tables.S01E03.The.Lighthouse - DVD.nfo", "nfo");
        Put("Season 01/Tide.Tables.S01E04.Salt.Marsh - DVD.avi", "dvd");
        var before = Files();

        var found = await _service.FindAsync();

        Assert.AreEqual("10.11.5", found.JellyfinVersion);
        Assert.IsFalse(found.JellyfinMerges);
        CollectionAssert.AreEqual(before, Files(), "Looking changes nothing.");

        var outcome = await _service.FixAsync(found.Seasons.Single());

        Assert.IsTrue(outcome.Succeeded, outcome.Message);
        CollectionAssert.AreEqual(
            new[]
            {
                "Season 1",
                "Season 1/Tide Tables - S01E03 - The Lighthouse - DVD.avi",
                "Season 1/Tide Tables - S01E03 - The Lighthouse - DVD.en.srt",
                "Season 1/Tide Tables - S01E03 - The Lighthouse - DVD.nfo",
                "Season 1/Tide Tables - S01E03 - The Lighthouse WEBRip-1080p.mkv",
                "Season 1/Tide Tables - S01E04 - Salt Marsh - DVD.avi",
                "Season 1/Tide Tables - S01E04 - Salt Marsh WEBRip-1080p.mkv"
            },
            Files());
        Assert.AreEqual("web", File.ReadAllText(Path.Combine(_show, "Season 1/Tide Tables - S01E03 - The Lighthouse WEBRip-1080p.mkv")));
        Assert.IsEmpty(_sonarr.Commands);
        CollectionAssert.Contains(_jellyfin, "/Library/Media/Updated");
        Assert.IsEmpty(_service.Last!.Seasons);
        Assert.IsEmpty(await NewNamesAsync(), "Done once is done.");

        var record = (await _history.GetHistoryAsync()).Single();
        outcome = await _service.UndoAsync(record.Id);

        Assert.IsTrue(outcome.Succeeded, outcome.Message);
        CollectionAssert.AreEqual(before, Files());
        Assert.IsFalse((await _service.UndoAsync(record.Id)).Succeeded);
    }

    [TestMethod]
    public async Task Each_copy_keeps_what_tells_it_apart()
    {
        Tracked(5, "The Web", "Season 1/Tide Tables - S01E05 - The Web WEBRip-1080p.mkv");
        Put("Season 1/tide.tables.s01e05.the.web.dvdrip.x264-grp.mkv");
        Put("Season 1/Tide Tables S01E05 The Web [VHS].avi");
        Put("Season 1/Tide Tables S01E05.mp4");
        Put("Season 1/old/Tide Tables S01E05.mkv");
        Put("Season 1/Tide Tables - S01E05 - The Web - 720p.mkv");

        CollectionAssert.AreEquivalent(
            new[]
            {
                "Season 1/Tide Tables - S01E05 - The Web - dvdrip.x264-grp.mkv",
                "Season 1/Tide Tables - S01E05 - The Web - VHS.avi",
                "Season 1/Tide Tables - S01E05 - The Web - Version 3.mp4",
                "Season 1/Tide Tables - S01E05 - The Web - Version 2.mkv"
            },
            await NewNamesAsync());
    }

    [TestMethod]
    public async Task What_isnt_plainly_the_same_episode_is_left()
    {
        Tracked(3, "The Lighthouse", "Season 1/Tide Tables - S01E03 - The Lighthouse WEBRip-1080p.mkv");
        Tracked(4, "Salt Marsh", "Season 1/Tide Tables - S01E04 - Salt Marsh WEBRip-1080p.mkv");
        _sonarr.Add(9, "High Water");
        Put("Season 01/Tide Tables S01E03 Salt Marsh DVD.avi");
        Put("Season 01/Tide Tables S01E04-E05 DVD.avi");
        Put("Season 01/Tide Tables S01E04 cd1.avi");
        Put("Season 01/Tide Tables S01E09 DVD.avi");
        Put("extras/Tide Tables S01E03 DVD.avi");

        Assert.IsEmpty(await NewNamesAsync());
        Assert.HasCount(3, _service.Last!.Left, string.Join(" ", _service.Last.Left));
    }

    [TestMethod]
    public async Task Nothing_changes_for_a_seeding_copy_or_one_that_changed_since()
    {
        Tracked(3, "The Lighthouse", "Season 1/Tide Tables - S01E03 - The Lighthouse WEBRip-1080p.mkv");
        Put("Season 01/Tide Tables S01E03 DVD.avi");
        var season = (await _service.FindAsync()).Seasons.Single();
        var before = Files();

        _torrents.Torrents.Add(new TorrentRecord { ContentPath = Path.Combine(_show, "Season 01/Tide Tables S01E03 DVD.avi") });
        StringAssert.Contains((await _service.FixAsync(season)).Message, "a torrent seeds");
        CollectionAssert.AreEqual(before, Files());

        _torrents.Torrents.Clear();
        Put("Season 01/Tide Tables S01E03 VHS.avi");
        StringAssert.Contains((await _service.FixAsync(season)).Message, "has changed");
        Assert.HasCount(2, _service.Last!.Seasons.Single().Moves);
    }
}
