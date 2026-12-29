using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Services.Metadata;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

[TestClass]
public class ArtistNameTests : TempFolderTest
{
    /// <summary>Jellyfin's albums, tracks and artists, kept in memory and saved the way Jellyfin does.</summary>
    private sealed class FakeArtists : HttpMessageHandler
    {
        public Dictionary<string, JsonObject> Items { get; } = [];

        public List<string> Asked { get; } = [];

        public void Add(string id, string type, string name, string path, string albumArtist, string? parent = null, string? artist = null) =>
            Items[id] = new JsonObject
            {
                ["Id"] = id, ["Type"] = type, ["Name"] = name, ["Path"] = path, ["Parent"] = parent, ["LockData"] = false,
                ["AlbumArtists"] = new JsonArray(new JsonObject { ["Name"] = albumArtist }),
                ["ArtistItems"] = new JsonArray(new JsonObject { ["Name"] = artist ?? albumArtist }),
                ["ProviderIds"] = new JsonObject { ["MusicBrainzAlbumArtist"] = "old-id" }
            };

        public string AlbumArtists(string id) =>
            string.Join("; ", Items[id]["AlbumArtists"]!.AsArray().Select(artist => artist!["Name"]!.GetValue<string>()));

        public string Artists(string id) =>
            string.Join("; ", Items[id]["ArtistItems"]!.AsArray().Select(artist => artist!["Name"]!.GetValue<string>()));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            var last = Uri.UnescapeDataString(path.Split('/')[^1]);
            var json = "{}";

            if (request.Method == HttpMethod.Post)
            {
                if (Items.ContainsKey(last))
                {
                    Items[last] = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
                }
            }
            else if (path == "/Users")
            {
                json = """[{"Id":"admin","Policy":{"IsAdministrator":true}}]""";
            }
            else if (path.StartsWith("/Artists/", StringComparison.Ordinal))
            {
                Asked.Add(last);
                json = (Items.Values.FirstOrDefault(item => item["Type"]!.GetValue<string>() == "MusicArtist" && CoverNames.Normalize(item["Name"]!.GetValue<string>()) == CoverNames.Normalize(last))
                    ?? new JsonObject { ["Id"] = $"artist-{last}", ["Name"] = last }).ToJsonString();
            }
            else if (path.StartsWith("/Users/admin/Items/", StringComparison.Ordinal))
            {
                json = Items[last].ToJsonString();
            }
            else if (query["IncludeItemTypes"] is { } type)
            {
                json = new JsonObject
                {
                    ["Items"] = new JsonArray(Items.Values
                        .Where(item => item["Type"]!.GetValue<string>() == type && (query["ParentId"] is not { } parent || item["Parent"]?.GetValue<string>() == parent))
                        .Select(item => (JsonNode?)item.DeepClone()).ToArray())
                }.ToJsonString();
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private readonly FakeArtists _jellyfin = new();
    private readonly JellyfinSettings _settings = new();

    private MusicEditorService Editor() =>
        new(_settings, new JellyfinClient(new HttpClient(_jellyfin), _settings), dataFolder: Path.Combine(Folder, "data"));

    private (ArtistAlbum Album, string Track) Make(string name, string shown, params string[] tags)
    {
        var folder = Path.Combine(Folder, "music", name);
        Directory.CreateDirectory(folder);
        var track = Path.Combine(folder, "01 Pier.flac");
        File.WriteAllBytes(track, MusicFileTests.Flac(["TITLE=Pier", $"ALBUM={name}", "TRACKNUMBER=1", .. tags]));

        _jellyfin.Add(name, "MusicAlbum", name, folder, shown);
        _jellyfin.Add(name + "-1", "Audio", "Pier", track, shown, parent: name, artist: tags.FirstOrDefault(tag => tag.StartsWith("ARTIST="))?[7..]);

        return (new ArtistAlbum(name, folder, shown), track);
    }

    [TestMethod]
    public async Task An_artist_is_renamed_on_every_album_and_put_back_with_one_undo()
    {
        const string Wrong = "Low Tide & City Choir";
        var (one, track) = Make("Harbour Lights", Wrong, $"ARTIST={Wrong}", $"ALBUMARTIST={Wrong}", "MUSICBRAINZ_ALBUMARTISTID=choir");
        var (two, _) = Make("Night Ferry", Wrong, "ARTIST=Low Tide feat. Gull", $"ALBUMARTIST={Wrong}");
        var before = File.ReadAllBytes(track);
        var editor = Editor();

        var result = await editor.RenameArtistAsync([one, two], " Low Tide ");

        Assert.IsEmpty(result.Problems, string.Join(" ", result.Problems));
        CollectionAssert.AreEqual(new[] { one.Folder, two.Folder }, result.Folders.ToList());
        Assert.AreEqual("Low Tide", result.Artist?.Name, "There to give a picture, without waiting for a scan.");
        CollectionAssert.AreEqual(before, File.ReadAllBytes(track), "Sent to Jellyfin: the file stays as it was.");

        foreach (var id in new[] { "Harbour Lights", "Night Ferry", "Harbour Lights-1", "Night Ferry-1" })
        {
            Assert.AreEqual("Low Tide", _jellyfin.AlbumArtists(id), id);
        }

        Assert.AreEqual("Low Tide", _jellyfin.Artists("Harbour Lights-1"));
        Assert.AreEqual("Low Tide feat. Gull", _jellyfin.Artists("Night Ferry-1"), "A credit of its own is left.");
        Assert.IsNull(_jellyfin.Items["Harbour Lights"]["ProviderIds"]!["MusicBrainzAlbumArtist"], "The wrong artist's id would bring their picture back.");

        Assert.IsEmpty(await editor.UndoAsync(result.UndoId!));
        Assert.AreEqual(Wrong, _jellyfin.AlbumArtists("Harbour Lights"));
        Assert.AreEqual(Wrong, _jellyfin.AlbumArtists("Night Ferry-1"));
        Assert.AreEqual(Wrong, _jellyfin.Artists("Harbour Lights-1"));
        Assert.IsEmpty(editor.Undos);
    }

    [TestMethod]
    public async Task A_name_jellyfin_has_from_elsewhere_is_changed_though_the_tags_are_right()
    {
        var (album, _) = Make("Harbour Lights", "Low Tide & City Choir", "ARTIST=Low Tide", "ALBUMARTIST=Low Tide");
        var editor = Editor();

        var result = await editor.RenameArtistAsync([album], "Low Tide");

        Assert.HasCount(1, result.Folders);
        Assert.AreEqual("Low Tide", _jellyfin.AlbumArtists("Harbour Lights"));
        Assert.IsTrue(_jellyfin.Items["Harbour Lights"]["LockData"]!.GetValue<bool>(), "Locked, or the site's name comes back.");

        Assert.IsEmpty(await editor.UndoAsync(result.UndoId!));
        Assert.AreEqual("Low Tide & City Choir", _jellyfin.AlbumArtists("Harbour Lights"));
        Assert.IsFalse(_jellyfin.Items["Harbour Lights"]["LockData"]!.GetValue<bool>());
        Assert.AreEqual("old-id", _jellyfin.Items["Harbour Lights"]["ProviderIds"]!["MusicBrainzAlbumArtist"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task Two_names_make_two_artists_and_the_first_is_gone_on_with()
    {
        var (album, _) = Make("Harbour Lights", "Low Tide & City Choir", "ARTIST=Low Tide & City Choir", "ALBUMARTIST=Low Tide & City Choir");

        var result = await Editor().RenameArtistAsync([album], "Low Tide;City Choir");

        Assert.AreEqual("Low Tide; City Choir", _jellyfin.AlbumArtists("Harbour Lights"));
        Assert.AreEqual("Low Tide; City Choir", _jellyfin.Artists("Harbour Lights-1"));
        Assert.AreEqual("Low Tide", result.Artist?.Name);
        CollectionAssert.AreEquivalent(new[] { "Low Tide", "City Choir" }, _jellyfin.Asked);
    }

    [TestMethod]
    public async Task Only_the_spelling_changes_on_the_artist_jellyfin_already_has()
    {
        var (album, _) = Make("Harbour Lights", "low tide", "ARTIST=low tide", "ALBUMARTIST=low tide");
        _jellyfin.Add("person", "MusicArtist", "low tide", "", "");

        var result = await Editor().RenameArtistAsync([album], "Low Tide");

        Assert.AreEqual("person", result.Artist?.Id);
        Assert.AreEqual("Low Tide", _jellyfin.Items["person"]["Name"]!.GetValue<string>());
        Assert.AreEqual("old-id", _jellyfin.Items["Harbour Lights"]["ProviderIds"]!["MusicBrainzAlbumArtist"]!.GetValue<string>(), "The same artist, so the same id.");
    }

    [TestMethod]
    public async Task With_tags_in_files_the_file_gets_the_name_and_jellyfin_shows_it_at_once()
    {
        if (FfprobeLocator.FindFfmpeg() is not { } ffmpeg)
        {
            Assert.Inconclusive("ffmpeg isn't installed here.");

            return;
        }

        _settings.Settings.MusicTagsInFiles = true;
        var (album, track) = Make("Harbour Lights", "Low Tyde", "ARTIST=Low Tyde", "ALBUMARTIST=Low Tyde");
        File.Delete(track);

        using (var make = System.Diagnostics.Process.Start(ffmpeg,
            ["-v", "error", "-f", "lavfi", "-i", "sine=duration=1", "-metadata", "title=Pier", "-metadata", "artist=Low Tyde", "-metadata", "album_artist=Low Tyde", track]))
        {
            await make.WaitForExitAsync();
        }

        var editor = Editor();
        var result = await editor.RenameArtistAsync([album], "Low Tide");

        Assert.IsEmpty(result.Problems, string.Join(" ", result.Problems));
        Assert.AreEqual("Low Tide", MusicTagReader.Read(track).AlbumArtist);
        Assert.AreEqual("Low Tide", MusicTagReader.Read(track).Artist);
        Assert.AreEqual("Low Tide", _jellyfin.AlbumArtists("Harbour Lights"));
        Assert.IsFalse(_jellyfin.Items["Harbour Lights"]["LockData"]!.GetValue<bool>(), "Not locked: the file says so itself.");

        Assert.IsEmpty(await editor.UndoAsync(result.UndoId!));
        Assert.AreEqual("Low Tyde", MusicTagReader.Read(track).AlbumArtist);
        Assert.AreEqual("Low Tyde", _jellyfin.AlbumArtists("Harbour Lights"));
    }

    [TestMethod]
    public async Task Nothing_typed_or_a_folder_thats_gone_changes_nothing()
    {
        var editor = Editor();

        Assert.HasCount(1, (await editor.RenameArtistAsync([], " ; ")).Problems);

        var result = await editor.RenameArtistAsync([new ArtistAlbum("gone", Path.Combine(Folder, "gone"), "Low Tyde")], "Low Tide");

        Assert.HasCount(1, result.Problems);
        Assert.IsEmpty(result.Folders);
        Assert.IsNull(result.UndoId);
        Assert.IsEmpty(editor.Undos);
    }

    [TestMethod]
    public void A_joined_credit_offers_its_names_and_a_band_keeps_its_and()
    {
        var offered = ArtistNames.Suggest("Low Tide & City Choir", ["City Choir"], ["LOW TIDE", "Low Tide & City Choir"]);

        CollectionAssert.AreEqual(new[] { "LOW TIDE", "Low Tide; City Choir", "City Choir" }, offered.Select(suggestion => suggestion.Value).ToList());
        Assert.IsEmpty(ArtistNames.Suggest("Gull and the Piers", [], []));
    }

    [TestMethod]
    public void A_name_is_replaced_in_a_list_but_not_inside_a_credit()
    {
        Assert.AreEqual("Low Tide; Gull", ArtistNames.Replace("low tyde;Gull", "Low Tyde", "Low Tide"));
        Assert.IsNull(ArtistNames.Replace("Low Tyde feat. Gull", "Low Tyde", "Low Tide"));
        Assert.IsNull(ArtistNames.Replace(null, "Low Tyde", "Low Tide"));
    }

    [TestMethod]
    public void A_check_doesnt_offer_another_artist_for_one_typed_in()
    {
        var folder = Path.Combine(Folder, "Harbour Lights");
        var decisions = new MetadataDecisions(Folder);
        decisions.RecordTyped(MetadataKind.Music, folder, "Harbour Lights", MetadataFields.AlbumArtist, ["Low Tide"]);

        MetadataReview Review(string now) => new()
        {
            Item = new MetadataItem { Id = folder, Kind = MetadataKind.Music, Name = "Harbour Lights", Path = folder },
            Match = MetadataMatch.Exact,
            Changes = [new MetadataChange(MetadataFields.AlbumArtist, [now], ["Low Tide & City Choir"], "MusicBrainz")]
        };

        Assert.IsNull(decisions.Screen(MetadataKind.Music, Review("Low Tide")));
        Assert.IsNotNull(decisions.Screen(MetadataKind.Music, Review("Someone Else")), "Changed since: it's offered again.");
    }
}
