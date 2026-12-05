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
    public void ReadsWikipediasPhotoOfThePersonNotTheirAlbums()
    {
        var search =
            Json("""
                 {"query": {"pages": [
                   {"index": 2, "title": "Quiet Harbour (Ada Moss album)", "description": "2019 studio album by Ada Moss",
                    "original": {"source": "https://upload.wikimedia.org/a/harbour.jpg", "width": 300, "height": 300}},
                   {"index": 1, "title": "Ada Moss", "description": "English writer (born 1970)",
                    "original": {"source": "https://upload.wikimedia.org/a/ada.jpg?utm_source=x", "width": 1600, "height": 2000},
                    "thumbnail": {"source": "https://upload.wikimedia.org/a/500px-ada.jpg"}},
                   {"index": 3, "title": "Low Tide (band)", "description": "English band",
                    "original": {"source": "https://upload.wikimedia.org/a/tide.jpg", "width": 900, "height": 600}},
                   {"index": 4, "title": "Ada Moss (painter)", "description": "Painter", "original": {"source": "https://upload.wikimedia.org/a/logo.svg"}},
                   {"index": 5, "title": "Ada Moss bibliography", "description": "", "original": {"source": "https://upload.wikimedia.org/a/shelf.jpg"}}
                 ]}}
                 """);

        var photo = CoverService.ParseWikipediaPhotos(search, "Ada Moss").Single();

        Assert.AreEqual("https://upload.wikimedia.org/a/ada.jpg", photo.Url, "Without Wikipedia's tracking; the album and a drawing left out.");
        Assert.AreEqual(1600, photo.Width);
        Assert.AreEqual(CoverMatch.Close, photo.Match);

        Assert.AreEqual("https://upload.wikimedia.org/a/tide.jpg", CoverService.ParseWikipediaPhotos(search, "Low Tide").Single().Url, "\"(band)\" isn't part of the name.");
        Assert.IsEmpty(CoverService.ParseWikipediaPhotos(Json("""{"batchcomplete": true}"""), "Ada Moss"), "Nothing found.");

        var writer =
            Json("""
                 {"query": {"pages": [
                   {"index": 1, "title": "Grey Tide", "description": "American comic book writer and film director",
                    "original": {"source": "https://upload.wikimedia.org/a/grey.jpg", "width": 800, "height": 1000}},
                   {"index": 2, "title": "Grey Tide (novel)", "description": "1990 novel by Ada Moss",
                    "original": {"source": "https://upload.wikimedia.org/a/novel.jpg", "width": 800, "height": 1000}}
                 ]}}
                 """);

        Assert.AreEqual("https://upload.wikimedia.org/a/grey.jpg", CoverService.ParseWikipediaPhotos(writer, "Grey Tide").Single().Url, "A writer is kept; a novel of the same name isn't.");
    }

    [TestMethod]
    public void ReadsHardcoversAuthorPhotos()
    {
        var answer =
            Json("""
                 {"data": {"authors": [
                   {"name": "Ada Moss", "books_count": 2, "image": {"url": "https://assets.hardcover.app/a/2.jpg", "width": 400, "height": 600}},
                   {"name": "Ada Moss", "books_count": 30, "image": {"url": "https://assets.hardcover.app/a/1.jpg", "width": 800, "height": 1200}},
                   {"name": "Ada Moss", "books_count": 90, "image": null}
                 ]}}
                 """);

        var photos = CoverService.ParseHardcoverAuthors(answer, "Ada Moss");

        CollectionAssert.AreEqual(new[] { "https://assets.hardcover.app/a/1.jpg", "https://assets.hardcover.app/a/2.jpg" }, photos.Select(photo => photo.Url).ToArray(), "The best known first; one with no photo left out.");
        Assert.AreEqual(1200, photos[0].Height);
    }

    [TestMethod]
    public void ReadsHardcoversBookCovers()
    {
        var answer =
            Json("""
                 {"data": {"search": {"results": {"hits": [
                   {"document": {"title": "The Quiet Pier", "author_names": ["Ada Moss"], "image": {"url": "https://assets.hardcover.app/b/pier.jpg", "width": 1000, "height": 1500}}},
                   {"document": {"title": "Lantern House", "author_names": ["Grey Tide"], "image": {"url": "https://assets.hardcover.app/b/lantern.jpg"}}},
                   {"document": {"title": "The Quiet Pier", "author_names": ["Ada Moss"]}}
                 ]}}}}
                 """);

        var cover = CoverService.ParseHardcoverSearch(answer, "The Quiet Pier", "Ada Moss").Single();

        Assert.AreEqual("https://assets.hardcover.app/b/pier.jpg", cover.Url);
        Assert.AreEqual(CoverMatch.Close, cover.Match);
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
