using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;

namespace Simplifiarr.Tests;

[TestClass]
public class JellyfinFolderCheckTests
{
    private static Task<List<SetupCheck>> CheckAsync(string[] there, params JellyfinLibrary[] libraries) =>
        JellyfinFolderCheck.CheckAsync(libraries, folder => there.Contains(folder), id => Task.FromResult<int?>(id == "films" ? 21 : null));

    [TestMethod]
    public async Task A_library_with_no_folder_left_is_pointed_out_with_how_many_titles_it_still_lists()
    {
        var checks =
            await CheckAsync(
                [@"R:\TV"],
                new JellyfinLibrary("films", "Low Tide Films", [@"S:\Films"]),
                new JellyfinLibrary("tv", "Shows", [@"R:\TV"]));

        var libraries = checks.Single(check => check.Id == "jellyfin-libraries");

        Assert.AreEqual(SetupStatus.Manual, libraries.Status);
        StringAssert.Contains(libraries.Detail, "\"Low Tide Films\"");
        StringAssert.Contains(libraries.Detail, @"S:\Films");
        StringAssert.Contains(libraries.Detail, "21 title(s)");
        Assert.AreEqual(SetupStatus.Ok, checks.Single(check => check.Id == "jellyfin-folders").Status, "Said once, not twice.");
    }

    [TestMethod]
    public async Task One_missing_folder_of_several_is_named_with_its_library()
    {
        var checks = await CheckAsync([@"R:\TV"], new JellyfinLibrary("tv", "Shows", [@"R:\TV", @"S:\TV"]));

        Assert.AreEqual(SetupStatus.Ok, checks.Single(check => check.Id == "jellyfin-libraries").Status);

        var folders = checks.Single(check => check.Id == "jellyfin-folders");

        Assert.AreEqual(SetupStatus.Manual, folders.Status);
        StringAssert.Contains(folders.Detail, @"S:\TV (Shows)");
        Assert.DoesNotContain(@"R:\TV", folders.Detail);
    }

    [TestMethod]
    public async Task Nothing_is_said_when_all_is_there_or_jellyfin_is_on_another_computer()
    {
        var fine = await CheckAsync([@"R:\TV"], new JellyfinLibrary("tv", "Shows", [@"R:\TV", @"\\pier\tv"]));

        Assert.IsTrue(fine.All(check => check.Status == SetupStatus.Ok), "A network folder isn't judged from here.");

        var elsewhere = await CheckAsync([], new JellyfinLibrary("tv", "Shows", ["/media/tv"]), new JellyfinLibrary("films", "Films", ["/media/films"]));

        Assert.AreEqual(SetupStatus.Skipped, elsewhere.Single().Status);
    }

    private static async Task<SetupCheck> CheckEmptiedAsync(string id, params EmptiedLibrary[] emptied) =>
        (await JellyfinFolderCheck.CheckAsync(
            [new JellyfinLibrary("tv", "Shows", [@"R:\TV", @"S:\TV"])],
            folder => folder == @"R:\TV",
            _ => Task.FromResult<int?>(null),
            emptied))
        .Single(check => check.Id == id);

    [TestMethod]
    public async Task An_empty_or_missing_folder_with_titles_listed_gets_a_button_that_asks_first()
    {
        var gone = new EmptiedLibrary(@"S:\TV", null) { Library = "Shows", Missing = true, Listed = ["Tide Tables"], OnlyHere = ["Tide Tables"] };
        var check = await CheckEmptiedAsync("jellyfin-folders", gone);

        Assert.AreEqual(SetupStatus.CanFix, check.Status);
        StringAssert.Contains(check.Detail, "still lists 1 title(s) in it: Tide Tables.");
        StringAssert.Contains(check.Confirm, @"S:\TV (made again where it's gone)");
        StringAssert.Contains(check.Confirm, "no other copy");
        Assert.AreEqual(SetupStatus.Ok, (await CheckEmptiedAsync("jellyfin-empty", gone)).Status);

        var empty = gone with { Path = @"R:\TV", Missing = false };
        Assert.AreEqual(SetupStatus.CanFix, (await CheckEmptiedAsync("jellyfin-empty", empty)).Status);

        // Not while it would make Sonarr download again.
        check = await CheckEmptiedAsync("jellyfin-empty", empty with { Waiting = "Sonarr still points there." });
        Assert.AreEqual(SetupStatus.Manual, check.Status);
        Assert.IsNull(check.Confirm);
        StringAssert.Contains(check.Detail, "Sonarr still points there.");
    }
}
