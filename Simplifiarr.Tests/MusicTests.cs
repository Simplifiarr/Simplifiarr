using System.Diagnostics;
using System.Text;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

[TestClass]
public class MusicAnalyzerTests
{
    private const string Root = @"M:\Music";

    private static MusicTrack Track(string relative, string? album, string? artist = "Low Tide", int? track = null, string? albumArtist = null, string? year = null, long size = 5_000_000)
    {
        var path = Path.Combine(Root, relative);

        return new MusicTrack
        {
            Path = path,
            Folder = Path.GetDirectoryName(path)!,
            Extension = Path.GetExtension(path),
            SizeBytes = size,
            LibraryRoot = Root,
            Tags = new MusicTags { Title = Path.GetFileNameWithoutExtension(path), Artist = artist, AlbumArtist = albumArtist, Album = album, Track = track, Year = year }
        };
    }

    private static List<MusicIssue> Analyze(IReadOnlyList<MusicTrack> tracks, IReadOnlyList<string>? others = null, IReadOnlyList<string>? empty = null) =>
        MusicAnalyzer.Analyze([Root], tracks, others ?? [], empty ?? []);

    [TestMethod]
    public void A_well_named_album_has_nothing_wrong()
    {
        var tracks = new[]
        {
            Track(@"Low Tide\Harbour Lights (2019)\01 Pier.flac", "Harbour Lights", track: 1, year: "2019"),
            Track(@"Low Tide\Harbour Lights (2019)\02 Gulls.flac", "Harbour Lights", track: 2, year: "2019")
        };

        Assert.IsEmpty(Analyze(tracks));
    }

    [TestMethod]
    public void An_album_folder_without_its_year_is_renamed_where_it_is()
    {
        var tracks = new[]
        {
            Track(@"Low Tide\Harbour Lights [FLAC]\01 Pier.flac", "Harbour Lights", track: 1, year: "2019-05-03"),
            Track(@"Low Tide\Harbour Lights [FLAC]\02 Gulls.flac", "Harbour Lights", track: 2, year: "2019-05-03")
        };

        var issue = Analyze(tracks).Single(found => found.Kind == MusicIssueKind.Folder);

        Assert.AreEqual(Path.Combine(Root, "Low Tide", "Harbour Lights (2019)", "01 Pier.flac"), issue.Moves[0].To);
        StringAssert.Contains(issue.Detail, "Lidarr");
    }

    [TestMethod]
    public void Artist_dash_album_folders_straight_in_the_library_go_in_their_artists_folder()
    {
        var tracks = new[]
        {
            Track(@"Low Tide - Harbour Lights\01 Pier.mp3", "Harbour Lights", track: 1),
            Track(@"Low Tide - Harbour Lights\02 Gulls.mp3", "Harbour Lights", track: 2)
        };

        var issue = Analyze(tracks).Single(found => found.Kind == MusicIssueKind.Folder);

        Assert.AreEqual(Path.Combine(Root, "Low Tide", "Harbour Lights", "01 Pier.mp3"), issue.Moves[0].To);
    }

    [TestMethod]
    public void Disc_folders_named_as_lidarr_names_them_belong_to_their_album()
    {
        var tracks = new[]
        {
            Track(@"Low Tide\Harbour Lights\CD 01\01 Pier.flac", "Harbour Lights", track: 1),
            Track(@"Low Tide\Harbour Lights\CD 02\01 Gulls.flac", "Harbour Lights", track: 1)
        };

        tracks[1].Tags.Disc = 2;

        Assert.IsEmpty(Analyze(tracks));
    }

    [TestMethod]
    public void Discs_are_put_in_cd_folders_inside_their_album()
    {
        var tracks = new[]
        {
            Track(@"Low Tide\Harbour Lights\CD1\01 Pier.flac", "Harbour Lights", track: 1),
            Track(@"Low Tide\Harbour Lights\02 Gulls.flac", "Harbour Lights", track: 1)
        };

        tracks[1].Tags.Disc = 2;

        var issue = Analyze(tracks).Single(found => found.Kind == MusicIssueKind.Folder);

        Assert.StartsWith("discs|", issue.Key);
        CollectionAssert.AreEquivalent(
            new[] { Path.Combine(Root, "Low Tide", "Harbour Lights", "CD 01", "01 Pier.flac"), Path.Combine(Root, "Low Tide", "Harbour Lights", "CD 02", "02 Gulls.flac") },
            issue.Moves.Select(move => move.To).ToList());
    }

    [TestMethod]
    public void An_album_of_one_disc_comes_out_of_its_disc_folder()
    {
        var tracks = new[] { Track(@"Low Tide\Harbour Lights\CD1\01 Pier.flac", "Harbour Lights", track: 1), Track(@"Low Tide\Harbour Lights\CD1\02 Gulls.flac", "Harbour Lights", track: 2) };

        var issue = Analyze(tracks).Single(found => found.Kind == MusicIssueKind.Folder);

        Assert.AreEqual(Path.Combine(Root, "Low Tide", "Harbour Lights", "01 Pier.flac"), issue.Moves[0].To);
    }

    [TestMethod]
    public void Lidarrs_own_naming_is_followed()
    {
        var layout = MusicLayout.FromLidarr("{Artist NameThe}", "{Album Title} [{Release Year}]/{track:00} {Track Title}", "{Album Title} [{Release Year}]/Disc {medium:0}/{track:00} {Track Title}");

        Assert.AreEqual("Gulls, The", layout.ArtistFolder("The Gulls"));
        Assert.AreEqual("Harbour Lights [2019]", layout.AlbumFolder("Harbour Lights", "2019", "The Gulls"));
        Assert.AreEqual("Harbour Lights", layout.AlbumFolder("Harbour Lights", null, "The Gulls"), "No year: no empty brackets.");
        Assert.AreEqual("Disc 2", layout.DiscFolder(2));
        Assert.AreEqual("CD 02", MusicLayout.Default.DiscFolder(2));
        Assert.AreEqual(MusicLayout.Default.AlbumFormat, MusicLayout.FromLidarr("{Artist Name}", "{Album Genre}/{track:00}", null).AlbumFormat, "A token tags can't fill in: the standard naming.");
    }

    [TestMethod]
    public void Tracks_loose_in_the_library_are_tidied_into_artist_and_album_folders()
    {
        var issue = Analyze([Track(@"Pier.mp3", "Harbour Lights", track: 1, year: "2019")]).Single(found => found.Kind == MusicIssueKind.Folder);

        Assert.AreEqual(Path.Combine(Root, "Low Tide", "Harbour Lights (2019)", "Pier.mp3"), issue.Moves.Single().To);
    }

    [TestMethod]
    public void Many_albums_in_one_folder_are_split_into_their_own_folders()
    {
        var tracks = new[]
        {
            Track(@"Downloads mix\a.mp3", "First", track: 1),
            Track(@"Downloads mix\b.mp3", "Second", track: 1),
            Track(@"Downloads mix\c.mp3", "Third", track: 1)
        };

        var issue = Analyze(tracks).Single(found => found.Kind == MusicIssueKind.Folder);

        StringAssert.Contains(issue.Title, "3 albums in one folder");
        Assert.HasCount(3, issue.Moves.Select(move => Path.GetDirectoryName(move.To)).Distinct());
    }

    [TestMethod]
    public void A_folder_that_doesnt_name_its_album_is_moved_to_a_proper_name()
    {
        var tracks = new[]
        {
            Track(@"Low Tide\New Folder (3)\01 Pier.flac", "Harbour Lights", track: 1),
            Track(@"Low Tide\New Folder (3)\02 Gulls.flac", "Harbour Lights", track: 2)
        };

        var issue = Analyze(tracks).Single(found => found.Kind == MusicIssueKind.Folder);

        StringAssert.Contains(issue.Title, "misnamed");
        Assert.AreEqual(Path.Combine(Root, "Low Tide", "Harbour Lights", "01 Pier.flac"), issue.Moves[0].To);
    }

    [TestMethod]
    public void The_same_album_in_two_folders_keeps_the_lossless_copy()
    {
        var tracks = new[]
        {
            Track(@"Low Tide\Harbour Lights\01.mp3", "Harbour Lights", track: 1),
            Track(@"Low Tide\Harbour Lights\02.mp3", "Harbour Lights", track: 2),
            Track(@"Low Tide\Harbour Lights [FLAC]\01.flac", "Harbour Lights", track: 1),
            Track(@"Low Tide\Harbour Lights [FLAC]\02.flac", "Harbour Lights", track: 2)
        };

        var issue = Analyze(tracks).Single(found => found.Kind == MusicIssueKind.Duplicate);

        Assert.AreEqual(Path.Combine(Root, "Low Tide", "Harbour Lights [FLAC]"), issue.Copies.Single(copy => copy.Suggested).Folder);
        Assert.IsTrue(issue.Paths.All(path => path.EndsWith(".mp3")), "The MP3 copy is the one to remove.");
    }

    [TestMethod]
    public void The_same_track_in_two_formats_offers_either_one_to_keep()
    {
        var tracks = new[]
        {
            Track(@"Low Tide\Harbour Lights\01 Pier.flac", "Harbour Lights", track: 1),
            Track(@"Low Tide\Harbour Lights\01 Pier.mp3", "Harbour Lights", track: 1)
        };

        var issue = Analyze(tracks).Single(found => found.Key.StartsWith("twice|"));

        Assert.AreEqual("FLAC,MP3", string.Join(",", issue.Formats.Select(choice => choice.Format)));
        Assert.AreEqual(".mp3", Path.GetExtension(issue.Formats[0].Extra.Single().Path));
        Assert.AreEqual(".flac", Path.GetExtension(issue.Formats[1].Extra.Single().Path));
    }

    [TestMethod]
    public void Missing_tags_gaps_and_mixed_album_artists_are_reported()
    {
        var tracks = new[]
        {
            Track(@"Low Tide\Harbour Lights\01.flac", "Harbour Lights", track: 1, albumArtist: "Low Tide"),
            Track(@"Low Tide\Harbour Lights\03.flac", "Harbour Lights", track: 3, albumArtist: "Low Tide & Friends"),
            Track(@"Low Tide\Harbour Lights\xx.flac", "Harbour Lights", track: null, albumArtist: "Low Tide")
        };

        var issue = Analyze(tracks).Single(found => found.Kind == MusicIssueKind.Tags);

        StringAssert.Contains(issue.Detail, "without track number");
        StringAssert.Contains(issue.Detail, "2 different album artists");
        StringAssert.Contains(issue.Detail, "track 2 missing");
    }

    [TestMethod]
    public void Leftovers_are_junk_but_a_cue_sheet_for_a_one_file_album_is_kept()
    {
        var tracks = new[]
        {
            Track(@"Low Tide\Harbour Lights\Harbour Lights.flac", "Harbour Lights", track: 1),
            Track(@"Low Tide\Other\01.flac", "Other", track: 1),
            Track(@"Low Tide\Other\02.flac", "Other", track: 2),
            Track(@"Low Tide\Other\03.flac", "Other", track: 3)
        };

        var others = new[]
        {
            Path.Combine(Root, @"Low Tide\Harbour Lights\Harbour Lights.cue"),
            Path.Combine(Root, @"Low Tide\Harbour Lights\rip.log"),
            Path.Combine(Root, @"Low Tide\Harbour Lights\folder.jpg"),
            Path.Combine(Root, @"Low Tide\Other\Other.cue")
        };

        var junk = Analyze(tracks, others).Where(found => found.Kind == MusicIssueKind.Junk).SelectMany(found => found.Paths).Select(Path.GetFileName).ToList();

        CollectionAssert.AreEquivalent(new[] { "rip.log", "Other.cue" }, junk);
    }

    [TestMethod]
    public void A_library_wrapped_in_a_Music_folder_is_organised_from_inside_it()
    {
        var folders = new[] { @"D:\music\Music\Low Tide", @"D:\music\Music\Gulls\First" };

        Assert.AreEqual(@"D:\music\Music", MusicAnalyzer.EffectiveRoot(@"D:\music", folders));
        Assert.AreEqual(@"D:\music", MusicAnalyzer.EffectiveRoot(@"D:\music", [@"D:\music\Low Tide\First"]), "An artist folder isn't a wrapper.");
    }

    [TestMethod]
    public void Folder_names_match_their_album_the_way_people_write_them()
    {
        Assert.IsTrue(MusicAnalyzer.NameMatches("Summer Mix 2021", "Summer Mashup Mix 2021"));
        Assert.IsTrue(MusicAnalyzer.NameMatches("Harbour Lights (Remastered) (Delu", "Harbour Lights (Remastered) (Deluxe Edition)"));
        Assert.IsTrue(MusicAnalyzer.NameMatches("2019 - Harbour Lights [FLAC]", "Harbour Lights"));
        Assert.IsTrue(MusicAnalyzer.NameMatches("Lighthouse Keeper", "Lighthouse Keeper (Original Game Soundtrack)"));
        Assert.IsFalse(MusicAnalyzer.NameMatches("New Folder (3)", "Harbour Lights"));
        Assert.IsFalse(MusicAnalyzer.NameMatches("Low Tide", "Harbour Lights"));
    }

    [TestMethod]
    public void An_album_in_a_Compilations_folder_stays_there()
    {
        var tracks = new[]
        {
            Track(@"Compilations\Summer Mashup Mix 2021\01.mp3", "Summer Mashup Mix 2021", track: 1, albumArtist: "DJ Gull"),
            Track(@"Compilations\Summer Mashup Mix 2021\02.mp3", "Summer Mashup Mix 2021", track: 2, albumArtist: "DJ Gull")
        };

        Assert.IsFalse(Analyze(tracks).Any(issue => issue.Kind == MusicIssueKind.Folder));

        // Misnamed, it's renamed where it is.
        var misnamed = new[] { Track(@"Compilations\Summer Mix\01.mp3", "Summer Mashup Mix 2021", track: 1, albumArtist: "DJ Gull") };

        Assert.AreEqual(Path.Combine(Root, "Compilations", "Summer Mashup Mix 2021", "01.mp3"), Analyze(misnamed).Single(issue => issue.Kind == MusicIssueKind.Folder).Moves[0].To);
    }

    [TestMethod]
    public void Unreadable_tracks_are_broken()
    {
        var track = Track(@"Low Tide\Harbour Lights\01.flac", "Harbour Lights", track: 1);
        track.Tags.Problem = "Doesn't start like a FLAC file";

        Assert.AreEqual("01.flac", Analyze([track]).Single(found => found.Kind == MusicIssueKind.Broken).Title);
    }

    [TestMethod]
    public async Task A_track_heard_by_sound_gets_the_tags_of_each_album_it_is_on()
    {
        static MbRelease Release(string id, string title, string artist, string year, string country) =>
            new(id, title, artist, year, country, null,
                [new MbMedium(1, "CD", [new MbTrack(1, "Gulls", artist) { RecordingId = "other" }, new MbTrack(2, "Pier", "Low Tide") { RecordingId = "rec-pier" }])]);

        var musicBrainz = new MetadataMusicServiceTests.FakeMusicBrainz(
            Release("album", "Harbour Lights", "Low Tide", "2019", "GB"),
            Release("album-us", "Harbour Lights", "Low Tide", "2019", "US"),
            Release("mix", "Summer Mix", "Various Artists", "2021", "GB"));

        var heard = new HeardTrack(0.95, [new HeardRecording("rec-pier", "Pier", "Low Tide", ["album", "album-us", "mix"])]);

        var answers = await MusicCleanupService.AnswersAsync(heard, musicBrainz);

        Assert.HasCount(2, answers, "The same album out in two countries is one answer.");
        Assert.AreEqual("Harbour Lights", answers[0].Album);
        Assert.AreEqual(2, answers[0].Track);
        Assert.IsNull(answers[0].AlbumArtist);
        Assert.AreEqual("Various Artists", answers[1].AlbumArtist);
    }

    [TestMethod]
    public async Task A_track_heard_without_albums_still_gets_its_artist_and_title()
    {
        var heard = new HeardTrack(0.95, [new HeardRecording("rec-pier", "Pier", "Low Tide", [])]);

        var answer = (await MusicCleanupService.AnswersAsync(heard, null)).Single();

        Assert.AreEqual("Low Tide", answer.Artist);
        Assert.AreEqual("Pier", answer.Album);
    }

    [TestMethod]
    public void A_download_folder_naming_the_artist_is_not_their_artist_folder()
    {
        var tracks = new[]
        {
            Track(@"Low Tide - Harbour Lights (2019) [FLAC]\Harbour Lights (2019)\01 Pier.flac", "Harbour Lights", track: 1, year: "2019"),
            Track(@"Low Tide - Harbour Lights (2019) [FLAC]\Harbour Lights (2019)\02 Gulls.flac", "Harbour Lights", track: 2, year: "2019")
        };

        var issue = Analyze(tracks).Single(found => found.Kind == MusicIssueKind.Folder);

        Assert.AreEqual(Path.Combine(Root, "Low Tide", "Harbour Lights (2019)", "01 Pier.flac"), issue.Moves[0].To);
    }

    [TestMethod]
    public void A_discography_download_goes_into_the_artist_folder()
    {
        var tracks = new[]
        {
            Track(@"Low.Tide.Discography.2001-2019.FLAC\(2019) Low Tide - Harbour Lights [24Bit-96kHz]\01. Pier.flac", "Harbour Lights", track: 1, year: "2019"),
            Track(@"Low.Tide.Discography.2001-2019.FLAC\(2019) Low Tide - Harbour Lights [24Bit-96kHz]\02. Gulls.flac", "Harbour Lights", track: 2, year: "2019")
        };

        var issue = Analyze(tracks).Single(found => found.Kind == MusicIssueKind.Folder);

        Assert.AreEqual(Path.Combine(Root, "Low Tide", "Harbour Lights (2019)", "01. Pier.flac"), issue.Moves[0].To);
    }

    [TestMethod]
    public void Artist_folders_with_odd_names_still_count()
    {
        Assert.IsTrue(MusicAnalyzer.IsArtistFolder("Low Tide", "Low Tide", MusicLayout.Default));
        Assert.IsTrue(MusicAnalyzer.IsArtistFolder("The 1999", "The 1999", MusicLayout.Default), "A year in the artist's own name.");
        Assert.IsTrue(MusicAnalyzer.IsArtistFolder("L.T.D.", "L.T.D.", MusicLayout.Default));
        Assert.IsTrue(MusicAnalyzer.IsArtistFolder("Low Tide & Gulls", "Low Tide", MusicLayout.Default));
        Assert.IsFalse(MusicAnalyzer.IsArtistFolder("Low Tide - Pier (2019) [FLAC]", "Low Tide", MusicLayout.Default));
        Assert.IsFalse(MusicAnalyzer.IsArtistFolder("Low_Tide-Pier-WEB-FLAC-2019-GRP", "Low Tide", MusicLayout.Default));
    }

    [TestMethod]
    public void Copies_of_an_album_on_two_drives_are_left_alone()
    {
        static MusicTrack On(string root, string relative, int track)
        {
            var path = Path.Combine(root, relative);

            return new MusicTrack
            {
                Path = path,
                Folder = Path.GetDirectoryName(path)!,
                Extension = ".flac",
                SizeBytes = 5_000_000,
                LibraryRoot = root,
                Tags = new MusicTags { Title = Path.GetFileNameWithoutExtension(path), Artist = "Low Tide", Album = "Harbour Lights", Track = track, Year = "2019" }
            };
        }

        var tracks = new[]
        {
            On(@"M:\Music", @"Low Tide\Harbour Lights (2019)\01 Pier.flac", 1),
            On(@"M:\Music", @"Low Tide\Harbour Lights (2019)\02 Gulls.flac", 2),
            On(@"N:\Music", @"Low Tide\Harbour Lights (2019)\01 Pier.flac", 1),
            On(@"N:\Music", @"Low Tide\Harbour Lights (2019)\03 Dunes.flac", 3)
        };

        var issues = MusicAnalyzer.Analyze([@"M:\Music", @"N:\Music"], tracks, [], []);

        Assert.IsFalse(issues.Any(issue => issue.Moves.Any(move => Path.GetPathRoot(move.From) != Path.GetPathRoot(move.To))), "Nothing moves between drives.");
        Assert.IsFalse(issues.Any(issue => issue.Kind == MusicIssueKind.Duplicate));
    }
}

[TestClass]
public class MusicFileTests : TempFolderTest
{
    [TestMethod]
    public async Task A_loose_track_given_tags_moves_into_its_artist_and_album()
    {
        var root = Path.Combine(Folder, "Music");
        Directory.CreateDirectory(root);
        var loose = Path.Combine(root, "Low Tide - Pier.mp3");
        File.WriteAllText(loose, "x");
        var other = Path.Combine(root, "Gulls - Dunes.mp3");
        File.WriteAllText(other, "x");

        var issue = new MusicIssue { Kind = MusicIssueKind.Folder, Key = "loose|" + root, Title = "2 track(s) not in any album folder", Folder = root, Paths = [loose, other] };
        var settings = new DriveSettings(new SimplifiarrSettings());
        var service = new MusicCleanupService(settings, new FakeQuarantine(), new HistoryService(settings));

        var message = await service.TagAndTidyAsync(issue, loose, new MusicTags { Artist = "Low Tide", Album = "Pier", Title = "Pier", Year = "2019" });

        Assert.IsTrue(File.Exists(Path.Combine(root, "Low Tide", "Pier (2019)", "Low Tide - Pier.mp3")), message);
        Assert.IsTrue(File.Exists(other), "The other loose track stays.");
    }

    [TestMethod]
    public async Task Keeping_the_mp3s_quarantines_only_the_flacs_that_have_one()
    {
        var root = Path.Combine(Folder, "Music");
        var album = Path.Combine(root, "Low Tide", "Harbour Lights");
        Directory.CreateDirectory(album);

        MusicTrack Add(string name)
        {
            var path = Path.Combine(album, name);
            File.WriteAllText(path, name);

            return new MusicTrack { Path = path, Folder = album, LibraryRoot = root, Extension = Path.GetExtension(name), SizeBytes = name.Length, Tags = new MusicTags { Title = name, Album = "Harbour Lights", Artist = "Low Tide" } };
        }

        // Track 3 is there as FLAC and M4A, and track 4 only as FLAC.
        var tracks = new[] { "01 Pier.flac", "01 Pier.mp3", "02 Gulls.flac", "02 Gulls.mp3", "03 Night Pier.flac", "03 Night Pier.m4a", "04 Night Shift.flac" }.Select(Add).ToList();
        var issue = MusicAnalyzer.Analyze([root], tracks, [], []).Single(found => found.Key.StartsWith("twice|"));

        // This MP3 went after the scan, so its FLAC is all that's left.
        File.Delete(Path.Combine(album, "02 Gulls.mp3"));

        var settings = new DriveSettings(new SimplifiarrSettings());
        var quarantine = new FakeQuarantine();
        var message = await new MusicCleanupService(settings, quarantine, new HistoryService(settings)).KeepFormatAsync(issue, "MP3");

        Assert.AreEqual(Path.Combine(album, "01 Pier.flac"), quarantine.Files.Single());
        StringAssert.Contains(message, "1 left alone");
    }

    [TestMethod]
    public async Task Tracks_already_in_their_place_offer_a_copy_to_keep()
    {
        var root = Path.Combine(Folder, "Music");
        var download = Path.Combine(root, "Low Tide - Harbour Lights (2019) [FLAC]", "Harbour Lights (2019)");
        var sorted = Path.Combine(root, "Low Tide", "Harbour Lights (2019)");
        Directory.CreateDirectory(download);
        Directory.CreateDirectory(sorted);
        File.WriteAllText(Path.Combine(download, "01 Pier.flac"), "older edition");
        File.WriteAllText(Path.Combine(sorted, "01 Pier.flac"), "the remaster, which is bigger");

        var issue = new MusicIssue
        {
            Kind = MusicIssueKind.Folder,
            Key = "named|" + download,
            Folder = download,
            Paths = [Path.Combine(download, "01 Pier.flac")],
            Moves = [new MusicMove(Path.Combine(download, "01 Pier.flac"), Path.Combine(sorted, "01 Pier.flac"))]
        };

        var choice = MusicCleanupService.AlreadyThere(issue, issue.Moves)!;

        Assert.HasCount(2, choice.Copies);
        Assert.AreEqual(sorted, choice.Copies.Single(copy => copy.Suggested).Folder, "The bigger copy is suggested.");
        StringAssert.Contains(choice.Detail, "different size");

        // Keeping the copy that couldn't move: the other goes, and it takes its place.
        var settings = new DriveSettings(new SimplifiarrSettings());
        var quarantine = new FakeQuarantine();
        await new MusicCleanupService(settings, quarantine, new HistoryService(settings)).KeepCopyAsync(choice, download);

        Assert.AreEqual("older edition", File.ReadAllText(Path.Combine(sorted, "01 Pier.flac")));
        Assert.HasCount(1, quarantine.Files);
        Assert.IsFalse(File.Exists(Path.Combine(download, "01 Pier.flac")));
    }

    [TestMethod]
    public async Task Keeping_the_copy_already_there_quarantines_the_other()
    {
        var root = Path.Combine(Folder, "Music");
        var download = Path.Combine(root, "Download");
        var sorted = Path.Combine(root, "Low Tide", "Harbour Lights (2019)");
        Directory.CreateDirectory(download);
        Directory.CreateDirectory(sorted);
        File.WriteAllText(Path.Combine(download, "01 Pier.flac"), "same");
        File.WriteAllText(Path.Combine(sorted, "01 Pier.flac"), "same");

        var move = new MusicMove(Path.Combine(download, "01 Pier.flac"), Path.Combine(sorted, "01 Pier.flac"));
        var choice = MusicCleanupService.AlreadyThere(new MusicIssue { Folder = download }, [move])!;

        StringAssert.Contains(choice.Detail, "same name and size");

        var settings = new DriveSettings(new SimplifiarrSettings());
        await new MusicCleanupService(settings, new FakeQuarantine(), new HistoryService(settings)).KeepCopyAsync(choice, sorted);

        Assert.IsTrue(File.Exists(Path.Combine(sorted, "01 Pier.flac")));
        Assert.IsFalse(File.Exists(Path.Combine(download, "01 Pier.flac")));
    }

    [TestMethod]
    public async Task A_loose_track_needs_an_artist_and_album()
    {
        var root = Path.Combine(Folder, "Music");
        Directory.CreateDirectory(root);
        var loose = Path.Combine(root, "Pier.mp3");
        File.WriteAllText(loose, "x");

        var issue = new MusicIssue { Kind = MusicIssueKind.Folder, Key = "loose|" + root, Folder = root, Paths = [loose] };
        var settings = new DriveSettings(new SimplifiarrSettings());
        var message = await new MusicCleanupService(settings, new FakeQuarantine(), new HistoryService(settings)).TagAndTidyAsync(issue, loose, new MusicTags { Title = "Pier" });

        StringAssert.StartsWith(message, "It needs");
        Assert.IsTrue(File.Exists(loose));
    }

    internal static byte[] Flac(params string[] comments)
    {
        var vorbis = new MemoryStream();
        var vendor = Encoding.UTF8.GetBytes("test");

        vorbis.Write(BitConverter.GetBytes(vendor.Length));
        vorbis.Write(vendor);
        vorbis.Write(BitConverter.GetBytes(comments.Length));

        foreach (var comment in comments)
        {
            var bytes = Encoding.UTF8.GetBytes(comment);
            vorbis.Write(BitConverter.GetBytes(bytes.Length));
            vorbis.Write(bytes);
        }

        var file = new MemoryStream();
        file.Write("fLaC"u8);

        // A STREAMINFO block (34 bytes, contents unimportant here), then the comments as the last block.
        file.Write([0x00, 0, 0, 34]);
        file.Write(new byte[34]);

        var length = (int)vorbis.Length;
        file.Write([0x84, (byte)(length >> 16), (byte)(length >> 8), (byte)length]);
        file.Write(vorbis.ToArray());
        file.Write(new byte[40_000]);

        return file.ToArray();
    }

    internal static byte[] Mp3(params (string Id, string Text)[] frames)
    {
        var body = new MemoryStream();

        foreach (var (id, text) in frames)
        {
            var value = Encoding.Latin1.GetBytes(text);
            var size = value.Length + 1;

            body.Write(Encoding.ASCII.GetBytes(id));
            body.Write([(byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size, 0, 0, 0]);
            body.Write(value);
        }

        var tag = body.ToArray();
        var file = new MemoryStream();

        file.Write("ID3"u8);
        file.Write([3, 0, 0, (byte)((tag.Length >> 21) & 0x7F), (byte)((tag.Length >> 14) & 0x7F), (byte)((tag.Length >> 7) & 0x7F), (byte)(tag.Length & 0x7F)]);
        file.Write(tag);
        file.Write([0xFF, 0xFB, 0x90, 0x00]);
        file.Write(new byte[40_000]);

        return file.ToArray();
    }

    [TestMethod]
    public void FLAC_tags_are_read_without_reading_the_music()
    {
        var path = Path.Combine(Folder, "a.flac");
        File.WriteAllBytes(path, Flac("TITLE=Pier", "ARTIST=Low Tide", "ALBUMARTIST=Low Tide", "ALBUM=Harbour Lights", "TRACKNUMBER=3/10", "DISCNUMBER=1", "DATE=2019-05-01"));

        var tags = MusicTagReader.Read(path);

        Assert.IsNull(tags.Problem);
        Assert.AreEqual("Pier", tags.Title);
        Assert.AreEqual("Harbour Lights", tags.Album);
        Assert.AreEqual(3, tags.Track);
        Assert.AreEqual("2019", tags.Year);
    }

    [TestMethod]
    public void MP3_tags_are_read()
    {
        var path = Path.Combine(Folder, "a.mp3");
        File.WriteAllBytes(path, Mp3(("TIT2", "Gulls"), ("TPE1", "Low Tide"), ("TALB", "Harbour Lights"), ("TRCK", "02"), ("TYER", "2019")));

        var tags = MusicTagReader.Read(path);

        Assert.AreEqual("Gulls", tags.Title);
        Assert.AreEqual("Low Tide", tags.Artist);
        Assert.AreEqual(2, tags.Track);
    }

    [TestMethod]
    public void Empty_and_fake_files_are_flagged()
    {
        var empty = Path.Combine(Folder, "empty.flac");
        File.WriteAllBytes(empty, []);

        var fake = Path.Combine(Folder, "fake.flac");
        File.WriteAllBytes(fake, new byte[50_000]);

        StringAssert.Contains(MusicTagReader.Read(empty).Problem, "empty");
        StringAssert.Contains(MusicTagReader.Read(fake).Problem, "FLAC");
    }

    [TestMethod]
    public void Converted_files_go_where_the_mode_says()
    {
        var source = @"M:\Music\Low Tide\Harbour Lights\01 Pier.flac";

        Assert.AreEqual(@"M:\Music\Low Tide\Harbour Lights\01 Pier.mp3",
            MusicConvertService.TargetPath(new MusicConvertRequest(source, @"M:\Music", MusicConvertFormat.Mp3V0, MusicConvertMode.Replace, null)));

        Assert.AreEqual(@"P:\Phone\Low Tide\Harbour Lights\01 Pier.m4a",
            MusicConvertService.TargetPath(new MusicConvertRequest(source, @"M:\Music", MusicConvertFormat.Aac256, MusicConvertMode.OtherFolder, @"P:\Phone")));
    }

    [TestMethod]
    public void Lossy_tracks_are_never_made_lossless()
    {
        Assert.IsTrue(MusicFormats.CanConvert(".flac", MusicConvertFormat.Mp3V0));
        Assert.IsTrue(MusicFormats.CanConvert(".wav", MusicConvertFormat.Flac));
        Assert.IsFalse(MusicFormats.CanConvert(".mp3", MusicConvertFormat.Flac));
        Assert.IsFalse(MusicFormats.CanConvert(".mp3", MusicConvertFormat.Mp3Cbr320));
    }

    [TestMethod]
    public async Task A_FLAC_becomes_an_MP3_with_its_tags_and_the_original_goes_to_Quarantine()
    {
        if (FfprobeLocator.FindFfmpeg() is not { } ffmpeg)
        {
            Assert.Inconclusive("ffmpeg isn't installed here.");
            return;
        }

        var album = Path.Combine(Folder, "Music", "Low Tide", "Harbour Lights");
        Directory.CreateDirectory(album);
        var source = Path.Combine(album, "01 Pier.flac");

        // Three seconds of tone, tagged.
        using (var make = Process.Start(new ProcessStartInfo
               {
                   FileName = ffmpeg,
                   ArgumentList = { "-v", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=3", "-metadata", "title=Pier", "-metadata", "album=Harbour Lights", "-metadata", "artist=Low Tide", "-metadata", "track=1", source },
                   UseShellExecute = false,
                   CreateNoWindow = true
               })!)
        {
            await make.WaitForExitAsync();
        }

        var quarantine = new FakeQuarantine();
        var settings = new DriveSettings(new SimplifiarrSettings());
        var converter = new MusicConvertService(quarantine, new HistoryService(settings));

        var result = await converter.ConvertAsync(new MusicConvertRequest(source, Path.Combine(Folder, "Music"), MusicConvertFormat.Mp3V0, MusicConvertMode.Replace, null));

        Assert.IsTrue(result.Succeeded, result.Message);

        var mp3 = Path.Combine(album, "01 Pier.mp3");
        var tags = MusicTagReader.Read(mp3);

        Assert.AreEqual("Pier", tags.Title);
        Assert.AreEqual("Harbour Lights", tags.Album);
        Assert.AreEqual(source, quarantine.Files.Single());
        Assert.IsEmpty(Directory.GetFiles(album, "*.simplifiarr-partial"));
        Assert.IsNull(MusicCleanupService.DecodeProblem(ffmpeg, mp3), "The MP3 plays through.");
    }

    [TestMethod]
    public async Task Tidying_tracks_loose_in_an_artist_folder_leaves_its_other_albums_alone()
    {
        var root = Path.Combine(Folder, "Music");
        var artist = Path.Combine(root, "Low Tide");
        var otherAlbum = Path.Combine(artist, "Older Album");
        Directory.CreateDirectory(otherAlbum);
        File.WriteAllText(Path.Combine(otherAlbum, "01 Old.flac"), "x");
        File.WriteAllText(Path.Combine(artist, "01 Pier.flac"), "x");
        File.WriteAllText(Path.Combine(artist, "artist.jpg"), "x");

        var tracks = new List<MusicTrack>
        {
            new() { Path = Path.Combine(artist, "01 Pier.flac"), Folder = artist, Extension = ".flac", LibraryRoot = root, Tags = new MusicTags { Title = "Pier", Artist = "Low Tide", Album = "Harbour Lights", Track = 1 } }
        };

        var issue = MusicAnalyzer.Analyze([root], tracks, [], []).Single(found => found.Kind == MusicIssueKind.Folder);

        StringAssert.StartsWith(issue.Key, "inartist|");

        var settings = new DriveSettings(new SimplifiarrSettings());
        await new MusicCleanupService(settings, new FakeQuarantine(), new HistoryService(settings)).TidyAsync(issue);

        Assert.IsTrue(File.Exists(Path.Combine(artist, "Harbour Lights", "01 Pier.flac")));
        Assert.IsTrue(File.Exists(Path.Combine(otherAlbum, "01 Old.flac")), "The other album stays where it is.");
        Assert.IsTrue(File.Exists(Path.Combine(artist, "artist.jpg")), "The artist's picture stays.");
    }

    [TestMethod]
    public async Task Tidying_moves_the_files_and_removes_the_old_folder()
    {
        var root = Path.Combine(Folder, "Music");
        var old = Path.Combine(root, "Low Tide", "New Folder");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "01 Pier.flac"), "x");
        File.WriteAllText(Path.Combine(old, "folder.jpg"), "x");

        var target = Path.Combine(root, "Low Tide", "Harbour Lights");

        var issue = new MusicIssue
        {
            Kind = MusicIssueKind.Folder,
            Key = "named|" + old,
            Folder = old,
            Moves = [new MusicMove(Path.Combine(old, "01 Pier.flac"), Path.Combine(target, "01 Pier.flac"))]
        };

        var settings = new DriveSettings(new SimplifiarrSettings());
        var service = new MusicCleanupService(settings, new FakeQuarantine(), new HistoryService(settings));

        var message = await service.TidyAsync(issue);

        StringAssert.Contains(message, "moved 2 file(s)");
        Assert.IsTrue(File.Exists(Path.Combine(target, "01 Pier.flac")));
        Assert.IsTrue(File.Exists(Path.Combine(target, "folder.jpg")), "The picture moves with the album.");
        Assert.IsFalse(Directory.Exists(old));
    }

    [TestMethod]
    public async Task Jellyfin_is_told_what_tidy_all_and_its_undo_moved()
    {
        var root = Path.Combine(Folder, "Music");
        var old = Path.Combine(root, "Low Tide", "New Folder");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "01 Pier.flac"), "x");
        File.WriteAllText(Path.Combine(old, "folder.jpg"), "x");

        var issue = new MusicIssue
        {
            Kind = MusicIssueKind.Folder,
            Key = "named|" + old,
            Folder = old,
            Moves = [new MusicMove(Path.Combine(old, "01 Pier.flac"), Path.Combine(root, "Low Tide", "Harbour Lights", "01 Pier.flac"))]
        };

        var jellyfin = MovesHeard.Create();
        var settings = new DriveSettings(new SimplifiarrSettings());
        var service =
            new MusicCleanupService(settings, new FakeQuarantine(), new HistoryService(settings), jellyfin: jellyfin)
            {
                UndoFile = Path.Combine(Folder, "music-tidy-undo.json")
            };

        await service.TidyAllAsync([issue]);

        // Once for the whole Tidy all: the track and the picture, old place and new.
        var heard = ((MovesHeard)(object)jellyfin).Calls;
        Assert.HasCount(1, heard);
        Assert.HasCount(2, heard[0]);
        Assert.Contains((Path.Combine(old, "01 Pier.flac"), Path.Combine(root, "Low Tide", "Harbour Lights", "01 Pier.flac")), heard[0]);

        await service.UndoTidyAllAsync();

        Assert.HasCount(2, heard);
        Assert.Contains((Path.Combine(root, "Low Tide", "Harbour Lights", "01 Pier.flac"), Path.Combine(old, "01 Pier.flac")), heard[1]);
    }

    /// <summary>A Jellyfin that only notes what it's told moved.</summary>
    public class MovesHeard : System.Reflection.DispatchProxy
    {
        public List<List<(string From, string To)>> Calls { get; } = [];

        public static IJellyfinClient Create() => Create<IJellyfinClient, MovesHeard>();

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(IJellyfinClient.ReportMovedAsync))
            {
                Calls.Add(((IReadOnlyCollection<(string From, string To)>)args![0]!).ToList());
            }

            var type = method?.ReturnType;

            return type == typeof(Task) ? Task.CompletedTask
                : type is { IsGenericType: true } && type.GetGenericTypeDefinition() == typeof(Task<>)
                    ? typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(type.GetGenericArguments()[0]).Invoke(null, [null])
                    : type is { IsValueType: true } && type != typeof(void) ? Activator.CreateInstance(type) : null;
        }
    }

    [TestMethod]
    public async Task Undo_tidy_all_puts_every_file_back()
    {
        var root = Path.Combine(Folder, "Music");
        var issues = new List<MusicIssue>();

        foreach (var (artist, album) in new[] { ("Low Tide", "Harbour Lights"), ("Gulls", "Night Pier") })
        {
            var old = Path.Combine(root, artist, "New Folder");
            Directory.CreateDirectory(old);
            File.WriteAllText(Path.Combine(old, "01 Pier.flac"), artist);
            File.WriteAllText(Path.Combine(old, "folder.jpg"), "x");

            issues.Add(new MusicIssue
            {
                Kind = MusicIssueKind.Folder,
                Key = "named|" + old,
                Folder = old,
                Moves = [new MusicMove(Path.Combine(old, "01 Pier.flac"), Path.Combine(root, artist, album, "01 Pier.flac"))]
            });
        }

        var settings = new DriveSettings(new SimplifiarrSettings());
        var service =
            new MusicCleanupService(settings, new FakeQuarantine(), new HistoryService(settings))
            {
                UndoFile = Path.Combine(Folder, "music-tidy-undo.json")
            };

        StringAssert.Contains(await service.TidyAllAsync(issues), "Tidied 2 folder(s): moved 4 file(s)");
        Assert.IsTrue(File.Exists(Path.Combine(root, "Gulls", "Night Pier", "01 Pier.flac")));
        Assert.HasCount(4, service.LastTidyAll!.Moves);

        StringAssert.Contains(await service.UndoTidyAllAsync(), "put 4 file(s) back.");

        foreach (var issue in issues)
        {
            Assert.IsTrue(File.Exists(Path.Combine(issue.Folder, "01 Pier.flac")));
            Assert.IsTrue(File.Exists(Path.Combine(issue.Folder, "folder.jpg")));
        }

        Assert.IsFalse(Directory.Exists(Path.Combine(root, "Low Tide", "Harbour Lights")), "The tidied folder goes once it's empty.");
        Assert.IsNull(service.LastTidyAll, "Nothing left to undo.");
    }
}
