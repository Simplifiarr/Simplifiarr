using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Utilities;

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

        public List<string> Refreshed { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query;

            if (request.Method == HttpMethod.Post && path.EndsWith("/Refresh", StringComparison.Ordinal))
            {
                Refreshed.Add(path.Split('/')[^2]);

                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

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
        Assert.AreEqual("Low Tide", item["ArtistItems"]![0]!["Name"]!.GetValue<string>(), "The one Jellyfin reads a track's artists from.");
        Assert.AreEqual("Harbour Lights", item["Album"]!.GetValue<string>());
        Assert.IsTrue(item["LockData"]!.GetValue<bool>(), "Locked, so a scan doesn't read the old tags back.");

        Assert.AreEqual("Harbour Lights", jellyfin.Items["album"]["Name"]!.GetValue<string>(), "The album's own name too.");
        Assert.IsTrue(jellyfin.Items["album"]["LockData"]!.GetValue<bool>());

        Assert.AreEqual("Pier", target.Read(track).Title, "Read as Jellyfin shows it, so it isn't proposed again.");
    }

    [TestMethod]
    public async Task A_fix_goes_with_a_track_that_is_moved()
    {
        var (target, _, _, track) = Make();
        await target.WriteAsync([(track, Fixed(target.Read(track)), Parts)], SeedingCheck.From(null));

        var moved = Path.Combine(Folder, "Low Tide", "Harbour Lights (2001)", "01 Pier.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(track, moved);
        target.Moved([(track, moved)]);

        Assert.AreEqual("Harbour Lights", target.Read(moved).Album, "Otherwise the next scan reads the old tags and wants it moved back.");
    }

    [TestMethod]
    public async Task A_fix_left_behind_by_an_earlier_move_is_found_again()
    {
        var (target, _, _, track) = Make();
        await target.WriteAsync([(track, Fixed(target.Read(track)), Parts)], SeedingCheck.From(null));

        var moved = Path.Combine(Folder, "Low Tide", "Harbour Lights (2001)", "01 Pier.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(track, moved);

        Assert.AreEqual("harbour lights", target.Read(moved).Album, "Lost until it's found.");

        var found = target.Reattach([new FileInfo(moved)]);

        Assert.AreEqual(1, found);
        Assert.AreEqual("Harbour Lights", target.Read(moved).Album);
        Assert.IsTrue(File.Exists(Path.Combine(Folder, MusicTagTarget.FileName + ".before-reattach")), "Copied aside first.");
        Assert.AreEqual(0, target.Reattach([new FileInfo(moved)]), "Nothing left to find.");
    }

    [TestMethod]
    public async Task A_fix_isnt_found_again_where_two_files_could_be_it()
    {
        var (target, _, _, track) = Make();
        await target.WriteAsync([(track, Fixed(target.Read(track)), Parts)], SeedingCheck.From(null));

        var bytes = File.ReadAllBytes(track);
        var time = File.GetLastWriteTimeUtc(track);
        File.Delete(track);

        var copies = new[] { Path.Combine(Folder, "Gulls", "01 Pier.flac"), Path.Combine(Folder, "Night Pier", "01 Pier.flac") };

        foreach (var copy in copies)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.WriteAllBytes(copy, bytes);
            File.SetLastWriteTimeUtc(copy, time);
        }

        Assert.AreEqual(0, target.Reattach(copies.Select(copy => new FileInfo(copy))));
    }

    [TestMethod]
    public async Task Two_different_fixes_left_behind_for_one_track_are_left_alone()
    {
        var (target, _, _, track) = Make();
        await target.WriteAsync([(track, Fixed(target.Read(track)), Parts)], SeedingCheck.From(null));

        var second = Path.Combine(Folder, "Gulls", "01 Pier.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        File.Move(track, second);

        var other = target.Read(second);
        other.Album = "Night Pier";
        await target.WriteAsync([(second, other, MusicTagParts.Album)], SeedingCheck.From(null));

        var third = Path.Combine(Folder, "Night Pier", "01 Pier.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(third)!);
        File.Move(second, third);

        Assert.AreEqual(0, target.Reattach([new FileInfo(third)]), "Nothing says which was sent last.");
    }

    [TestMethod]
    public void A_colon_in_an_album_becomes_a_dash_as_Lidarr_writes_it()
    {
        Assert.AreEqual("Harbour Lights - Live at the Pier (2001)", MusicAnalyzer.AlbumFolderName("Harbour Lights: Live at the Pier", "2001"));
        Assert.AreEqual("Pier-Gulls", MusicAnalyzer.SafeName("Pier:Gulls"));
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
    public async Task SwitchingToFilesKeepsWhatJellyfinWasSentAndUnlocksIt()
    {
        if (FfprobeLocator.FindFfmpeg() is not { } ffmpeg)
        {
            Assert.Inconclusive("ffmpeg isn't installed here.");
            return;
        }

        var (target, jellyfin, settings, track) = Make();

        using (var make = System.Diagnostics.Process.Start(ffmpeg, ["-v", "error", "-y", "-f", "lavfi", "-i", "sine=duration=1", "-metadata", "title=pier", "-metadata", "artist=low tide", track]))
        {
            await make.WaitForExitAsync();
        }

        var tags = target.Read(track).Copy();
        tags.Title = "Pier";
        await target.WriteAsync([(track, tags, MusicTagParts.Title)], SeedingCheck.From(null));

        Assert.IsTrue(jellyfin.Items["track"]["LockData"]!.GetValue<bool>());

        // Another fix, of something else, once fixes go into the files.
        settings.Settings.MusicTagsInFiles = true;
        tags = target.Read(track).Copy();
        tags.Artist = "Low Tide";

        Assert.IsEmpty(await target.WriteAsync([(track, tags, MusicTagParts.Artist)], SeedingCheck.From(null)));

        var file = MusicTagReader.Read(track);
        Assert.AreEqual("Pier", file.Title, "The earlier fix isn't lost.");
        Assert.AreEqual("Low Tide", file.Artist);
        Assert.IsFalse(jellyfin.Items["track"]["LockData"]!.GetValue<bool>(), "Jellyfin follows the file again.");
        Assert.IsFalse(jellyfin.Items["album"]["LockData"]!.GetValue<bool>());
        Assert.IsEmpty(target.Saved());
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
    public async Task A_track_moved_into_a_locked_album_gets_it_unlocked_once_Jellyfin_has_it()
    {
        var (target, jellyfin, settings, track) = Make();
        settings.Settings.MusicTagsInFiles = true;
        jellyfin.Items["album"]["LockData"] = true;

        var moved = Path.Combine(Folder, "Low Tide", "Harbour Lights", "CD 01", "01 Pier.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(track, moved);
        target.Moved([(track, moved)]);

        // Not scanned yet: it waits.
        jellyfin.HasTrack = false;
        await target.SendPendingAsync();
        Assert.IsTrue(jellyfin.Items["album"]["LockData"]!.GetValue<bool>());

        jellyfin.HasTrack = true;
        jellyfin.Items["track"]["Path"] = moved;
        await target.SendPendingAsync();

        Assert.IsFalse(jellyfin.Items["album"]["LockData"]!.GetValue<bool>(), "A locked album keeps Jellyfin from reading the track: it would show by its file name.");
        CollectionAssert.AreEqual(new[] { "album" }, jellyfin.Refreshed, "Looked at again now, not at some later scan.");

        var posts = jellyfin.Posts;
        await target.SendPendingAsync();
        Assert.AreEqual(posts, jellyfin.Posts, "Done once.");
    }

    [TestMethod]
    public async Task Writing_into_the_files_unlocks_a_track_and_album_left_locked_before()
    {
        if (FfprobeLocator.FindFfmpeg() is not { } ffmpeg)
        {
            Assert.Inconclusive("ffmpeg isn't installed here.");
            return;
        }

        var (target, jellyfin, settings, track) = Make();

        using (var make = System.Diagnostics.Process.Start(ffmpeg, ["-v", "error", "-y", "-f", "lavfi", "-i", "sine=duration=1", "-metadata", "title=pier", "-metadata", "artist=low tide", track]))
        {
            await make.WaitForExitAsync();
        }

        settings.Settings.MusicTagsInFiles = true;
        jellyfin.Items["album"]["LockData"] = true;
        jellyfin.Items["track"]["LockData"] = true;

        Assert.IsEmpty(await target.WriteAsync([(track, Fixed(target.Read(track)), Parts)], SeedingCheck.From(null)));

        Assert.AreEqual("Pier", MusicTagReader.Read(track).Title);
        Assert.IsFalse(jellyfin.Items["track"]["LockData"]!.GetValue<bool>(), "Or Jellyfin never shows what's in the file.");
        Assert.IsFalse(jellyfin.Items["album"]["LockData"]!.GetValue<bool>());
        Assert.AreEqual("pier", jellyfin.Items["track"]["Name"]!.GetValue<string>(), "Only unlocked: Jellyfin reads the name from the file itself.");
    }

    [TestMethod]
    public async Task A_moved_track_that_is_gone_again_is_forgotten()
    {
        var (target, jellyfin, settings, track) = Make();
        settings.Settings.MusicTagsInFiles = true;

        var moved = Path.Combine(Folder, "Low Tide", "Harbour Lights", "CD 01", "01 Pier.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(track, moved);
        target.Moved([(track, moved), (track + ".jpg", moved + ".jpg")]);
        File.Delete(moved);

        await target.SendPendingAsync();

        Assert.AreEqual(0, jellyfin.Posts);
        Assert.AreEqual("{}", File.ReadAllText(Path.Combine(Folder, MusicTagTarget.FileName)).Trim());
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
