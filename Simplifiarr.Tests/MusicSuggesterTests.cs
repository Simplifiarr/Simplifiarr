using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;

namespace Simplifiarr.Tests;

[TestClass]
public class MusicSuggesterTests
{
    private static readonly string Folder = Path.Combine("M:", "Music", "Low Tide", "Low Tide - Harbour Lights (2019)");

    private static MusicTrack Track(string relative, MusicTags? tags = null) =>
        new()
        {
            Path = Path.Combine(Folder, relative),
            Folder = Path.GetDirectoryName(Path.Combine(Folder, relative))!,
            Extension = ".flac",
            Tags = tags ?? new MusicTags()
        };

    private static MbRelease Release(params string[] titles) =>
        new("11111111-2222-3333-4444-555555555555", "Harbour Lights", "Low Tide", "2019", "GB", null,
            [new MbMedium(1, "CD", titles.Select((title, index) => new MbTrack(index + 1, title, "Low Tide")).ToList())]);

    [TestMethod]
    public void Untagged_files_are_guessed_from_their_folder_and_file_names()
    {
        var pier = Track("01 - Pier.flac");
        var gulls = Track(Path.Combine("CD2", "03 - Gulls.flac"));

        var suggestions = MusicSuggester.Local(Folder, [pier, gulls]);

        Assert.AreEqual("Harbour Lights", suggestions.For(MusicFields.Album)[0].Value);
        Assert.AreEqual("2019", suggestions.For(MusicFields.Year)[0].Value);
        Assert.AreEqual("Low Tide", suggestions.For(MusicFields.AlbumArtist)[0].Value);
        Assert.AreEqual("the folder's name, the artist folder", suggestions.For(MusicFields.AlbumArtist)[0].From, "Two places agree: one suggestion, surer.");

        Assert.AreEqual("Pier", suggestions.For(pier.Path, MusicFields.Title, null)[0].Value);
        Assert.AreEqual("1", suggestions.For(pier.Path, MusicFields.Track, null)[0].Value);
        Assert.AreEqual("3", suggestions.For(gulls.Path, MusicFields.Track, null)[0].Value);
        Assert.AreEqual("2", suggestions.For(gulls.Path, MusicFields.Disc, null)[0].Value);
        Assert.IsEmpty(suggestions.For(pier.Path, MusicFields.Disc, null), "A track in the album's own folder has no disc to guess.");
    }

    [TestMethod]
    public void What_a_box_already_holds_is_not_suggested_and_five_at_most_are()
    {
        var tracks = Enumerable.Range(1, 7).Select(number => Track($"0{number} - Pier.flac", new MusicTags { Album = $"Album {number}" })).ToList();

        var suggestions = MusicSuggester.Local(Folder, tracks);

        Assert.HasCount(MusicSuggestions.Most, suggestions.For(MusicFields.Album));
        Assert.IsFalse(suggestions.For(tracks[0].Path, MusicFields.Title, "Pier").Any(suggestion => suggestion.Value == "Pier"));
    }

    [TestMethod]
    public void An_online_match_raises_the_guess_it_agrees_with_and_lowers_the_others()
    {
        var tags = new MusicTags { Album = "Harbour Lites", Artist = "Low Tide" };
        var tracks = new List<MusicTrack> { Track("01 - Pier.flac", tags.Copy()), Track("02 - Gulls.flac", tags.Copy()) };
        tracks[0].Tags.Title = "Pier";
        tracks[1].Tags.Title = "Gulls";

        var suggestions = MusicSuggester.Local(Folder, tracks);
        var typoBefore = suggestions.For(MusicFields.Album).Single(suggestion => suggestion.Value == "Harbour Lites").Score;

        Assert.AreEqual("Harbour Lites", suggestions.For(MusicFields.Album)[0].Value, "Before looking online, the tags win.");

        MusicSuggester.AddOnline(suggestions, tracks, [MusicBrainzMatcher.Match(tracks, Release("Pier", "Gulls"))]);

        var album = suggestions.For(MusicFields.Album);

        Assert.AreEqual("Harbour Lights", album[0].Value);
        StringAssert.Contains(album[0].From, MusicAlbumSources.MusicBrainz);
        Assert.IsGreaterThan(0.9, album[0].Score);
        Assert.IsLessThan(typoBefore, album.Single(suggestion => suggestion.Value == "Harbour Lites").Score);

        var release = suggestions.For(MusicFields.Release).Single();
        Assert.AreEqual("11111111-2222-3333-4444-555555555555", release.Value);
        Assert.AreEqual("Harbour Lights (2019, GB, 2 tracks)", release.Shown);
        Assert.IsTrue(suggestions.Online);
    }

    [TestMethod]
    public void One_track_is_suggested_its_title_without_the_rest_of_the_album_matching()
    {
        var pier = Track("01 - Pier.flac", new MusicTags { Title = "Pier", Track = 1 });
        var broken = Track("02 - Gul.flac", new MusicTags { Title = "Gul", Track = 2 });
        var other = Track("03 - Something Else.flac", new MusicTags { Title = "Something Else", Track = 3 });
        var tracks = new List<MusicTrack> { pier, broken, other };

        var suggestions = MusicSuggester.Local(Folder, tracks);

        // A five-track release that only one title lines up with: not a fit for the album.
        var match = MusicBrainzMatcher.Match(tracks, Release("Pier", "Gulls", "Harbour", "Lights", "Tide"));
        Assert.IsFalse(match.FitsWholeFolder);

        MusicSuggester.AddOnline(suggestions, tracks, [match]);

        var byNumber = suggestions.For(broken.Path, MusicFields.Title, "Gul");
        Assert.AreEqual("Gulls", byNumber[0].Value, "The release's track at its number.");
        StringAssert.Contains(byNumber[0].From, "by its number");
        Assert.IsLessThan(suggestions.For(MusicFields.Album)[0].Score, byNumber[0].Score, "A guess by number is less sure.");
    }

    [TestMethod]
    public void Disc_folders_give_their_number()
    {
        Assert.AreEqual(2, MusicAnalyzer.DiscNumber(Path.Combine(Folder, "CD2")));
        Assert.AreEqual(1, MusicAnalyzer.DiscNumber(Path.Combine(Folder, "Disc 1")));
        Assert.IsNull(MusicAnalyzer.DiscNumber(Folder));
    }
}
