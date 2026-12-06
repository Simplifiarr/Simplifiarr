using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;

namespace Simplifiarr.Tests;

[TestClass]
public class MusicTagTargetTests : TempFolderTest
{
    /// <summary>Jellyfin with one album of one track, its items kept in memory.</summary>
    private sealed class FakeMusicJellyfin(string albumFolder, string trackPath) : HttpMessageHandler
    {
        public Dictionary<string, JsonObject> Items { get; } = new()
        {
            ["album"] = new JsonObject { ["Id"] = "album", ["Name"] = "harbour lights", ["Path"] = albumFolder, ["LockData"] = false },
            ["track"] = new JsonObject { ["Id"] = "track", ["Name"] = "pier", ["Path"] = trackPath, ["Album"] = "harbour lights", ["Artists"] = new JsonArray("low tide"), ["LockData"] = false }
        };

        public bool HasTrack { get; set; } = true;

        public int Posts { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query;

            string json =
                request.Method == HttpMethod.Post
                    ? Save(path.Split('/').Last(), await request.Content!.ReadAsStringAsync(cancellationToken))
                    : path == "/Users" ? """[{"Id":"admin","Policy":{"IsAdministrator":true}}]"""
                    : path.StartsWith("/Users/admin/Items/") ? Items[path.Split('/').Last()].ToJsonString()
                    : query.Contains("IncludeItemTypes=MusicAlbum") ? List(Items["album"])
                    : query.Contains("IncludeItemTypes=Audio") && HasTrack ? List(Items["track"])
                    : List();

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }

        private string Save(string id, string body)
        {
            Posts++;
            Items[id] = JsonNode.Parse(body)!.AsObject();

            return string.Empty;
        }

        private static string List(params JsonObject[] items) =>
            new JsonObject { ["Items"] = new JsonArray(items.Select(item => (JsonNode?)item.DeepClone()).ToArray()) }.ToJsonString();
    }

    private (MusicTagTarget Target, FakeMusicJellyfin Jellyfin, JellyfinSettings Settings, string Track) Make()
    {
        var album = Path.Combine(Folder, "Low Tide", "Harbour Lights");
        Directory.CreateDirectory(album);

        var track = Path.Combine(album, "01 Pier.flac");
        File.WriteAllBytes(track, MusicFileTests.Flac("TITLE=pier", "ARTIST=low tide", "ALBUM=harbour lights", "TRACKNUMBER=1"));

        var web = new FakeMusicJellyfin(album, track);
        var settings = new JellyfinSettings();

        return (new MusicTagTarget(settings, new JellyfinClient(new HttpClient(web), settings), Folder), web, settings, track);
    }

    private static MusicTags Fixed(MusicTags now)
    {
        var tags = now.Copy();
        tags.Title = "Pier";
        tags.Artist = "Low Tide";
        tags.Album = "Harbour Lights";

        return tags;
    }

    private const MusicTagParts Parts = MusicTagParts.Title | MusicTagParts.Artist | MusicTagParts.Album;

    [TestMethod]
    public async Task AFixGoesToJellyfinAndTheFileIsLeftAlone()
    {
        var (target, jellyfin, _, track) = Make();
        var before = File.ReadAllBytes(track);
        var now = target.Read(track);

        var problems = await target.WriteAsync([(track, Fixed(now), Parts)], SeedingCheck.From(null));

        Assert.IsEmpty(problems);
        CollectionAssert.AreEqual(before, File.ReadAllBytes(track), "Byte for byte the same: the torrent still matches.");

        var item = jellyfin.Items["track"];
        Assert.AreEqual("Pier", item["Name"]!.GetValue<string>());
        Assert.AreEqual("Low Tide", item["Artists"]![0]!.GetValue<string>());
        Assert.AreEqual("Harbour Lights", item["Album"]!.GetValue<string>());
        Assert.IsTrue(item["LockData"]!.GetValue<bool>(), "Locked, so a scan doesn't read the old tags back.");

        Assert.AreEqual("Harbour Lights", jellyfin.Items["album"]["Name"]!.GetValue<string>(), "The album's own name too.");
        Assert.IsTrue(jellyfin.Items["album"]["LockData"]!.GetValue<bool>());

        Assert.AreEqual("Pier", target.Read(track).Title, "Read as Jellyfin shows it, so it isn't proposed again.");
    }

    [TestMethod]
    public async Task UndoingFollowsTheFileAgain()
    {
        var (target, jellyfin, _, track) = Make();
        var now = target.Read(track);

        await target.WriteAsync([(track, Fixed(now), Parts)], SeedingCheck.From(null));

        // Undo: the old tags written back.
        var problems = await target.WriteAsync([(track, now, Parts)], SeedingCheck.From(null));

        Assert.IsEmpty(problems);
        Assert.AreEqual("pier", target.Read(track).Title);
        Assert.AreEqual("pier", jellyfin.Items["track"]["Name"]!.GetValue<string>());
        Assert.IsFalse(jellyfin.Items["track"]["LockData"]!.GetValue<bool>(), "Unlocked: Jellyfin reads the file again.");
        Assert.IsFalse(jellyfin.Items["album"]["LockData"]!.GetValue<bool>(), "No fix left in the album: it's unlocked too.");
    }

    [TestMethod]
    public async Task ATrackJellyfinHasntScannedYetIsSentLater()
    {
        var (target, jellyfin, _, track) = Make();
        jellyfin.HasTrack = false;

        var problems = await target.WriteAsync([(track, Fixed(target.Read(track)), Parts)], SeedingCheck.From(null));

        StringAssert.Contains(problems[track], "once Jellyfin has scanned it");
        Assert.AreEqual(0, jellyfin.Posts);

        jellyfin.HasTrack = true;
        await target.SendPendingAsync();

        Assert.AreEqual("Pier", jellyfin.Items["track"]["Name"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task WithTagsInFilesJellyfinIsLeftAlone()
    {
        var (target, jellyfin, settings, track) = Make();
        settings.Settings.MusicTagsInFiles = true;

        await target.WriteAsync([(track, Fixed(target.Read(track)), Parts)], SeedingCheck.From(null));

        Assert.AreEqual(0, jellyfin.Posts, "Jellyfin reads the file itself.");
    }

    [TestMethod]
    public void SeedingOnlyStopsAFixThatGoesIntoTheFile()
    {
        var tags = new MusicTags();

        Assert.IsNull(MusicTagTarget.CantWrite(true, "a.flac", tags, SeedState.Seeding));
        Assert.IsNotNull(MusicTagTarget.CantWrite(false, "a.flac", tags, SeedState.Seeding));
        Assert.IsNotNull(MusicTagTarget.CantWrite(true, "a.flac", new MusicTags { Problem = "not audio" }, SeedState.NotLinked));
    }

    [TestMethod]
    public void JellyfinsItemsGetMusicBrainzsIdsByJellyfinsNames()
    {
        var tags = new MusicTags { MbAlbumId = "rel", MbRecordingId = "rec", Genre = "Folk; Sea Shanty", Year = "2019-05-01", AlbumArtist = "Low Tide" };

        var track = JsonNode.Parse(MusicTagTarget.ForTrack("""{"ProviderIds":{"Other":"x"}}""", tags, MusicTagParts.Ids | MusicTagParts.Genre | MusicTagParts.Year))!;

        Assert.AreEqual("rel", track["ProviderIds"]!["MusicBrainzAlbum"]!.GetValue<string>());
        Assert.AreEqual("rec", track["ProviderIds"]!["MusicBrainzRecording"]!.GetValue<string>());
        Assert.AreEqual("x", track["ProviderIds"]!["Other"]!.GetValue<string>(), "Other ids are kept.");
        Assert.AreEqual(2, track["Genres"]!.AsArray().Count);
        Assert.AreEqual(2019, track["ProductionYear"]!.GetValue<int>());

        var album = JsonNode.Parse(MusicTagTarget.ForAlbum("{}", tags, MusicTagParts.Ids | MusicTagParts.AlbumArtist))!;

        Assert.IsNull(album["ProviderIds"]!["MusicBrainzRecording"], "A recording is a track's, not the album's.");
        Assert.AreEqual("Low Tide", album["AlbumArtists"]![0]!["Name"]!.GetValue<string>());
    }
}
