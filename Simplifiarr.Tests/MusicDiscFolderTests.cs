using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Services.Metadata;

namespace Simplifiarr.Tests;

[TestClass]
public class MusicDiscFolderTests
{
    private const string Artist = @"M:\Music\Low Tide";

    private static MusicTrack Track(string folder, string file, string title, int track, int? disc = null) =>
        new()
        {
            Path = Path.Combine(Artist, folder, file),
            Folder = Path.Combine(Artist, folder),
            Extension = Path.GetExtension(file),
            Tags = new MusicTags { Title = title, Artist = "Low Tide", Album = folder, Track = track, Disc = disc }
        };

    // Its second disc has demos of the first disc's songs, and one of the same title.
    private static readonly MbRelease Release =
        new("r1", "Harbour Lights", "Low Tide", "2019", "GB", null,
        [
            new MbMedium(1, "CD", [new MbTrack(1, "Pier", "Low Tide"), new MbTrack(2, "Gulls", "Low Tide")]),
            new MbMedium(2, "CD", [new MbTrack(1, "Gulls", "Low Tide"), new MbTrack(2, "Pier (demo)", "Low Tide")])
        ]);

    [TestMethod]
    [DataRow("Harbour Lights (Deluxe) Disc 2", "Harbour Lights (Deluxe)", 2)]
    [DataRow("Harbour Lights [CD1]", "Harbour Lights", 1)]
    [DataRow("Harbour Lights - Disc 2", "Harbour Lights", 2)]
    [DataRow("Harbour Lights (Disc 1 of 2)", "Harbour Lights", 1)]
    [DataRow("Harbour Lights CD 3", "Harbour Lights", 3)]
    public void A_folder_named_for_its_disc_is_read(string name, string album, int disc)
    {
        Assert.AreEqual((album, disc), MusicAnalyzer.DiscInName(name));
        Assert.AreEqual(Path.Combine(Artist, album), MusicAnalyzer.JoinedFolder(Path.Combine(Artist, name)));
    }

    [TestMethod]
    [DataRow("CD1")]
    [DataRow("Harbour Lights")]
    [DataRow("Discoveries at Low Tide")]
    [DataRow("Disco Pier 2")]
    public void Other_folders_are_not_discs(string name)
    {
        Assert.IsNull(MusicAnalyzer.DiscInName(name));
        Assert.IsNull(MusicAnalyzer.JoinedFolder(Path.Combine(Artist, name)));
    }

    [TestMethod]
    public void A_disc_folders_tracks_line_up_with_that_disc_whatever_their_tag_says()
    {
        // Ripped on its own, the second disc says it's disc 1.
        var gulls = Track("Harbour Lights Disc 2", "01 Gulls.flac", "Gulls", 1, disc: 1);

        var match = MusicBrainzMatcher.Match([gulls], Release);

        Assert.AreEqual(2, match.Tracks.Single().NewTags.Disc, "Its folder says disc 2, so it's the second disc's Gulls.");
    }

    [TestMethod]
    public void An_albums_disc_folders_are_put_in_one_folder_with_their_discs_tagged()
    {
        var tracks = new[]
        {
            Track("Harbour Lights Disc 1", "01 Pier.flac", "Pier", 1),
            Track("Harbour Lights Disc 1", "02 Gulls.flac", "Gulls", 2),
            Track("Harbour Lights Disc 2", "02 Gulls.flac", "Gulls", 1, disc: 1),
            Track("Harbour Lights Disc 2", "02 Pier (demo).flac", "Pier (demo)", 2)
        };

        var folder = Path.Combine(Artist, "Harbour Lights Disc 1");
        var review = MusicAlbumPlanner.Plan(MusicAlbumPlanner.Item(folder, tracks), tracks, new HashSet<string>(), MusicBrainzMatcher.Match(tracks, Release), [], new MetadataKindRules(), false);

        var join = review.Changes.First();
        Assert.AreEqual(MetadataFields.DiscFolders, join.Field);
        CollectionAssert.AreEqual(new[] { "Harbour Lights Disc 1", "Harbour Lights Disc 2" }, join.Now.ToList());
        CollectionAssert.AreEqual(new[] { @"Harbour Lights\CD 01", @"Harbour Lights\CD 02" }, join.New.ToList());

        Assert.AreEqual("Low Tide - Harbour Lights", review.Item.Name, "The card is named for the album, not its first disc.");

        // Each disc in its own folder inside the album's, as Lidarr has them: two tracks of one name don't clash.
        CollectionAssert.AreEquivalent(
            new[]
            {
                Path.Combine(Artist, "Harbour Lights", "CD 01", "01 Pier.flac"),
                Path.Combine(Artist, "Harbour Lights", "CD 01", "02 Gulls.flac"),
                Path.Combine(Artist, "Harbour Lights", "CD 02", "02 Gulls.flac"),
                Path.Combine(Artist, "Harbour Lights", "CD 02", "02 Pier (demo).flac")
            },
            review.DiscMoves.Select(move => move.To).ToList());

        // Disc tags even with the tab not overwriting: disc 1 on the second disc is wrong.
        var discs = review.Album!.Tracks.ToDictionary(track => track.Path, track => track.New.Disc);
        Assert.AreEqual(2, discs[tracks[2].Path]);
        Assert.AreEqual(2, discs[tracks[3].Path]);
        Assert.AreEqual(1, discs[tracks[0].Path]);
        Assert.IsTrue(review.Album.Tracks.Single(track => track.Path == tracks[2].Path).Fields.Contains(MetadataFields.TrackNumbers));
    }

    [TestMethod]
    public void An_album_in_one_folder_isnt_moved()
    {
        var tracks = new[] { Track("Harbour Lights", "01 Pier.flac", "Pier", 1), Track("Harbour Lights", "02 Gulls.flac", "Gulls", 2) };

        Assert.IsEmpty(MusicAlbumPlanner.DiscMoves(tracks));
    }

    [TestMethod]
    public void Two_different_albums_disc_folders_arent_put_together()
    {
        var tracks = new[] { Track("Harbour Lights Disc 1", "01 Pier.flac", "Pier", 1), Track("The Quiet Pier Disc 2", "01 Gulls.flac", "Gulls", 1) };

        Assert.IsEmpty(MusicAlbumPlanner.DiscMoves(tracks));
    }

    [TestMethod]
    public void A_seeding_track_keeps_the_discs_where_they_are()
    {
        var tracks = new[] { Track("Harbour Lights Disc 1", "01 Pier.flac", "Pier", 1), Track("Harbour Lights Disc 2", "01 Gulls.flac", "Gulls", 1) };

        var review = MusicAlbumPlanner.Plan(
            MusicAlbumPlanner.Item(Path.Combine(Artist, "Harbour Lights Disc 1"), tracks), tracks, new HashSet<string> { tracks[1].Path },
            MusicBrainzMatcher.Match(tracks, Release), [], new MetadataKindRules(), false);

        Assert.IsFalse(review.Changes.Any(change => change.Field == MetadataFields.DiscFolders));
        Assert.IsEmpty(review.DiscMoves);
        StringAssert.Contains(review.Problem, "seeding");
    }
}
