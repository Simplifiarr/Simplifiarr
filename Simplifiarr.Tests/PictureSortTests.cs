using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;

namespace Simplifiarr.Tests;

[TestClass]
public class PictureSortTests : TempFolderTest
{
    private static CoverItem Album(string name, int? year = null, DateTime? added = null, string path = "", string creator = "Ada Moss") =>
        new($"id-{name}", CoverKind.Album, name, creator, "", year, path, false) { Added = added };

    private static CoverItem Book(string name, string path) =>
        new($"id-{name}", CoverKind.Book, name, "Ada Moss", "", null, path, false);

    [TestMethod]
    public void Covers_sort_by_name_date_added_or_year_with_unknowns_last()
    {
        var pier = Album("Pier", 2001, new DateTime(2026, 3, 1));
        var gulls = Album("Gulls", 1999, new DateTime(2026, 5, 1));
        var lantern = Album("Lantern Bay");
        var harbour = Album("Harbour Lights", 2001, new DateTime(2025, 1, 1));
        List<CoverItem> items = [pier, gulls, lantern, harbour];

        string Names(PictureSort sort) => string.Join(", ", PictureSorts.Order(items, sort).Select(item => item.Name));

        Assert.AreEqual("Gulls, Harbour Lights, Lantern Bay, Pier", Names(PictureSort.NameAscending));
        Assert.AreEqual("Pier, Lantern Bay, Harbour Lights, Gulls", Names(PictureSort.NameDescending));
        Assert.AreEqual("Gulls, Pier, Harbour Lights, Lantern Bay", Names(PictureSort.RecentlyAdded), "No date added goes last.");
        Assert.AreEqual("Harbour Lights, Pier, Gulls, Lantern Bay", Names(PictureSort.NewestYear), "Same year by name; no year last.");
        Assert.AreEqual("Gulls, Harbour Lights, Pier, Lantern Bay", Names(PictureSort.OldestYear), "No year last either way.");
    }

    [TestMethod]
    public async Task Jellyfin_is_asked_for_posters_in_the_chosen_order()
    {
        var web = new FakePosterWeb();
        var jellyfin = new JellyfinClient(new HttpClient(web), new JellyfinSettings());

        async Task<string> Asked(PictureSort sort)
        {
            web.Requests.Clear();

            try
            {
                await jellyfin.FindPosterItemsAsync("Movie", null, 0, 60, sort);
            }
            catch (InvalidOperationException)
            {
                // The fake has no list to give; only the question matters.
            }

            return web.Requests.Single();
        }

        StringAssert.Contains(await Asked(PictureSort.NameAscending), "SortBy=SortName&SortOrder=Ascending");
        StringAssert.Contains(await Asked(PictureSort.NameDescending), "SortBy=SortName&SortOrder=Descending");
        StringAssert.Contains(await Asked(PictureSort.RecentlyAdded), "SortBy=DateCreated,SortName&SortOrder=Descending,Ascending");
        StringAssert.Contains(await Asked(PictureSort.NewestYear), "SortBy=ProductionYear,SortName&SortOrder=Descending,Ascending");
        StringAssert.Contains(await Asked(PictureSort.OldestYear), "SortBy=ProductionYear,SortName&SortOrder=Ascending,Ascending");
    }

    [TestMethod]
    public void Changed_items_are_remembered_between_runs_and_an_undo_forgets_one()
    {
        var file = Path.Combine(Folder, "pictures-changed.json");

        new PictureChanges(file).Mark("one");

        var again = new PictureChanges(file);

        Assert.IsTrue(again.Has("ONE"), "Kept in its file; ids match whatever their case.");
        Assert.IsFalse(again.Has("two"));

        again.Unmark("one");

        Assert.IsFalse(new PictureChanges(file).Has("one"));
    }

    [TestMethod]
    public async Task Setting_a_poster_marks_it_changed_and_undoing_it_unmarks_it()
    {
        const string Film = "11111111111111111111111111111111";
        var web = new FakePosterWeb();
        var settings = new JellyfinSettings();
        var http = new HttpClient(web);
        var changes = new PictureChanges(Path.Combine(Folder, "pictures-changed.json"));
        var posters = new PosterService(http, new JellyfinClient(http, settings), settings, changes);

        web.Give(Film, "Primary", FakePosterWeb.Jpeg);

        var change = await posters.SetFromImageAsync(Film, FakePosterWeb.Png);

        Assert.IsTrue(changes.Has(Film));

        await posters.UndoAsync(change);

        Assert.IsFalse(changes.Has(Film), "What was there is back.");
    }

    [TestMethod]
    public void Covers_added_before_are_found_in_the_history_by_where_they_went()
    {
        HistoryRecord Added(string path, bool success = true) =>
            new() { ActionType = HistoryActionType.CoverAdded, LibraryPath = path, Success = success };

        var places = PictureChanges.CoverPlaces(
        [
            Added("/music/Ada Moss/Low Tide/folder.jpg"),
            Added("/books/Ada Moss/Night Shift.epub"),
            Added("/books/Lantern Bay/cover.png"),
            Added("/music/Ada Moss/Gulls", success: false),
            new HistoryRecord { ActionType = HistoryActionType.PromotionSucceeded, LibraryPath = "/music/Ada Moss/Pier", Success = true }
        ]);

        var none = new PictureChanges(Path.Combine(Folder, "pictures-changed.json"));

        bool Changed(CoverItem item) => PictureChanges.Changed(none, item, places);

        Assert.IsTrue(Changed(Album("Low Tide", path: @"\music\Ada Moss\Low Tide\")), "Saved in the album's folder.");
        Assert.IsTrue(Changed(Album("Low Tide", path: "/music/Ada Moss/Low Tide")), "Either slash.");
        Assert.IsTrue(Changed(Book("Night Shift", "/books/Ada Moss/Night Shift.epub")), "Given to Jellyfin for the book itself.");
        Assert.IsFalse(Changed(Book("Harbour Lights", "/books/Ada Moss/Harbour Lights.epub")), "Not its neighbour in the same folder.");
        Assert.IsTrue(Changed(Book("Lantern Bay", "/books/Lantern Bay/Lantern Bay.epub")), "A cover saved in a folder the book has to itself.");
        Assert.IsFalse(Changed(Album("Gulls", path: "/music/Ada Moss/Gulls")), "A cover that failed changed nothing.");
        Assert.IsFalse(Changed(Album("Pier", path: "/music/Ada Moss/Pier")), "Only cover records count.");

        none.Mark("id-Pier");

        Assert.IsTrue(Changed(Album("Pier", path: "/music/Ada Moss/Pier")), "Kept by id from now on.");
    }
}
