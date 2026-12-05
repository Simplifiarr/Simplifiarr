using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;

namespace Simplifiarr.Tests;

[TestClass]
public class AuthorPictureTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [TestMethod]
    public void SaysHowSureAnAuthorIs()
    {
        Assert.AreEqual(CoverMatch.Close, CoverService.AuthorMatch("Ada Moss", "ada moss"));
        Assert.AreEqual(CoverMatch.Unsure, CoverService.AuthorMatch("Ada Moss", "A. Moss"), "Only the surname agrees: one to check.");
        Assert.IsNull(CoverService.AuthorMatch("Ada Moss", "Low Tide"));
    }

    [TestMethod]
    public void ReadsOpenLibrarysAuthorsAndPhotos()
    {
        var search =
            Json("""
                 {"docs": [
                   {"key": "OL2A", "name": "Ada Moss", "work_count": 3},
                   {"key": "OL1A", "name": "Ada Moss", "work_count": 40},
                   {"key": "OL3A", "name": "Low Tide", "work_count": 90}
                 ]}
                 """);

        var authors = CoverService.ParseOpenLibraryAuthors(search, "Ada Moss");

        CollectionAssert.AreEqual(new[] { "OL1A", "OL2A" }, authors.Select(author => author.Key).ToArray(), "The best known one first; someone else left out.");

        var photos = CoverService.OpenLibraryAuthorPhotos(Json("""{"photos": [-1, 555]}"""), "Ada Moss", CoverMatch.Close);

        Assert.AreEqual("https://covers.openlibrary.org/a/id/555-L.jpg", photos.Single().Url, "A removed photo (a negative id) is left out.");
        Assert.IsEmpty(CoverService.OpenLibraryAuthorPhotos(Json("""{"name": "Ada Moss"}"""), "Ada Moss", CoverMatch.Close));
    }

    [TestMethod]
    public void ReadsAudiblesAuthorsAndPhotos()
    {
        var authors = CoverService.ParseAudnexusAuthors(Json("""[{"asin": "B0AAA", "name": "Ada Moss"}, {"asin": "B0BBB", "name": "Low Tide"}]"""), "Ada Moss");

        Assert.AreEqual("B0AAA", authors.Single().Asin);

        var photo = CoverService.AudnexusAuthorPhoto(Json("""{"image": "http://images.example.com/author/pic._SL500_.jpg"}"""), "Ada Moss", CoverMatch.Close);

        Assert.IsNotNull(photo);
        Assert.AreEqual("https://images.example.com/author/pic.jpg", photo.Url, "Full size, over https.");
        Assert.AreEqual("https://images.example.com/author/pic._SL500_.jpg", photo.FallbackUrl);
        Assert.IsNull(CoverService.AudnexusAuthorPhoto(Json("""{"name": "Ada Moss"}"""), "Ada Moss", CoverMatch.Close));
    }

    [TestMethod]
    public void AnAuthorsPictureIsGivenToJellyfin()
    {
        var author = new CoverItem("p", CoverKind.Author, "Ada Moss", "Ada Moss", string.Empty, null, string.Empty, false);

        var target = CoverService.TargetFor(author, "image/jpeg", []);

        Assert.IsNull(target.File);
        StringAssert.Contains(target.WhyNot, "author");
    }
}
