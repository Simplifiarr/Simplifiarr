using System.Diagnostics;
using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Services.Metadata;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

[TestClass]
public class MusicIdTagTests : TempFolderTest
{
    private const string AlbumId = "11111111-2222-3333-4444-555555555555";

    [TestMethod]
    public void FLAC_genres_and_MusicBrainz_ids_are_read()
    {
        var path = Path.Combine(Folder, "a.flac");
        File.WriteAllBytes(path, MusicFileTests.Flac("TITLE=Pier", "GENRE=Folk", "GENRE=Sea Shanty", $"MUSICBRAINZ_ALBUMID={AlbumId}", "musicbrainz_trackid=aaaa"));

        var tags = MusicTagReader.Read(path);

        Assert.AreEqual("Folk; Sea Shanty", tags.Genre, "Several GENRE comments are several genres.");
        Assert.AreEqual(AlbumId, tags.MbAlbumId);
        Assert.AreEqual("aaaa", tags.MbRecordingId, "Vorbis names are read whatever their case.");
    }

    [TestMethod]
    public void MP3_genres_and_named_ids_are_read()
    {
        var path = Path.Combine(Folder, "a.mp3");
        File.WriteAllBytes(path, MusicFileTests.Mp3(("TIT2", "Gulls"), ("TCON", "(17)Rock"), ("TXXX", $"MusicBrainz Album Id\0{AlbumId}")));

        var tags = MusicTagReader.Read(path);

        Assert.AreEqual("Gulls", tags.Title);
        Assert.AreEqual("Rock", tags.Genre, "An old genre number in front is dropped.");
        Assert.AreEqual(AlbumId, tags.MbAlbumId);
    }

    [TestMethod]
    public void A_release_brings_its_ids_and_genres()
    {
        const string json =
            """
            {"id":"r1","title":"Harbour Lights","date":"2019",
             "release-group":{"id":"g1"},
             "genres":[{"name":"folk","count":1},{"name":"alternative rock","count":4}],
             "artist-credit":[{"name":"Low Tide","artist":{"id":"a1"}}],
             "media":[{"position":1,"tracks":[{"id":"t1","position":1,"title":"Pier","recording":{"id":"rec1"}}]}]}
            """;

        var release = MusicBrainzClient.Parse(JsonDocument.Parse(json).RootElement);
        var track = release.Media[0].Tracks[0];

        Assert.AreEqual("g1", release.ReleaseGroupId);
        Assert.AreEqual("a1", release.ArtistId);
        CollectionAssert.AreEqual(new[] { "Alternative Rock", "Folk" }, release.Genres.ToList(), "Most voted first, in title case.");
        Assert.AreEqual("t1", track.Id);
        Assert.AreEqual("rec1", track.RecordingId);
        Assert.AreEqual("a1", track.ArtistId, "A track without its own credit is the release's artist's.");
    }
}

[TestClass]
public class MusicAlbumPlannerTests
{
    private const string Folder = @"M:\Music\Low Tide\Harbour Lights";

    private static MusicTrack Track(string file, MusicTags tags) =>
        new()
        {
            Path = Path.Combine(Folder, file),
            Folder = Folder,
            Extension = Path.GetExtension(file),
            SizeBytes = 5_000_000,
            LibraryRoot = @"M:\Music",
            Tags = tags
        };

    private static MbRelease Release(int tracks = 2) =>
        new("rel-1", "Harbour Lights", "Low Tide", "2019", "GB", null,
            [new MbMedium(1, "CD", [.. new[] { "Pier", "Gulls", "Tide" }.Take(tracks).Select((title, index) => new MbTrack(index + 1, title, "Low Tide") { Id = $"t{index + 1}", RecordingId = $"rec{index + 1}", ArtistId = "a1" })])])
        {
            ReleaseGroupId = "g1",
            ArtistId = "a1",
            Genres = ["Folk"]
        };

    private static List<MusicTrack> Album(string extension = ".flac", string? secondTitle = "Gulls") =>
    [
        Track("01 Pier" + extension, new MusicTags { Title = "Pier", Artist = "Low Tide", Album = "Harbour Lights", Track = 1 }),
        Track("02 Gulls" + extension, new MusicTags { Title = secondTitle, Artist = "Low Tide", Album = "Harbour Lights", Track = 2 })
    ];

    private static MetadataReview Plan(List<MusicTrack> tracks, MetadataKindRules? rules = null, IReadOnlySet<string>? unwritable = null, MbRelease? release = null, bool byId = false) =>
        MusicAlbumPlanner.Plan(
            MusicAlbumPlanner.Item(Folder, tracks),
            tracks,
            unwritable ?? new HashSet<string>(),
            MusicBrainzMatcher.Match(tracks, release ?? Release()),
            (release ?? Release()).Genres,
            rules ?? new MetadataKindRules(),
            byId);

    [TestMethod]
    public void Only_what_is_missing_is_filled_and_a_clear_match_is_exact()
    {
        var review = Plan(Album());

        Assert.AreEqual(MetadataMatch.Exact, review.Match);
        CollectionAssert.AreEquivalent(
            new[] { MetadataFields.AlbumArtist, MetadataFields.Year, MetadataFields.Genres, MetadataFields.Ids },
            review.Changes.Select(change => change.Field).ToList(),
            "Titles, artists, the album and the numbers are there already.");

        var first = review.Album!.Tracks.First();

        Assert.AreEqual("Folk", first.New.Genre);
        Assert.AreEqual("rel-1", first.New.MbAlbumId);
        Assert.AreEqual("g1", first.New.MbReleaseGroupId);
        Assert.AreEqual("rec1", first.New.MbRecordingId);
        CollectionAssert.AreEqual(new[] { "release:rel-1" }, review.Changes.Single(change => change.Field == MetadataFields.Ids).New.ToList());
    }

    [TestMethod]
    public void A_missing_track_title_is_filled_on_that_track_only_and_the_match_is_checked()
    {
        var review = Plan(Album(secondTitle: null));
        var titles = review.Changes.Single(change => change.Field == MetadataFields.TrackTitles);

        CollectionAssert.AreEqual(new[] { "02 (no title)" }, titles.Now.ToList());
        CollectionAssert.AreEqual(new[] { "02 Gulls" }, titles.New.ToList());
        Assert.AreEqual(MetadataMatch.Unsure, review.Match, "A track found by its number alone isn't sure.");
    }

    [TestMethod]
    public void Overwriting_replaces_what_differs_and_leaves_what_matches()
    {
        var tracks = Album();
        tracks[0].Tags.Album = "Harbour Lights [FLAC]";

        var review = Plan(tracks, new MetadataKindRules { Overwrite = true, Off = [MetadataFields.Ids, MetadataFields.Genres] });
        var album = review.Changes.Single(change => change.Field == MetadataFields.Title);

        CollectionAssert.AreEqual(new[] { "Harbour Lights [FLAC]" }, album.Now.ToList());
        Assert.IsFalse(review.Changes.Any(change => change.Field == MetadataFields.TrackTitles), "Titles that already match aren't changed.");
        Assert.IsFalse(review.Changes.Any(change => change.Field is MetadataFields.Ids or MetadataFields.Genres), "Fields the rules leave off aren't changed.");
    }

    [TestMethod]
    public void Seeding_tracks_are_left_alone_and_said_so()
    {
        var tracks = Album();
        var review = Plan(tracks, unwritable: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { tracks[0].Path });

        Assert.IsTrue(review.Album!.Tracks.All(track => track.Path == tracks[1].Path));
        StringAssert.Contains(review.Problem, "seeding");
    }

    [TestMethod]
    public void M4A_tracks_get_no_ids_because_they_would_be_dropped()
    {
        var review = Plan(Album(".m4a"));

        Assert.IsFalse(review.Changes.Any(change => change.Field == MetadataFields.Ids));
        Assert.IsTrue(review.Changes.Any(change => change.Field == MetadataFields.Genres));
        Assert.IsFalse(MusicAlbumPlanner.Blank(Album(".m4a")[0], MetadataFields.Ids), "So an M4A album isn't looked up again for ids every time.");
    }

    [TestMethod]
    public void A_release_that_fits_only_part_of_the_folder_changes_nothing()
    {
        var tracks = Album();
        tracks.Add(Track("03 Other.flac", new MusicTags { Title = "Something Else", Track = 3 }));
        tracks.Add(Track("04 Other.flac", new MusicTags { Title = "Something Different", Track = 4 }));

        var review = Plan(tracks);

        Assert.AreEqual(MetadataMatch.Unsure, review.Match);
        Assert.IsEmpty(review.Changes);
        StringAssert.Contains(review.Problem, "Only 2 of its 4 tracks");
    }

    [TestMethod]
    public void An_album_with_everything_needs_no_lookup()
    {
        var tracks = Album();

        foreach (var track in tracks)
        {
            track.Tags.AlbumArtist = "Low Tide";
            track.Tags.Year = "2019";
            track.Tags.Genre = "Folk";
            track.Tags.MbAlbumId = "rel-1";
        }

        Assert.IsEmpty(MusicAlbumPlanner.Needed(tracks, new MetadataKindRules()));
        Assert.IsNotEmpty(MusicAlbumPlanner.Needed(tracks, new MetadataKindRules { Overwrite = true }));
    }
}

[TestClass]
public class MetadataMusicServiceTests : TempFolderTest
{
    private sealed class FakeMusicBrainz(MbRelease release) : IMusicBrainzClient
    {
        public int Searches { get; private set; }

        public bool Reachable { get; set; } = true;

        public Task<IReadOnlyList<MbRelease>> FindReleasesAsync(string artist, string album, int trackCount, string? year, int max = 4)
        {
            Searches++;

            return Task.FromResult<IReadOnlyList<MbRelease>>(Reachable && album == release.Title ? [release] : []);
        }

        public Task<MbRelease?> GetReleaseAsync(string id) =>
            Task.FromResult(id == release.Id ? release : null);

        public Task<IReadOnlyList<string>> GetReleaseGroupGenresAsync(string id) =>
            Task.FromResult<IReadOnlyList<string>>(["Folk"]);
    }

    private const string ReleaseId = "0f0f0f0f-1111-2222-3333-444444444444";

    private async Task<string> MakeTrack(string folder, string name, string title, int track)
    {
        if (FfprobeLocator.FindFfmpeg() is not { } ffmpeg)
        {
            Assert.Inconclusive("ffmpeg isn't installed here.");

            return string.Empty;
        }

        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);

        using var make = Process.Start(new ProcessStartInfo
        {
            FileName = ffmpeg,
            ArgumentList =
            {
                "-v", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=3",
                "-metadata", $"title={title}", "-metadata", "artist=Low Tide", "-metadata", "album=Harbour Lights",
                "-metadata", $"track={track}", "-metadata", "date=2019-05-01", path
            },
            UseShellExecute = false,
            CreateNoWindow = true
        })!;

        await make.WaitForExitAsync();

        return path;
    }

    [TestMethod]
    [DataRow(".flac")]
    [DataRow(".mp3")]
    public async Task A_check_finds_an_albums_missing_tags_apply_writes_them_into_the_tracks_and_undo_takes_them_off(string extension)
    {
        var library = Path.Combine(Folder, "music");
        var album = Path.Combine(library, "Low Tide", "Harbour Lights");
        var pier = await MakeTrack(album, "01 Pier" + extension, "Pier", 1);
        await MakeTrack(album, "02 Gulls" + extension, "Gulls", 2);

        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];

        var release =
            new MbRelease(ReleaseId, "Harbour Lights", "Low Tide", "2019", null, null,
                [new MbMedium(1, "Digital Media", [new MbTrack(1, "Pier", "Low Tide") { RecordingId = "rec-1" }, new MbTrack(2, "Gulls", "Low Tide") { RecordingId = "rec-2" }])])
            {
                ReleaseGroupId = "group-1",
                ArtistId = "artist-1"
            };

        var musicBrainz = new FakeMusicBrainz(release);
        var http = new HttpClient(new FakeMetadataWeb());

        var fixer =
            new MetadataFixerService(
                new JellyfinClient(http, settings),
                settings,
                new HistoryService(settings),
                http,
                [new MusicBrainzSource()],
                Path.Combine(Folder, "data"),
                musicBrainz: musicBrainz);

        await fixer.ScanAsync(MetadataKind.Music);

        var state = fixer.State(MetadataKind.Music);
        Assert.IsNull(state.Error, state.Error);

        var review = state.Reviews.Single();

        Assert.AreEqual(album, review.Item.Path);
        Assert.AreEqual(MetadataMatch.Exact, review.Match, review.Problem);
        Assert.IsTrue(review.Changes.Any(change => change.Field == MetadataFields.Genres), "The release has no genres of its own, so its album's are used.");

        var result = await fixer.ApplyAsync(MetadataKind.Music, [new MetadataApply(review, review.Changes.Select(change => change.Field).ToList())]);

        Assert.AreEqual(1, result.Fixed, string.Join(" ", result.Problems));

        var written = MusicTagReader.Read(pier);

        Assert.AreEqual("Pier", written.Title, "What wasn't changed stays.");
        Assert.AreEqual("Folk", written.Genre);
        Assert.AreEqual("Low Tide", written.AlbumArtist);
        Assert.AreEqual(ReleaseId, written.MbAlbumId);
        Assert.AreEqual("group-1", written.MbReleaseGroupId);
        Assert.AreEqual(extension == ".flac" ? "rec-1" : null, written.MbRecordingId, "An MP3 keeps the recording id where ffmpeg can't write it.");
        Assert.IsEmpty(state.Reviews, "What was applied is no longer waiting.");

        // A second check finds the album complete, by the id it now has.
        await fixer.ScanAsync(MetadataKind.Music);
        Assert.IsEmpty(fixer.State(MetadataKind.Music).Reviews);
        Assert.AreEqual(1, fixer.State(MetadataKind.Music).Complete);

        var (done, message) = await fixer.UndoAsync(fixer.Undos(MetadataKind.Music).Single().Id);

        Assert.IsTrue(done, message);

        var back = MusicTagReader.Read(pier);

        Assert.AreEqual("Pier", back.Title);
        Assert.IsNull(back.Genre, "A tag that wasn't there is taken off again.");
        Assert.IsNull(back.MbAlbumId);
        Assert.IsNull(back.AlbumArtist);
    }

    [TestMethod]
    public async Task When_MusicBrainz_does_not_answer_the_check_stops_instead_of_calling_everything_not_found()
    {
        var library = Path.Combine(Folder, "music");

        for (var index = 1; index <= 5; index++)
        {
            await MakeTrack(Path.Combine(library, "Low Tide", $"Album {index}"), "01 Pier.flac", "Pier", 1);
        }

        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];

        var release = new MbRelease(ReleaseId, "Harbour Lights", "Low Tide", "2019", null, null, []);
        var down = new FakeMusicBrainz(release) { Reachable = false };
        var http = new HttpClient(new FakeMetadataWeb());
        var fixer = new MetadataFixerService(new JellyfinClient(http, settings), settings, new HistoryService(settings), http, [new MusicBrainzSource()], Path.Combine(Folder, "data"), musicBrainz: down);

        await fixer.ScanAsync(MetadataKind.Music);

        var state = fixer.State(MetadataKind.Music);

        StringAssert.Contains(state.Error, "isn't answering");
        Assert.IsEmpty(state.Reviews, "Nothing is called not found when MusicBrainz wasn't asked.");
    }

    [TestMethod]
    public async Task A_release_picked_by_hand_is_used_as_it_is()
    {
        var library = Path.Combine(Folder, "music");
        var album = Path.Combine(library, "Low Tide", "Unknown Album");
        await MakeTrack(album, "01 Pier.flac", "Pier", 1);
        await MakeTrack(album, "02 Gulls.flac", "Gulls", 2);

        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];

        var release =
            new MbRelease(ReleaseId, "Harbour Lights (Deluxe)", "Low Tide", "2019", null, null,
                [new MbMedium(1, "CD", [new MbTrack(1, "Pier", "Low Tide"), new MbTrack(2, "Gulls", "Low Tide")])]);

        var http = new HttpClient(new FakeMetadataWeb());
        var fixer = new MetadataFixerService(new JellyfinClient(http, settings), settings, new HistoryService(settings), http, [new MusicBrainzSource()], Path.Combine(Folder, "data"), musicBrainz: new FakeMusicBrainz(release));

        var review = await fixer.RecheckAsync(MetadataKind.Music, album, ReleaseId);

        Assert.AreEqual(MetadataMatch.Exact, review.Match, "Picked by hand, so it isn't second-guessed.");
        Assert.AreEqual("Low Tide - Harbour Lights (Deluxe) (2019, CD)", review.FoundAs);
        CollectionAssert.AreEqual(new[] { $"release:{ReleaseId}" }, review.Changes.Single(change => change.Field == MetadataFields.Ids).New.ToList());
        Assert.IsFalse(review.Changes.Any(change => change.Field == MetadataFields.Title), "The album has a name already; filling blanks leaves it.");
    }
}
