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

    private static Task<List<SetupCheck>> CheckEmptyAsync(string root, string[] listed) =>
        JellyfinFolderCheck.CheckAsync(
            [new JellyfinLibrary("tv", "Shows", [Path.Combine(root, "a"), Path.Combine(root, "b")])],
            _ => true,
            _ => Task.FromResult<int?>(null),
            folder => folder == Path.Combine(root, "a"),
            () => Task.FromResult<IReadOnlyList<string>>(listed));

    [TestMethod]
    public async Task An_empty_folder_jellyfin_still_lists_titles_in_is_pointed_out()
    {
        var root = Path.GetTempPath();

        var check =
            (await CheckEmptyAsync(root,
                [Path.Combine(root, "a", "Tide Tables"), Path.Combine(root, "a", "Tide Tables", "Season 01", "one.mkv"), Path.Combine(root, "b", "Harbour Lights", "one.mkv")]))
            .Single(entry => entry.Id == "jellyfin-empty");

        Assert.AreEqual(SetupStatus.Manual, check.Status);
        StringAssert.Contains(check.Detail, "1 title(s) in it: Tide Tables.");
        Assert.DoesNotContain("Harbour Lights", check.Detail);

        // Empty with nothing listed in it is how a new library starts.
        check = (await CheckEmptyAsync(root, [Path.Combine(root, "b", "Harbour Lights", "one.mkv")])).Single(entry => entry.Id == "jellyfin-empty");

        Assert.AreEqual(SetupStatus.Ok, check.Status);
    }
}
