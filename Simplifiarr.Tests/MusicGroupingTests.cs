using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;

namespace Simplifiarr.Tests;

[TestClass]
public class MusicGroupingTests
{
    private static MediaPromotionCandidate Track(string title, string? artist, string? album, double? number) =>
        new() { Title = title, Author = artist, Album = album, TrackNumber = number, SourcePath = title };

    [TestMethod]
    public void GroupsMusicByArtistOrAlbum()
    {
        var music = new MusicDefinition();
        var byArtist = music.Groupings.Single(grouping => grouping.Name == "Artist");
        var byAlbum = music.Groupings.Single(grouping => grouping.Name == "Album");

        var pier = Track("Pier", "Ada Moss", "Low Tide", 2);
        var stray = Track("Stray", null, null, null);

        Assert.AreEqual("Ada Moss", byArtist.Key(pier));
        Assert.AreEqual("Low Tide · Ada Moss", byAlbum.Key(pier), "Two artists' albums of the same name stay apart.");
        Assert.AreEqual("Unknown", byArtist.Key(stray));
        Assert.IsEmpty(new BookDefinition().Groupings, "Other types stay one flat list.");
        Assert.IsTrue(MediaTypeGrouping.SameName.Equals("Ada Moss", "ada möss"), "Case and accents don't split a group.");
        Assert.AreEqual(MediaTypeGrouping.SameName.GetHashCode("Ada Moss"), MediaTypeGrouping.SameName.GetHashCode("ada möss"));
    }

    [TestMethod]
    public void OrdersAGroupByAlbumThenTrack()
    {
        var ordered = MediaTypeDefinition.InGroupOrder(
        [
            Track("Gulls", "Ada Moss", "Low Tide", 3),
            Track("Harbour", "Ada Moss", "Grey Tide", 1),
            Track("No number", "Ada Moss", "Low Tide", null),
            Track("Pier", "Ada Moss", "Low Tide", 1)
        ]);

        CollectionAssert.AreEqual(new[] { "Harbour", "Pier", "Gulls", "No number" }, ordered.Select(track => track.Title).ToArray());
    }
}
