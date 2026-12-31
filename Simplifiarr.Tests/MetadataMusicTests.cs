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
    private const string Folder = @"R:\Music\Low Tide\Harbour Lights";

    private static MusicTrack Track(string file, MusicTags tags) =>
        new()
        {
            Path = Path.Combine(Folder, file),
            Folder = Folder,
            Extension = Path.GetExtension(file),
            SizeBytes = 5_000_000,
            LibraryRoot = @"R:\Music",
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
        StringAssert.Contains(review.Problem, "2 of its 4 tracks aren't on this release (\"03 Other\", \"04 Other\")");
    }

    private static readonly MbRelease Mashups =
        new("rel-2", "Night Pier Mixtape", "Various Artists", "2005", null, null,
            [new MbMedium(1, "Digital Media",
            [
                new MbTrack(1, "Pier Lights (The Gulls vs. Low Tide)", "DJ Shore"),
                new MbTrack(2, "Harbour Song (Low Tide vs. Night Pier)", "DJ Shore"),
                new MbTrack(3, "Tide Tonight (Shore vs. Gulls)", "DJ Shore"),
                new MbTrack(4, "Gulls 2 Fly (Low Tide vs. Shore)", "DJ Shore"),
                new MbTrack(5, "Last Ferry (Night Pier vs. Low Tide)", "DJ Shore")
            ])]);

    private static List<MusicTrack> MashupFolder() =>
    [
        Track("01.mp3", new MusicTags { Title = "Pier Lights (Gulls vs. Low Tide)", Track = 1 }),
        Track("02.mp3", new MusicTags { Title = "Harbour Song (Night Pier vs. Low Tide)", Track = 2 }),
        Track("03.mp3", new MusicTags { Title = "Tide Tonight (Shore vs. Gulls)", Track = 3 }),
        Track("04.mp3", new MusicTags { Title = "Gulls To Fly (Low Tide vs. Shore)", Track = 4 }),
        Track("05.mp3", new MusicTags { Title = "Last Ferry (Night Pier vs. Low Tide)", Track = 5 })
    ];

    private static MetadataReview PlanMashups(List<MusicTrack> tracks, MusicTrackAnswers? answers = null) =>
        MusicAlbumPlanner.Plan(MusicAlbumPlanner.Item(Folder, tracks), tracks, new HashSet<string>(), MusicBrainzMatcher.Match(tracks, Mashups), [], new MetadataKindRules(), false, null, answers);

    [TestMethod]
    public void Credits_written_another_way_still_match_and_a_title_that_differs_is_asked_about()
    {
        var tracks = MashupFolder();
        var match = MusicBrainzMatcher.Match(tracks, Mashups);

        Assert.IsEmpty(match.Unmatched, "Every track lines up.");
        Assert.AreEqual(MusicTrackMatchedBy.MainTitle, match.Tracks.Single(track => track.Path.EndsWith("01.mp3")).By, "\"The Gulls\" or \"Gulls\" in the brackets.");
        Assert.AreEqual(MusicTrackMatchedBy.Number, match.Tracks.Single(track => track.Path.EndsWith("04.mp3")).By, "\"To\" or \"2\": only its number says it's that track.");

        var review = PlanMashups(tracks);
        var question = review.Questions.Single();

        Assert.AreEqual(MetadataMatch.Unsure, review.Match);
        Assert.AreEqual(4, question.Number);
        Assert.AreEqual("Gulls To Fly (Low Tide vs. Shore)", question.Yours);
        Assert.AreEqual("Gulls 2 Fly (Low Tide vs. Shore)", question.Theirs);
        StringAssert.StartsWith(review.Problem, "One track's title differs");
    }

    [TestMethod]
    public void Saying_a_track_is_the_same_clears_the_question_and_saying_it_is_not_leaves_it_alone()
    {
        var tracks = MashupFolder();
        var fourth = tracks[3].Path;

        var same = new MusicTrackAnswers();
        same.Same.Add(fourth);

        var answered = PlanMashups(tracks, same);

        Assert.IsEmpty(answered.Questions);
        Assert.IsTrue(answered.Album!.Tracks.Any(track => track.Path == fourth && track.New.Title == "Gulls 2 Fly (Low Tide vs. Shore)"));

        var notOnIt = new MusicTrackAnswers();
        notOnIt.NotOnIt.Add(fourth);

        var left = PlanMashups(tracks, notOnIt);

        Assert.IsEmpty(left.Questions);
        Assert.IsFalse(left.Album!.Tracks.Any(track => track.Path == fourth), "Its tags are left as they are.");
        StringAssert.Contains(left.Problem, "One track you said isn't on this release is left as it is.");
    }

    [TestMethod]
    public void A_live_track_is_never_lined_up_by_its_number_with_the_album_track()
    {
        var tracks = MashupFolder();
        tracks[4].Tags.Title = "Last Ferry (Live)";

        var match = MusicBrainzMatcher.Match(tracks, Mashups);

        Assert.AreEqual(tracks[4].Path, match.Unmatched.Single());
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
    /// <summary>A source that has these releases, found by their exact title.</summary>
    internal class FakeAlbumSource(string name, params MbRelease[] releases) : IMusicAlbumSource
    {
        private int _searches;

        public int Searches => _searches;

        /// <summary>Track lists handed out, i.e. what a real source would have fetched.</summary>
        public int Fetched { get; private set; }

        public bool Reachable { get; set; } = true;

        public string Name => name;

        public async IAsyncEnumerable<MbRelease> FindReleasesAsync(
            string artist,
            string album,
            int trackCount,
            string? year,
            MusicLookupAnswer? answer = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _searches);
            await Task.Yield();

            if (!Reachable)
            {
                answer?.Unanswered = true;
                yield break;
            }

            foreach (var release in releases.Where(release => release.Title == album))
            {
                Fetched++;
                yield return release;
            }
        }

        protected MbRelease? ById(string id) => releases.FirstOrDefault(release => release.Id == id);

        protected IEnumerable<MbRelease> ByBarcode(string barcode) => releases.Where(release => release.Barcode == barcode);
    }

    internal sealed class FakeMusicBrainz(params MbRelease[] releases) : FakeAlbumSource(MusicAlbumSources.MusicBrainz, releases), IMusicBrainzClient
    {
        public Task<MbRelease?> GetReleaseAsync(string id, MusicLookupAnswer? answer = null)
        {
            if (!Reachable)
            {
                answer?.Unanswered = true;
            }

            return Task.FromResult(Reachable ? ById(id) : null);
        }

        public Task<IReadOnlyList<string>> GetReleaseGroupGenresAsync(string id)
        {
            GenreLookups++;

            return Task.FromResult<IReadOnlyList<string>>(["Folk"]);
        }

        public int GenreLookups { get; private set; }

        /// <summary>The album's other editions, handed out by its release group.</summary>
        public List<MbRelease> Editions { get; } = [];

        public Task<IReadOnlyList<MbRelease>> GetEditionsAsync(string releaseGroupId, MusicLookupAnswer? answer = null) =>
            Task.FromResult<IReadOnlyList<MbRelease>>(Editions.Where(edition => edition.ReleaseGroupId == releaseGroupId).ToList());

        public int BarcodeLookups { get; private set; }

        public async IAsyncEnumerable<MbRelease> FindByBarcodeAsync(
            string barcode,
            int trackCount,
            MusicLookupAnswer? answer = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            BarcodeLookups++;
            await Task.Yield();

            if (!Reachable)
            {
                answer?.Unanswered = true;
                yield break;
            }

            foreach (var release in ByBarcode(barcode))
            {
                yield return release;
            }
        }
    }

    private static MbRelease AppleAlbum(string title) =>
        new("apple:42", title, "Low Tide", "2020", null, null,
            [new MbMedium(1, null, [new MbTrack(1, "Pier", "Low Tide"), new MbTrack(2, "Gulls", "Low Tide")])])
        {
            Source = MusicAlbumSources.Apple,
            Link = "https://music.example/album/42",
            Genres = ["Folk"]
        };

    private MetadataFixerService Fixer(JellyfinSettings settings, IMusicBrainzClient musicBrainz, params IMusicAlbumSource[] backups)
    {
        var http = new HttpClient(new FakeMetadataWeb());

        return new MetadataFixerService(
            new JellyfinClient(http, settings),
            settings,
            new HistoryService(settings),
            http,
            [new MusicBrainzSource()],
            Path.Combine(Folder, "data"),
            musicBrainz: musicBrainz,
            musicBackups: backups);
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
        settings.Settings.MusicTagsInFiles = true; // This test is about writing the files themselves.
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
    public async Task Fixes_only_jellyfin_had_are_written_into_the_files_except_seeding_ones_and_can_be_undone()
    {
        var album = Path.Combine(Folder, "music", "Low Tide", "Harbour Lights");
        var pier = await MakeTrack(album, "01 pier.mp3", "pier", 1);
        var gulls = await MakeTrack(album, "02 gulls.mp3", "gulls", 2);

        var settings = new JellyfinSettings();
        var data = Path.Combine(Folder, "data");
        var http = new HttpClient(new FakeMetadataWeb());
        var jellyfin = new JellyfinClient(http, settings);
        var torrents = new FakeTorrentClient();

        // Seeding from the library itself: no hardlink gives it away.
        torrents.Torrents.Add(new TorrentRecord { TorrentHash = "aaa", Name = "gulls", ContentPath = gulls, Progress = 1, Status = TorrentStatus.Seeding });

        var target = new MusicTagTarget(settings, jellyfin, data);

        foreach (var (path, title) in new[] { (pier, "Pier"), (gulls, "Gulls") })
        {
            var tags = target.Read(path).Copy();
            tags.Title = title;
            tags.AlbumArtist = "Low Tide";
            await target.WriteAsync([(path, tags, MusicTagParts.Title | MusicTagParts.AlbumArtist)], SeedingCheck.From(null));
        }

        Assert.AreEqual("pier", MusicTagReader.Read(pier).Title, "Only Jellyfin was sent it.");

        var fixer = new MetadataFixerService(jellyfin, settings, new HistoryService(settings), http, [new MusicBrainzSource()], data, torrents: torrents);

        Assert.IsEmpty(await fixer.SavedMusicFixesAsync(), "Not while fixes belong in Jellyfin.");

        settings.Settings.MusicTagsInFiles = true;

        var folder = (await fixer.SavedMusicFixesAsync()).Single();

        Assert.AreEqual("Low Tide - Harbour Lights", folder.Name);
        Assert.AreEqual(1, folder.Writable);
        Assert.AreEqual("pier", MusicTagReader.Read(pier).Title, "Listing changes nothing.");

        await fixer.WriteSavedMusicFixesAsync([folder.Folder]);

        Assert.AreEqual(1, fixer.SavedMusicProgress!.Written, string.Join(" ", fixer.SavedMusicProgress.Problems));
        Assert.IsFalse(fixer.SavedMusicProgress.Running);

        var written = MusicTagReader.Read(pier);
        Assert.AreEqual("Pier", written.Title);
        Assert.AreEqual("Low Tide", written.AlbumArtist);
        Assert.AreEqual("gulls", MusicTagReader.Read(gulls).Title, "Seeding: left alone.");
        Assert.AreEqual("Gulls", target.Read(gulls).Title, "Its fix is still kept.");
        Assert.AreEqual(0, (await fixer.SavedMusicFixesAsync()).Single().Writable);

        var (done, message) = await fixer.UndoAsync(fixer.Undos(MetadataKind.Music).Single().Id);

        Assert.IsTrue(done, message);
        Assert.AreEqual("pier", MusicTagReader.Read(pier).Title);
        Assert.IsNull(MusicTagReader.Read(pier).AlbumArtist);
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
        var fixer = Fixer(settings, down);

        await fixer.ScanAsync(MetadataKind.Music);

        var state = fixer.State(MetadataKind.Music);

        StringAssert.Contains(state.Error, "isn't answering");
        Assert.IsEmpty(state.Reviews, "Nothing is called not found when MusicBrainz wasn't asked.");
    }

    [TestMethod]
    public async Task When_MusicBrainz_and_Apple_both_do_not_answer_the_check_stops()
    {
        var library = Path.Combine(Folder, "music");

        for (var index = 1; index <= 5; index++)
        {
            await MakeTrack(Path.Combine(library, "Low Tide", $"Album {index}"), "01 Pier.flac", "Pier", 1);
        }

        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];

        var fixer = Fixer(settings, new FakeMusicBrainz { Reachable = false }, new FakeAlbumSource(MusicAlbumSources.Apple) { Reachable = false });

        await fixer.ScanAsync(MetadataKind.Music);

        var state = fixer.State(MetadataKind.Music);

        StringAssert.Contains(state.Error, "Neither MusicBrainz nor Apple");
        Assert.IsEmpty(state.Reviews);
    }

    [TestMethod]
    public async Task When_MusicBrainz_is_down_Apple_fills_the_tags_without_ids_and_MusicBrainz_stops_being_asked()
    {
        var library = Path.Combine(Folder, "music");

        for (var index = 1; index <= 8; index++)
        {
            var album = Path.Combine(library, "Low Tide", $"Album {index}");
            await MakeTrack(album, "01 Pier.flac", "Pier", 1);
            await MakeTrack(album, "02 Gulls.flac", "Gulls", 2);
        }

        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];

        // Every track says its album is "Harbour Lights".
        var down = new FakeMusicBrainz { Reachable = false };
        var apple = new FakeAlbumSource(MusicAlbumSources.Apple, AppleAlbum("Harbour Lights"));
        var fixer = Fixer(settings, down, apple);

        await fixer.ScanAsync(MetadataKind.Music);

        var state = fixer.State(MetadataKind.Music);

        Assert.IsNull(state.Error, state.Error);
        Assert.HasCount(8, state.Reviews);
        Assert.IsLessThanOrEqualTo(6, down.Searches, "After three albums in a row without an answer, MusicBrainz is left out (a few were already under way).");
        Assert.AreEqual(8, apple.Searches);

        var review = state.Reviews[0];

        Assert.AreEqual(MetadataMatch.Unsure, review.Match, "One other site's word isn't sure.");
        Assert.AreEqual(MusicAlbumSources.Apple, review.MatchSource);
        Assert.AreEqual("https://music.example/album/42", review.Link);
        StringAssert.Contains(review.Problem, "MusicBrainz didn't answer");
        StringAssert.Contains(review.Problem, "Found on Apple");
        Assert.IsFalse(review.Changes.Any(change => change.Field == MetadataFields.Ids), "Apple's ids aren't MusicBrainz's.");
        Assert.AreEqual("Folk", review.Changes.Single(change => change.Field == MetadataFields.Genres).New.Single());
        Assert.IsTrue(review.Changes.All(change => change.Source == MusicAlbumSources.Apple));
        Assert.IsTrue(review.Album!.Tracks.All(track => track.New.MbAlbumId is null && track.New.MbReleaseTrackId is null));
    }

    [TestMethod]
    public async Task An_album_MusicBrainz_has_not_got_is_found_on_Apple_and_one_neither_has_is_not_found()
    {
        var library = Path.Combine(Folder, "music");
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "01 Pier.flac", "Pier", 1);
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "02 Gulls.flac", "Gulls", 2);

        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];

        var musicBrainz = new FakeMusicBrainz();
        var fixer = Fixer(settings, musicBrainz, new FakeAlbumSource(MusicAlbumSources.Apple, AppleAlbum("Harbour Lights")));

        await fixer.ScanAsync(MetadataKind.Music);

        var review = fixer.State(MetadataKind.Music).Reviews.Single();

        Assert.AreEqual(1, musicBrainz.Searches, "MusicBrainz was asked and answered: it hasn't got it.");
        Assert.AreEqual(MusicAlbumSources.Apple, review.MatchSource);
        Assert.AreEqual("Found on Apple, not MusicBrainz. Check it's this album and edition.", review.Problem, "MusicBrainz answered, so there's no \"check again later\".");

        var nowhere = Fixer(settings, new FakeMusicBrainz(), new FakeAlbumSource(MusicAlbumSources.Apple));

        await nowhere.ScanAsync(MetadataKind.Music);

        Assert.AreEqual(MetadataMatch.None, nowhere.State(MetadataKind.Music).Reviews.Single().Match);
    }

    [TestMethod]
    public async Task Apple_is_not_asked_when_Deezer_has_the_whole_album()
    {
        var library = Path.Combine(Folder, "music");
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "01 Pier.flac", "Pier", 1);
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "02 Gulls.flac", "Gulls", 2);

        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];

        var deezer = new FakeAlbumSource(MusicAlbumSources.Deezer, AppleAlbum("Harbour Lights") with { Id = "deezer:7", Source = MusicAlbumSources.Deezer });
        var apple = new FakeAlbumSource(MusicAlbumSources.Apple, AppleAlbum("Harbour Lights"));

        await Fixer(settings, new FakeMusicBrainz(), deezer, apple).ScanAsync(MetadataKind.Music);

        Assert.AreEqual(1, deezer.Searches);
        Assert.AreEqual(0, apple.Searches, "Deezer's answer fits the whole folder.");

        var nowhere = Fixer(settings, new FakeMusicBrainz { Reachable = false }, new FakeAlbumSource(MusicAlbumSources.Deezer), new FakeAlbumSource(MusicAlbumSources.Apple));

        await nowhere.ScanAsync(MetadataKind.Music);

        Assert.AreEqual("MusicBrainz didn't answer and Deezer and Apple haven't got it. Check again later.", nowhere.State(MetadataKind.Music).Reviews.Single().Problem);
    }

    [TestMethod]
    public async Task Deezer_and_Apple_turned_off_are_not_asked_and_MusicBrainz_alone_finds_the_album()
    {
        var library = Path.Combine(Folder, "music");
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "01 Pier.flac", "Pier", 1);
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "02 Gulls.flac", "Gulls", 2);

        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];
        settings.Settings.MetadataRules.For(MetadataKind.Music).SourcesOff = [MusicAlbumSources.Deezer, MusicAlbumSources.Apple];

        var musicBrainz = new FakeMusicBrainz(AppleAlbum("Harbour Lights") with { Id = ReleaseId, Source = MusicAlbumSources.MusicBrainz });
        var deezer = new FakeAlbumSource(MusicAlbumSources.Deezer, AppleAlbum("Harbour Lights") with { Id = "deezer:7", Source = MusicAlbumSources.Deezer });
        var apple = new FakeAlbumSource(MusicAlbumSources.Apple, AppleAlbum("Harbour Lights"));

        var fixer = Fixer(settings, musicBrainz, deezer, apple);
        await fixer.ScanAsync(MetadataKind.Music);

        Assert.AreEqual(0, deezer.Searches);
        Assert.AreEqual(0, apple.Searches);
        Assert.AreEqual(1, musicBrainz.Searches);
        Assert.AreEqual(MusicAlbumSources.MusicBrainz, fixer.State(MetadataKind.Music).Reviews.Single().MatchSource);
        Assert.AreEqual(2, fixer.State(MetadataKind.Music).TracksTotal, "Tracks are counted as well as albums.");
        Assert.AreEqual(2, fixer.State(MetadataKind.Music).TracksDone);
    }

    private sealed class HearsAnotherSong : IAcoustIdClient
    {
        public int Asked { get; private set; }

        public Task<HeardTrack?> LookupAsync(string appKey, string? userKey, string fingerprint, int seconds, MusicLookupAnswer? lookupAnswer = null, CancellationToken cancellationToken = default)
        {
            Asked++;

            return Task.FromResult<HeardTrack?>(new HeardTrack(0.95, [new HeardRecording("rec-other", "Something Else", "Low Tide", [])]));
        }
    }

    [TestMethod]
    public async Task With_MusicBrainz_left_out_every_track_is_still_listened_to()
    {
        var library = Path.Combine(Folder, "music");
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "01 Pier.flac", "Pier", 1);
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "02 Gulls.flac", "Gulls", 2);

        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];
        settings.Settings.AcoustIdApiKey = "app-key";
        settings.Settings.ListenToEveryTrack = true;

        var acoustId = new HearsAnotherSong();
        var listener = new MusicListener(acoustId, settings, Path.Combine(Folder, "data"), findFfmpeg: () => "ffmpeg.exe",
            fingerprint: (_, path) => ("FP-" + Path.GetFileName(path), 200), supported: _ => true);

        var http = new HttpClient(new FakeMetadataWeb());
        var deezer = new FakeAlbumSource(MusicAlbumSources.Deezer, AppleAlbum("Harbour Lights") with { Id = "deezer:7", Source = MusicAlbumSources.Deezer });

        var fixer = new MetadataFixerService(
            new JellyfinClient(http, settings), settings, new HistoryService(settings), http, [new MusicBrainzSource()], Path.Combine(Folder, "data"),
            musicBrainz: new FakeMusicBrainz { Reachable = false }, musicBackups: [deezer], listener: listener);

        await fixer.ScanAsync(MetadataKind.Music);

        Assert.AreEqual(2, acoustId.Asked, "MusicBrainz didn't answer, but both tracks were listened to.");
        Assert.HasCount(2, fixer.State(MetadataKind.Music).Reviews.Single().SoundMismatches);
    }

    [TestMethod]
    [DataRow(".mp3")]
    [DataRow(".flac")]
    public async Task A_title_with_curly_quotes_and_accents_is_written_and_reads_back(string extension)
    {
        var track = await MakeTrack(Path.Combine(Folder, "music", "Low Tide", "Harbour Lights"), "01 Pier" + extension, "Pier", 1);
        var tags = MusicTagReader.Read(track).Copy();
        tags.Title = "Pier’s “Night” Café";

        Assert.IsNull(await MusicTagWriter.WriteAsync(track, tags, null, MusicTagParts.Title), "The check reads the new file as what it is, not by its partial name.");
        Assert.AreEqual(tags.Title, MusicTagReader.Read(track).Title);
    }

    private static async Task UntilCaughtUp(MetadataFixerService fixer)
    {
        var state = fixer.State(MetadataKind.Music);

        for (var waited = 0; waited < 200 && (state.MusicBrainzLeft > 0 || state.Running); waited++)
        {
            await Task.Delay(50);
        }
    }

    [TestMethod]
    public async Task Albums_MusicBrainz_turned_away_are_asked_again_after_the_check_and_get_its_ids()
    {
        var library = Path.Combine(Folder, "music");
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "01 Pier.flac", "Pier", 1);
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "02 Gulls.flac", "Gulls", 2);

        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];

        var release =
            new MbRelease(ReleaseId, "Harbour Lights", "Low Tide", "2019", null, null,
                [new MbMedium(1, "Digital Media", [new MbTrack(1, "Pier", "Low Tide") { RecordingId = "rec-1" }, new MbTrack(2, "Gulls", "Low Tide") { RecordingId = "rec-2" }])]);

        var musicBrainz = new FakeMusicBrainz(release) { Reachable = false };
        var deezer = new FakeAlbumSource(MusicAlbumSources.Deezer, AppleAlbum("Harbour Lights") with { Id = "deezer:7", Source = MusicAlbumSources.Deezer });
        var fixer = Fixer(settings, musicBrainz, deezer);
        fixer.MusicCatchUpPause = TimeSpan.FromMilliseconds(100);

        await fixer.ScanAsync(MetadataKind.Music);

        var state = fixer.State(MetadataKind.Music);

        Assert.AreEqual(MusicAlbumSources.Deezer, state.Reviews.Single().MatchSource, "During the check, Deezer's tags without the ids.");
        Assert.AreEqual(1, state.MusicBrainzLeft, "It's waiting to ask MusicBrainz again.");

        // MusicBrainz answers again.
        musicBrainz.Reachable = true;
        await UntilCaughtUp(fixer);

        var review = state.Reviews.Single();

        Assert.AreEqual(0, state.MusicBrainzLeft);
        Assert.AreEqual(MusicAlbumSources.MusicBrainz, review.MatchSource);
        Assert.IsTrue(review.Changes.Any(change => change.Field == MetadataFields.Ids));
        Assert.IsNull(state.CatchUpNote);
    }

    [TestMethod]
    public async Task An_album_that_lacks_only_MusicBrainz_ids_is_waiting_not_not_found()
    {
        var library = Path.Combine(Folder, "music");
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "01 Pier.flac", "Pier", 1);
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "02 Gulls.flac", "Gulls", 2);

        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];

        // Only the ids are wanted.
        settings.Settings.MetadataRules.Kinds[MetadataKind.Music] =
            new MetadataKindRules { Off = MetadataFields.Album.Select(field => field.Key).Where(key => key != MetadataFields.Ids).ToList() };

        var deezer = new FakeAlbumSource(MusicAlbumSources.Deezer, AppleAlbum("Harbour Lights") with { Id = "deezer:7", Source = MusicAlbumSources.Deezer });
        var fixer = Fixer(settings, new FakeMusicBrainz { Reachable = false }, deezer);
        fixer.MusicCatchUpPause = TimeSpan.FromMinutes(5);

        await fixer.ScanAsync(MetadataKind.Music);

        var review = fixer.State(MetadataKind.Music).Reviews.Single();

        Assert.IsTrue(review.WaitingForMusicBrainz, "Deezer has it; only MusicBrainz's ids are missing.");
        Assert.IsEmpty(review.Changes);

        fixer.StopMusicCatchUp();
    }

    [TestMethod]
    public async Task Checking_one_album_again_updates_only_that_album_where_it_is_on_the_list()
    {
        var library = Path.Combine(Folder, "music");

        foreach (var name in new[] { "Album 1", "Album 2" })
        {
            await MakeTrack(Path.Combine(library, "Low Tide", name), "01 Pier.flac", "Pier", 1);
            await MakeTrack(Path.Combine(library, "Low Tide", name), "02 Gulls.flac", "Gulls", 2);
        }

        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];

        var musicBrainz = new FakeMusicBrainz(AppleAlbum("Harbour Lights") with { Id = ReleaseId, Source = MusicAlbumSources.MusicBrainz }) { Reachable = false };
        var fixer = Fixer(settings, musicBrainz, new FakeAlbumSource(MusicAlbumSources.Apple, AppleAlbum("Harbour Lights")));
        fixer.MusicCatchUpPause = TimeSpan.FromMinutes(5);

        await fixer.ScanAsync(MetadataKind.Music);
        fixer.StopMusicCatchUp();

        var state = fixer.State(MetadataKind.Music);
        var (first, second) = (state.Reviews[0], state.Reviews[1]);

        // Still no answer: it stays, and no longer says it's asked again by itself.
        await fixer.CheckAgainAsync(MetadataKind.Music, first.Item.Id);
        StringAssert.Contains(state.Reviews[0].Problem, "Check it again later");

        musicBrainz.Reachable = true;
        await fixer.CheckAgainAsync(MetadataKind.Music, first.Item.Id);

        Assert.HasCount(2, state.Reviews);
        Assert.AreEqual(first.Item.Id, state.Reviews[0].Item.Id, "It keeps its place.");
        Assert.AreEqual(MusicAlbumSources.MusicBrainz, state.Reviews[0].MatchSource);
        Assert.AreSame(second, state.Reviews[1], "The other album isn't looked at.");

        // MusicBrainz's answer isn't lost to a check it doesn't answer.
        musicBrainz.Reachable = false;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixer.CheckAgainAsync(MetadataKind.Music, first.Item.Id));
        Assert.AreEqual(MusicAlbumSources.MusicBrainz, state.Reviews[0].MatchSource);
    }

    [TestMethod]
    public async Task Going_back_to_MusicBrainz_gives_up_after_rounds_without_an_answer_and_says_so()
    {
        var library = Path.Combine(Folder, "music");
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "01 Pier.flac", "Pier", 1);
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "02 Gulls.flac", "Gulls", 2);

        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];

        var musicBrainz = new FakeMusicBrainz { Reachable = false };
        var deezer = new FakeAlbumSource(MusicAlbumSources.Deezer, AppleAlbum("Harbour Lights") with { Id = "deezer:7", Source = MusicAlbumSources.Deezer });
        var fixer = Fixer(settings, musicBrainz, deezer);
        fixer.MusicCatchUpPause = TimeSpan.FromMilliseconds(10);

        await fixer.ScanAsync(MetadataKind.Music);
        await UntilCaughtUp(fixer);

        var state = fixer.State(MetadataKind.Music);

        Assert.AreEqual(0, state.MusicBrainzLeft);
        Assert.AreEqual("MusicBrainz didn't answer for one album, so it has the other sites' tags but not its IDs. Check again later to add them.", state.CatchUpNote);
        Assert.AreEqual(MusicAlbumSources.Deezer, state.Reviews.Single().MatchSource, "Deezer's tags are still there to apply.");
    }

    [TestMethod]
    public async Task MusicBrainz_is_asked_last_by_barcode_for_its_ids_and_its_release_is_used()
    {
        var library = Path.Combine(Folder, "music");
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "01 Pier.flac", "Pier", 1);
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "02 Gulls.flac", "Gulls", 2);

        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];

        // The release is renamed so a search by name can't find it: only the barcode can.
        var release =
            new MbRelease(ReleaseId, "Harbour Lights (Deluxe)", "Low Tide", "2019", null, null,
                [new MbMedium(1, "Digital Media", [new MbTrack(1, "Pier", "Low Tide") { RecordingId = "rec-1" }, new MbTrack(2, "Gulls", "Low Tide") { RecordingId = "rec-2" }])])
            {
                ReleaseGroupId = "group-1",
                Barcode = "0123456789012"
            };

        var musicBrainz = new FakeMusicBrainz(release);
        var deezer = new FakeAlbumSource(MusicAlbumSources.Deezer, AppleAlbum("Harbour Lights") with { Id = "deezer:7", Source = MusicAlbumSources.Deezer, Barcode = "0123456789012" });
        var fixer = Fixer(settings, musicBrainz, deezer);

        await fixer.ScanAsync(MetadataKind.Music);

        var review = fixer.State(MetadataKind.Music).Reviews.Single();

        Assert.AreEqual(1, deezer.Searches, "Deezer is asked first.");
        Assert.AreEqual(1, musicBrainz.BarcodeLookups);
        Assert.AreEqual(0, musicBrainz.Searches, "The barcode found it: no search by name.");
        Assert.AreEqual(0, musicBrainz.GenreLookups, "Deezer's genres for the same album save asking.");
        Assert.AreEqual(MusicAlbumSources.MusicBrainz, review.MatchSource);
        Assert.IsTrue(review.Changes.Any(change => change.Field == MetadataFields.Ids), "MusicBrainz's release carries its ids.");
        Assert.AreEqual(ReleaseId, review.Album!.Tracks[0].New.MbAlbumId);
    }

    [TestMethod]
    public async Task MusicBrainz_is_not_asked_when_another_source_has_the_whole_album_and_no_ids_are_wanted()
    {
        var library = Path.Combine(Folder, "music");
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "01 Pier.flac", "Pier", 1);
        await MakeTrack(Path.Combine(library, "Low Tide", "Harbour Lights"), "02 Gulls.flac", "Gulls", 2);

        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];
        settings.Settings.MetadataRules.Kinds[MetadataKind.Music] = new MetadataKindRules { Off = [.. MetadataFields.OffByDefault, MetadataFields.Ids] };

        var musicBrainz = new FakeMusicBrainz();
        var deezer = new FakeAlbumSource(MusicAlbumSources.Deezer, AppleAlbum("Harbour Lights") with { Id = "deezer:7", Source = MusicAlbumSources.Deezer, Barcode = "0123456789012" });

        await Fixer(settings, musicBrainz, deezer).ScanAsync(MetadataKind.Music);

        Assert.AreEqual(0, musicBrainz.Searches + musicBrainz.BarcodeLookups);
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

    private static MbRelease Edition(string id, params string[] titles) =>
        new(id, "Harbour Lights", "Low Tide", "2019", null, null,
            [new MbMedium(1, "CD", [.. titles.Select((title, index) => new MbTrack(index + 1, title, "Low Tide"))])]);

    private async Task<(JellyfinSettings Settings, string Album)> MakeAlbum()
    {
        var library = Path.Combine(Folder, "music");
        var album = Path.Combine(library, "Low Tide", "Harbour Lights");
        await MakeTrack(album, "01 Pier.flac", "Pier", 1);
        await MakeTrack(album, "02 Gulls.flac", "Gulls", 2);

        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];
        settings.Settings.MusicTagsInFiles = true;
        settings.Settings.MetadataRules.For(MetadataKind.Music).Overwrite = true;

        return (settings, album);
    }

    private static string? IdIn(string album) => MusicTagReader.Read(Path.Combine(album, "01 Pier.flac")).MbAlbumId;

    private static List<MetadataApply> Everything(MetadataFixerService fixer) =>
        fixer.State(MetadataKind.Music).Reviews.Select(review => new MetadataApply(review, review.Changes.Select(change => change.Field).ToList())).ToList();

    [TestMethod]
    public async Task Resetting_the_music_history_finds_a_better_release_than_the_id_in_the_files()
    {
        const string better = "0f0f0f0f-1111-2222-3333-555555555555";
        var (settings, album) = await MakeAlbum();

        // An earlier match: a release with two tracks the folder hasn't got.
        var wrong = Edition(ReleaseId, "Pier", "Gulls", "Night Pier", "Lantern Bay");
        var first = Fixer(settings, new FakeMusicBrainz(wrong));
        await first.ScanAsync(MetadataKind.Music);
        var applied = await first.ApplyAsync(MetadataKind.Music, Everything(first));

        Assert.IsEmpty(applied.Problems);
        Assert.AreEqual(ReleaseId, IdIn(album));

        var fixer = Fixer(settings, new FakeMusicBrainz(Edition(better, "Pier", "Gulls"), wrong));
        await fixer.ScanAsync(MetadataKind.Music);

        Assert.IsEmpty(fixer.State(MetadataKind.Music).Reviews, "Before: the id in the files is gone by.");

        Assert.IsTrue(fixer.ResetMusicHistory());
        Assert.IsEmpty(fixer.Decisions(MetadataKind.Music));
        Assert.IsNull(fixer.State(MetadataKind.Music).FinishedUtc);
        Assert.HasCount(1, fixer.Undos(MetadataKind.Music), "Earlier changes can still be undone.");
        Assert.AreEqual(ReleaseId, IdIn(album), "The files aren't touched.");

        // After a restart too.
        fixer = Fixer(settings, new FakeMusicBrainz(Edition(better, "Pier", "Gulls"), wrong));
        Assert.IsNull(fixer.State(MetadataKind.Music).FinishedUtc, "The last check isn't brought back.");
        await fixer.ScanAsync(MetadataKind.Music);

        var ids = fixer.State(MetadataKind.Music).Reviews.Single().Changes.Single(change => change.Field == MetadataFields.Ids);
        CollectionAssert.AreEqual(new[] { $"release:{better}" }, ids.New.ToList());

        Assert.IsEmpty((await fixer.ApplyAsync(MetadataKind.Music, Everything(fixer))).Problems);
        Assert.AreEqual(better, IdIn(album));
    }

    [TestMethod]
    public async Task After_a_reset_an_album_keeps_its_release_on_a_tie_and_one_picked_by_hand_is_kept()
    {
        const string other = "0f0f0f0f-1111-2222-3333-666666666666";
        var (settings, album) = await MakeAlbum();
        var had = Edition(ReleaseId, "Pier", "Gulls");
        var first = Fixer(settings, new FakeMusicBrainz(had));
        await first.ScanAsync(MetadataKind.Music);
        await first.ApplyAsync(MetadataKind.Music, Everything(first));

        var fixer = Fixer(settings, new FakeMusicBrainz(Edition(other, "Pier", "Gulls"), had));
        fixer.ResetMusicHistory();
        await fixer.ScanAsync(MetadataKind.Music);

        Assert.IsEmpty(fixer.State(MetadataKind.Music).Reviews, "Another edition that fits just as well doesn't swap its ids.");

        // Picked by hand although it fits worse: later checks go by it.
        var bigger = Edition(other, "Pier", "Gulls", "Night Pier", "Lantern Bay");
        fixer = Fixer(settings, new FakeMusicBrainz(had, bigger));
        await fixer.RecheckAsync(MetadataKind.Music, album, other);
        Assert.IsEmpty((await fixer.ApplyAsync(MetadataKind.Music, Everything(fixer))).Problems);
        await fixer.ScanAsync(MetadataKind.Music);

        Assert.AreEqual(other, IdIn(album));
        Assert.IsEmpty(fixer.State(MetadataKind.Music).Reviews);
    }

    [TestMethod]
    public async Task A_reset_offers_what_was_declined_and_only_unlocks_albums_when_asked()
    {
        var (settings, album) = await MakeAlbum();
        var fixer = Fixer(settings, new FakeMusicBrainz(Edition(ReleaseId, "Pier", "Gulls")));
        await fixer.ScanAsync(MetadataKind.Music);

        var review = fixer.State(MetadataKind.Music).Reviews.Single();
        await fixer.ApplyAsync(MetadataKind.Music, [new MetadataApply(review, [MetadataFields.AlbumArtist])]);
        await fixer.ScanAsync(MetadataKind.Music);
        Assert.IsEmpty(fixer.State(MetadataKind.Music).Reviews, "The rest was left unticked.");

        fixer.Lock(MetadataKind.Movies, Path.Combine(Folder, "movies"));
        fixer.Lock(MetadataKind.Music, album);
        fixer.ResetMusicHistory();
        await fixer.ScanAsync(MetadataKind.Music);
        Assert.IsEmpty(fixer.State(MetadataKind.Music).Reviews, "Left as it is.");

        fixer.ResetMusicHistory(unlock: true);
        await fixer.ScanAsync(MetadataKind.Music);

        Assert.IsTrue(fixer.State(MetadataKind.Music).Reviews.Single().Changes.Any(change => change.Field == MetadataFields.Ids));
        Assert.HasCount(1, fixer.Locked(MetadataKind.Movies), "Only music is reset.");
    }
}

[TestClass]
public class MusicAlbumSourceTests
{
    private static List<MusicTrack> Tracks(string album, params string[] titles) =>
        titles.Select((title, index) => new MusicTrack
        {
            Path = $@"C:\m\Low Tide\{album}\{index + 1:00} {title}.flac",
            Folder = $@"C:\m\Low Tide\{album}",
            Extension = ".flac",
            Tags = new MusicTags { Title = title, Artist = "Low Tide", Album = album, Track = index + 1 }
        }).ToList();

    private static MbRelease Release(string id, string title, params string[] titles) =>
        new(id, title, "Low Tide", "2019", null, null,
            [new MbMedium(1, "CD", titles.Select((name, index) => new MbTrack(index + 1, name, "Low Tide")).ToList())]);

    [TestMethod]
    public async Task The_lookup_stops_at_the_first_release_that_is_exactly_the_folder()
    {
        var tracks = Tracks("Harbour Lights", "Pier", "Gulls");

        var source =
            new MetadataMusicServiceTests.FakeMusicBrainz(
                Release("a", "Harbour Lights", "Pier", "Gulls"),
                Release("b", "Harbour Lights", "Pier", "Gulls", "Bonus"));

        var found = await MusicAlbumLookup.FindAsync(source, tracks, @"C:\m\Low Tide\Harbour Lights", max: 3, firstFit: true);

        Assert.AreEqual("a", found.Single().Release.Id);
        Assert.AreEqual(1, source.Fetched, "The second release's track list was never needed.");

        var all = await MusicAlbumLookup.FindAsync(source, tracks, @"C:\m\Low Tide\Harbour Lights", max: 3);

        Assert.HasCount(2, all, "Without firstFit every candidate is fetched, for a choice.");
    }

    [TestMethod]
    public async Task The_plain_name_is_only_searched_when_the_full_one_found_nothing_that_fits()
    {
        var tracks = Tracks("Harbour Lights (Deluxe Edition)", "Pier", "Gulls");
        var source = new MetadataMusicServiceTests.FakeMusicBrainz(Release("a", "Harbour Lights", "Pier", "Gulls"));

        var found = await MusicAlbumLookup.FindAsync(source, tracks, @"C:\m\Low Tide\Harbour Lights (Deluxe Edition)", firstFit: true);

        Assert.AreEqual("a", found.Single().Release.Id);
        Assert.AreEqual(2, source.Searches, "The full name, then the plain one.");
    }

    [TestMethod]
    public async Task Another_sites_album_of_the_same_name_by_someone_else_is_not_taken()
    {
        var tracks = Tracks("Harbour Lights", "Pier", "Gulls");

        var cover =
            new MbRelease("apple:7", "Harbour Lights", "Quiet Keys Piano", "2020", null, null,
                [new MbMedium(1, null, [new MbTrack(1, "Pier", "Quiet Keys Piano"), new MbTrack(2, "Gulls", "Quiet Keys Piano")])])
            {
                Source = MusicAlbumSources.Apple
            };

        var source = new MetadataMusicServiceTests.FakeAlbumSource(MusicAlbumSources.Apple, cover);

        Assert.IsEmpty(await MusicAlbumLookup.FindAsync(source, tracks, @"C:\m\Low Tide\Harbour Lights", firstFit: true));
    }

    [TestMethod]
    public void A_release_from_another_site_never_gives_MusicBrainz_ids()
    {
        var tracks = Tracks("Harbour Lights", "Pier");
        var release = Release("apple:42", "Harbour Lights", "Pier");
        var apple = new MbRelease(release.Id, release.Title, release.Artist, release.Year, null, null, release.Media) { Source = MusicAlbumSources.Apple, ReleaseGroupId = "x" };

        var proposal = MusicBrainzMatcher.Match(tracks, apple).Tracks.Single().NewTags;

        Assert.IsNull(proposal.MbAlbumId);
        Assert.IsNull(proposal.MbReleaseGroupId);
        Assert.AreEqual("Pier", proposal.Title);
    }

    [TestMethod]
    public void An_iTunes_album_lookup_becomes_a_release()
    {
        using var json = JsonDocument.Parse("""
            {"resultCount":4,"results":[
              {"wrapperType":"collection","collectionId":42,"collectionName":"Harbour Lights - EP","artistName":"Low Tide","releaseDate":"2020-03-06T08:00:00Z","primaryGenreName":"Folk","collectionViewUrl":"https://music.example/album/42?uo=4"},
              {"wrapperType":"track","kind":"song","trackName":"Gulls","artistName":"Low Tide","discNumber":1,"trackNumber":2},
              {"wrapperType":"track","kind":"song","trackName":"Pier","artistName":"Low Tide","discNumber":1,"trackNumber":1},
              {"wrapperType":"track","kind":"song","trackName":"Lantern","artistName":"Low Tide feat. Shore","discNumber":2,"trackNumber":1}
            ]}
            """);

        var release = AppleMusicClient.Parse(json.RootElement)!;

        Assert.AreEqual("apple:42", release.Id);
        Assert.AreEqual("Harbour Lights", release.Title, "The store's \" - EP\" isn't the album's name.");
        Assert.AreEqual("2020", release.Year);
        Assert.AreEqual(MusicAlbumSources.Apple, release.Source);
        Assert.AreEqual("https://music.example/album/42", release.Url);
        CollectionAssert.AreEqual(new[] { "Folk" }, release.Genres.ToList());
        Assert.HasCount(2, release.Media);
        CollectionAssert.AreEqual(new[] { "Pier", "Gulls" }, release.Media[0].Tracks.Select(track => track.Title).ToList());
        Assert.AreEqual("Low Tide feat. Shore", release.Media[1].Tracks.Single().Artist);
    }

    [TestMethod]
    public void iTunes_candidates_put_censored_editions_last_and_the_closest_track_count_first()
    {
        using var json = JsonDocument.Parse("""
            {"results":[
              {"wrapperType":"collection","collectionId":1,"trackCount":12,"collectionExplicitness":"cleaned","releaseDate":"2019-01-01T00:00:00Z"},
              {"wrapperType":"collection","collectionId":2,"trackCount":20,"collectionExplicitness":"explicit","releaseDate":"2021-01-01T00:00:00Z"},
              {"wrapperType":"collection","collectionId":3,"trackCount":12,"collectionExplicitness":"explicit","releaseDate":"2019-01-01T00:00:00Z"},
              {"wrapperType":"artist","artistId":9}
            ]}
            """);

        CollectionAssert.AreEqual(new long[] { 3, 2, 1 }, AppleMusicClient.Candidates(json.RootElement, 12, "2019"));
    }

    [TestMethod]
    public void A_Deezer_album_and_its_tracks_become_a_release()
    {
        using var album = JsonDocument.Parse("""
            {"id":42,"title":"Harbour Lights","link":"https://music.example/album/42","release_date":"2020-03-06","upc":"0123456789012",
             "artist":{"name":"Low Tide"},"genres":{"data":[{"name":"Folk"},{"name":"Pop"}]}}
            """);
        using var tracks = JsonDocument.Parse("""
            {"data":[
              {"title":"Gulls","track_position":2,"disk_number":1,"artist":{"name":"Low Tide"}},
              {"title":"Pier","track_position":1,"disk_number":1,"artist":{"name":"Low Tide"}},
              {"title":"Lantern","track_position":1,"disk_number":2,"artist":{"name":"Low Tide feat. Shore"}}
            ],"total":3}
            """);

        var release = DeezerMusicClient.Parse(album.RootElement, tracks.RootElement)!;

        Assert.AreEqual("deezer:42", release.Id);
        Assert.AreEqual("Harbour Lights", release.Title);
        Assert.AreEqual("Low Tide", release.Artist);
        Assert.AreEqual("2020", release.Year);
        Assert.AreEqual(MusicAlbumSources.Deezer, release.Source);
        Assert.AreEqual("0123456789012", release.Barcode, "Its barcode finds it on MusicBrainz.");
        Assert.AreEqual("https://music.example/album/42", release.Url);
        CollectionAssert.AreEqual(new[] { "Folk", "Pop" }, release.Genres.ToList());
        Assert.HasCount(2, release.Media);
        CollectionAssert.AreEqual(new[] { "Pier", "Gulls" }, release.Media[0].Tracks.Select(track => track.Title).ToList());
        Assert.AreEqual("Low Tide feat. Shore", release.Media[1].Tracks.Single().Artist);

        using var empty = JsonDocument.Parse("""{"data":[]}""");

        Assert.IsNull(DeezerMusicClient.Parse(album.RootElement, empty.RootElement), "No tracks, nothing to match.");
    }

    [TestMethod]
    public void Deezer_candidates_put_the_closest_track_count_first_and_fewer_tracks_last()
    {
        using var json = JsonDocument.Parse("""
            {"data":[
              {"id":1,"nb_tracks":9},
              {"id":2,"nb_tracks":14},
              {"id":3,"nb_tracks":12},
              {"id":4,"nb_tracks":1}
            ]}
            """);

        CollectionAssert.AreEqual(new long[] { 3, 2, 1 }, DeezerMusicClient.Candidates(json.RootElement, 12));
    }

    [TestMethod]
    public void Deezer_candidates_by_the_folders_artist_come_first()
    {
        using var json = JsonDocument.Parse("""
            {"data":[
              {"id":1,"nb_tracks":8,"artist":{"name":"Someone Else"}},
              {"id":2,"nb_tracks":11,"artist":{"name":"Low Tide"}},
              {"id":3,"nb_tracks":8,"artist":{"name":"Another Band"}}
            ]}
            """);

        Assert.AreEqual(2, DeezerMusicClient.Candidates(json.RootElement, 8, "Low Tide")[0], "A plain search finds others' albums of that name too.");
    }

    [TestMethod]
    public void The_store_name_of_a_single_or_EP_is_the_album_name()
    {
        Assert.AreEqual("Pier", AppleMusicClient.AlbumName("Pier - Single"));
        Assert.AreEqual("Harbour Lights", AppleMusicClient.AlbumName("Harbour Lights - EP"));
        Assert.AreEqual("Ep - Live", AppleMusicClient.AlbumName("Ep - Live"));
    }
}

[TestClass]
public class MetadataNightlyTests
{
    private static MetadataReview Review(string id, MetadataMatch match, bool changes = true, bool question = false) =>
        new()
        {
            Item = new MetadataItem { Id = id, Kind = MetadataKind.Movies, Name = id, Path = id },
            Match = match,
            Changes = changes ? [new MetadataChange(MetadataFields.Plot, [], ["A quiet film."], "TMDB")] : [],
            Questions = question ? [new MetadataTrackQuestion("t", null, 1, "Pier", "Gulls")] : []
        };

    [TestMethod]
    public void Only_exact_matches_with_nothing_to_ask_are_applied_by_themselves()
    {
        var applied =
            NightlyApply.Exact(
            [
                Review("exact", MetadataMatch.Exact),
                Review("check", MetadataMatch.Unsure),
                Review("none", MetadataMatch.None, changes: false),
                Review("asks", MetadataMatch.Exact, question: true),
                Review("nothing to change", MetadataMatch.Exact, changes: false)
            ]);

        Assert.AreEqual("exact", applied.Single().Review.Item.Id);
        CollectionAssert.AreEqual(new[] { MetadataFields.Plot }, applied.Single().Fields.ToList(), "Every change it has.");
    }

    [TestMethod]
    public void Nightly_checks_start_off_at_three_and_apply_exact_matches()
    {
        var rules = new MetadataRules();

        Assert.AreEqual("03:00", rules.NightlyTime);
        Assert.IsTrue(rules.ApplyExactNightly);
        Assert.IsFalse(rules.For(MetadataKind.Movies).CheckNightly, "Each tab is switched on by hand.");
    }

    [TestMethod]
    public void Only_what_needs_someone_is_counted_to_review()
    {
        var film = new MetadataReview
        {
            Item = new MetadataItem { Id = "film", Kind = MetadataKind.Tv, Name = "film", Path = "film" },
            Match = MetadataMatch.Exact,
            Film = new MetadataFilm("A Film (2001)", null, null)
        };
        var waiting = Review("waiting", MetadataMatch.Exact, changes: false);
        waiting.WaitingForMusicBrainz = true;

        MetadataReview[] reviews =
        [
            Review("exact", MetadataMatch.Exact),
            Review("check", MetadataMatch.Unsure),
            Review("asks", MetadataMatch.Exact, changes: false, question: true),
            film,
            Review("none", MetadataMatch.None, changes: false),
            Review("needs a look", MetadataMatch.Unsure, changes: false),
            waiting
        ];

        Assert.AreEqual(4, MetadataLists.ToReview(reviews));
        CollectionAssert.AreEqual(new[] { "none", "needs a look" }, MetadataLists.On(reviews, MetadataList.NotFound).Select(review => review.Item.Id).ToList());
        Assert.AreEqual("waiting", MetadataLists.On(reviews, MetadataList.Waiting).Single().Item.Id);
    }
}

[TestClass]
public class MetadataResultsTests : TempFolderTest
{
    [TestMethod]
    public void An_albums_review_is_kept_whole_tracks_questions_and_all()
    {
        var item = new MetadataItem { Id = "album", Kind = MetadataKind.Music, Name = "Low Tide - Harbour Lights", Path = "album", Current = new() { [MetadataFields.Title] = ["Harbour Lights"] } };

        var state =
            new MetadataScanState
            {
                FinishedUtc = new DateTime(2026, 12, 2, 3, 0, 0, DateTimeKind.Utc),
                Complete = 4,
                Reviews =
                [
                    new MetadataReview
                    {
                        Item = item,
                        Match = MetadataMatch.Unsure,
                        MatchSource = MusicAlbumSources.MusicBrainz,
                        MatchId = "rel-1",
                        Changes = [new MetadataChange(MetadataFields.TrackTitles, ["01 Pier"], ["01 Pier Lights"], MusicAlbumSources.MusicBrainz)],
                        Album = new MetadataAlbum([new MetadataAlbumTrack("01.flac", new MusicTags { Title = "Pier" }, new MusicTags { Title = "Pier Lights" }, [MetadataFields.TrackTitles])]),
                        Questions = [new MetadataTrackQuestion("01.flac", null, 1, "Pier", "Pier Lights")],
                        WaitingForMusicBrainz = false
                    }
                ]
            };

        var file = Path.Combine(Folder, "results.json");

        Assert.IsTrue(JsonFileStore.Save(file, state));

        var kept = JsonFileStore.Load<MetadataScanState>(file)!;
        var review = kept.Reviews.Single();

        Assert.AreEqual(4, kept.Complete);
        Assert.AreEqual(state.FinishedUtc, kept.FinishedUtc);
        Assert.AreEqual("Pier Lights", review.Album!.Tracks.Single().New.Title);
        Assert.AreEqual("Pier", review.Questions.Single().Yours);
        Assert.AreEqual("rel-1", review.MatchId);
        Assert.AreEqual("Harbour Lights", review.Item.Get(MetadataFields.Title).Single());
    }
}

[TestClass]
public class MusicNameTests
{
    [TestMethod]
    public void An_album_folders_name_gives_its_artist_album_and_year()
    {
        Assert.AreEqual(("Low Tide", "Harbour Lights", "2019"), MusicAlbumLookup.FromFolderName("Low Tide - Harbour Lights (2019)"));
        Assert.AreEqual(((string?)null, "Harbour Lights", "2019"), MusicAlbumLookup.FromFolderName("Harbour Lights [2019]"));
        Assert.AreEqual(((string?)null, "Harbour Lights", (string?)null), MusicAlbumLookup.FromFolderName("Harbour Lights"));
        Assert.AreEqual(("Low Tide", "Harbour Lights (Demos 1991)", (string?)null), MusicAlbumLookup.FromFolderName("Low Tide - Harbour Lights (Demos 1991)"), "A year inside other words is part of the name.");
    }

    [TestMethod]
    public void Without_tags_the_folders_name_is_used_before_the_folder_above_it()
    {
        var folder = Path.Combine(@"R:\Music\NA", "Low Tide - Harbour Lights (2019)");
        var track = new MusicTrack { Path = Path.Combine(folder, "01 - Pier.flac"), Folder = folder, Extension = ".flac", Tags = new MusicTags() };

        Assert.AreEqual(("Low Tide", "Harbour Lights", "2019"), MusicAlbumLookup.Guess([track], folder), "Not \"NA\", the folder it's kept in.");
    }

    [TestMethod]
    public void A_track_without_tags_is_known_by_its_file_names_title()
    {
        Assert.AreEqual("Pier", MusicAnalyzer.TitleFromFileName(@"R:\x\01 - Pier.flac"));
        Assert.AreEqual("Pier", MusicAnalyzer.TitleFromFileName(@"R:\x\01. Pier.mp3"));
        Assert.AreEqual("Pier", MusicAnalyzer.TitleFromFileName(@"R:\x\01 - Low Tide - Pier.mp3"));
        Assert.AreEqual("Pier", MusicAnalyzer.TitleFromFileName(@"R:\x\Pier.mp3"));
    }
}
