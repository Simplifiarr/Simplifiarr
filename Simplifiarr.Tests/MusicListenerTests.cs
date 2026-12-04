using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Services.Metadata;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

[TestClass]
public class MusicListenerTests : TempFolderTest
{
    private sealed class FakeAcoustId(Func<string, HeardTrack?> answer) : IAcoustIdClient
    {
        public int Asked { get; private set; }

        public Task<HeardTrack?> LookupAsync(string appKey, string? userKey, string fingerprint, int seconds, MusicLookupAnswer? lookupAnswer = null, CancellationToken cancellationToken = default)
        {
            Asked++;

            return Task.FromResult(answer(fingerprint));
        }
    }

    private static HeardTrack Heard(string recording, params string[] releases) =>
        new(0.95, [new HeardRecording(recording, "Pier", "Low Tide", releases)]);

    private MusicTrack Track(string name, string? title = null, int? number = null)
    {
        var path = Path.Combine(Folder, name);
        File.WriteAllText(path, name);

        return new MusicTrack { Path = path, Folder = Folder, Extension = ".flac", Tags = new MusicTags { Title = title, Track = number } };
    }

    private (MusicListener Listener, FakeAcoustId AcoustId, Func<int> Listened) Listener(Func<string, HeardTrack?> answer, string key = "app-key")
    {
        var listened = 0;
        var acoustId = new FakeAcoustId(answer);
        var settings = new CustomLibrarySettings(new SimplifiarrSettings { AcoustIdApiKey = key });

        var listener = new MusicListener(
            acoustId,
            settings,
            Folder,
            findFfmpeg: () => "ffmpeg.exe",
            fingerprint: (_, path) =>
            {
                listened++;

                return ("FP-" + Path.GetFileName(path), 200);
            },
            supported: _ => true);

        return (listener, acoustId, () => listened);
    }

    [TestMethod]
    public async Task A_track_is_listened_to_and_looked_up_once_until_it_changes()
    {
        var pier = Track("01.flac");
        var (listener, acoustId, listened) = Listener(_ => Heard("rec-pier", "release-a"));

        var first = await listener.HearAsync([pier]);
        Assert.AreEqual("rec-pier", first.Tracks[pier.Path].Recordings[0].Id);

        // Kept in a file: a new listener (after a restart) asks nothing again.
        var (again, acoustIdAgain, listenedAgain) = Listener(_ => null);
        var second = await again.HearAsync([pier]);

        Assert.AreEqual("rec-pier", second.Tracks[pier.Path].Recordings[0].Id);
        Assert.AreEqual(1, listened());
        Assert.AreEqual(1, acoustId.Asked);
        Assert.AreEqual(0, listenedAgain());
        Assert.AreEqual(0, acoustIdAgain.Asked);

        // Changed, it's a new track.
        File.WriteAllText(pier.Path, "a different recording, longer");
        await again.HearAsync([pier]);
        Assert.AreEqual(1, listenedAgain());
        Assert.AreEqual(1, acoustIdAgain.Asked);
    }

    [TestMethod]
    public async Task Without_a_key_nothing_is_listened_to()
    {
        var (listener, acoustId, listened) = Listener(_ => Heard("rec"), key: " ");

        var hearing = await listener.HearAsync([Track("01.flac")]);

        Assert.IsEmpty(hearing.Tracks);
        StringAssert.Contains(hearing.Problem, "No AcoustID key");
        Assert.AreEqual(0, listened());
        Assert.AreEqual(0, acoustId.Asked);
    }

    [TestMethod]
    public async Task A_refused_key_stops_the_asking_and_says_why()
    {
        var (listener, acoustId, _) = Listener(_ => throw new InvalidOperationException("AcoustID refused it: invalid API key."));

        var hearing = await listener.HearAsync([Track("01.flac"), Track("02.flac"), Track("03.flac")]);

        Assert.AreEqual(1, acoustId.Asked);
        StringAssert.Contains(hearing.Problem, "invalid API key");
    }

    [TestMethod]
    public async Task The_release_most_tracks_were_heard_on_comes_first()
    {
        var one = Track("01.flac");
        var two = Track("02.flac");
        var (listener, _, _) = Listener(fingerprint => fingerprint.EndsWith("01.flac") ? Heard("rec-1", "single", "album") : Heard("rec-2", "album", "best-of"));

        var hearing = await listener.HearAsync([one, two]);

        Assert.AreEqual("album", hearing.Releases[0]);
        Assert.Contains("rec-2", hearing.Recordings[two.Path]);
    }

    [TestMethod]
    public void A_track_heard_as_a_recording_is_lined_up_by_it_whatever_its_name()
    {
        // A cut-off file name and no tags: no title would line it up.
        var cut = new MusicTrack { Path = Path.Combine(Folder, "01 Acquiesce (Live at G-Mex 199.flac"), Folder = Folder, Tags = new MusicTags() };
        var other = new MusicTrack { Path = Path.Combine(Folder, "02 Something.flac"), Folder = Folder, Tags = new MusicTags { Title = "Something" } };

        var release = new MbRelease("rel", "Live at G-Mex", "Oasis-like", "1998", null, null,
            [new MbMedium(1, "CD", [new MbTrack(1, "Wonderwall (Live at G-Mex 1998)", "X") { RecordingId = "rec-w" }, new MbTrack(2, "Acquiesce (Live at G-Mex 1998)", "X") { RecordingId = "rec-a" }])]);

        var heard = new Dictionary<string, IReadOnlySet<string>> { [cut.Path] = new HashSet<string> { "rec-a" } };

        var match = MusicBrainzMatcher.Match([cut, other], release, heard: heard);
        var proposal = match.Tracks.Single(track => track.Path == cut.Path);

        Assert.AreEqual(MusicTrackMatchedBy.Sound, proposal.By);
        Assert.AreEqual("Acquiesce (Live at G-Mex 1998)", proposal.NewTags.Title);
        Assert.AreEqual(2, proposal.NewTags.Track, "Its place on the release, not the number in its name.");
    }

    [TestMethod]
    public void AcoustIDs_answer_is_read_and_a_refusal_says_why()
    {
        const string json = """
            {"status":"ok","results":[
              {"id":"a","score":0.4,"recordings":[{"id":"low"}]},
              {"id":"b","score":0.97,"recordings":[{"id":"rec","title":"Pier","artists":[{"name":"Low Tide"},{"name":"Gulls"}],"releases":[{"id":"r1"},{"id":"r2"}]}]}
            ]}
            """;

        var heard = AcoustIdClient.Parse(json)!;

        Assert.AreEqual(0.97, heard.Score);
        Assert.AreEqual("Pier", heard.Recordings[0].Title);
        Assert.AreEqual("Low Tide, Gulls", heard.Recordings[0].Artist);
        CollectionAssert.AreEqual(new[] { "r1", "r2" }, heard.Recordings[0].ReleaseIds.ToList());

        Assert.IsNull(AcoustIdClient.Parse("""{"status":"ok","results":[{"id":"a","score":0.9}]}"""), "Known sound, but no recording: nothing to go on.");

        var refused = Assert.ThrowsExactly<InvalidOperationException>(() => AcoustIdClient.Parse("""{"status":"error","error":{"code":4,"message":"invalid API key"}}"""));
        StringAssert.Contains(refused.Message, "invalid API key");
    }

    [TestMethod]
    public void The_length_is_read_from_ffmpegs_output()
    {
        Assert.AreEqual(284, Chromaprint.Length("Input #0, flac, from 'x.flac':\n  Duration: 00:04:44.40, start: 0.000000, bitrate: 900 kb/s"));
        Assert.AreEqual(3725, Chromaprint.Length("  Duration: 01:02:04.60, bitrate"));
        Assert.IsNull(Chromaprint.Length("nothing here"));
    }

    [TestMethod]
    public void A_track_that_sounds_like_another_song_is_listed_and_nothing_else_is()
    {
        MusicTrack Tagged(string name, string? title, string? recording = null) =>
            new() { Path = Path.Combine(Folder, name), Folder = Folder, Tags = new MusicTags { Title = title, MbRecordingId = recording } };

        var wrong = Tagged("01.flac", "Airbag");
        var remaster = Tagged("02.flac", "Paranoid Android (Remastered)");
        var byId = Tagged("03.flac", "Lucky (Live)", recording: "rec-lucky-live");
        var untitled = Tagged("04.flac", null);
        var fixing = Tagged("05.flac", "Let Do");

        HeardTrack As(string id, string title) => new(0.95, [new HeardRecording(id, title, "Radiohead", [])]);

        var hearing = new MusicHearing(new Dictionary<string, HeardTrack>
        {
            [wrong.Path] = As("rec-lucky", "Lucky"),
            [remaster.Path] = As("rec-pa", "Paranoid Android"),
            [byId.Path] = new(0.9, [new HeardRecording("rec-lucky-live", "Lucky", "Radiohead", []), new HeardRecording("rec-other", "Something", null, [])]),
            [untitled.Path] = As("rec-x", "Exit Music (For A Film)"),
            [fixing.Path] = As("rec-ld", "Let Down")
        });

        var mismatches = MusicListener.Mismatches([wrong, remaster, byId, untitled, fixing], hearing, new Dictionary<string, string?> { [fixing.Path] = "Let Down" });

        Assert.HasCount(1, mismatches, "Same song in other words, its own recording, no title, or about to get the heard title: none of those.");
        Assert.AreEqual(wrong.Path, mismatches[0].Path);
        Assert.AreEqual("Airbag", mismatches[0].Tagged);
        Assert.AreEqual("Lucky (Radiohead)", mismatches[0].Heard);
    }

    [TestMethod]
    public void A_sound_mismatch_is_to_review_and_never_applied_by_the_nightly_run()
    {
        var review = new MetadataReview
        {
            Item = new MetadataItem { Id = "a", Kind = MetadataKind.Music, Name = "a", Path = "a" },
            Match = MetadataMatch.Exact,
            Changes = [new MetadataChange(MetadataFields.Year, [], ["1997"], "MusicBrainz")],
            SoundMismatches = [new MetadataSoundMismatch("a/01.flac", "Airbag", "Lucky")]
        };

        Assert.AreEqual(MetadataList.ToReview, MetadataLists.Of(review));
        Assert.IsEmpty(NightlyApply.Exact([review]));
    }
}
