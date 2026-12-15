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
                [@"M:\TV"],
                new JellyfinLibrary("films", "Low Tide Films", [@"N:\Films"]),
                new JellyfinLibrary("tv", "Shows", [@"M:\TV"]));

        var libraries = checks.Single(check => check.Id == "jellyfin-libraries");

        Assert.AreEqual(SetupStatus.Manual, libraries.Status);
        StringAssert.Contains(libraries.Detail, "\"Low Tide Films\"");
        StringAssert.Contains(libraries.Detail, @"N:\Films");
        StringAssert.Contains(libraries.Detail, "21 title(s)");
        Assert.AreEqual(SetupStatus.Ok, checks.Single(check => check.Id == "jellyfin-folders").Status, "Said once, not twice.");
    }

    [TestMethod]
    public async Task One_missing_folder_of_several_is_named_with_its_library()
    {
        var checks = await CheckAsync([@"M:\TV"], new JellyfinLibrary("tv", "Shows", [@"M:\TV", @"N:\TV"]));

        Assert.AreEqual(SetupStatus.Ok, checks.Single(check => check.Id == "jellyfin-libraries").Status);

        var folders = checks.Single(check => check.Id == "jellyfin-folders");

        Assert.AreEqual(SetupStatus.Manual, folders.Status);
        StringAssert.Contains(folders.Detail, @"N:\TV (Shows)");
        Assert.DoesNotContain(@"M:\TV", folders.Detail);
    }

    [TestMethod]
    public async Task Nothing_is_said_when_all_is_there_or_jellyfin_is_on_another_computer()
    {
        var fine = await CheckAsync([@"M:\TV"], new JellyfinLibrary("tv", "Shows", [@"M:\TV", @"\\pier\tv"]));

        Assert.IsTrue(fine.All(check => check.Status == SetupStatus.Ok), "A network folder isn't judged from here.");

        var elsewhere = await CheckAsync([], new JellyfinLibrary("tv", "Shows", ["/media/tv"]), new JellyfinLibrary("films", "Films", ["/media/films"]));

        Assert.AreEqual(SetupStatus.Skipped, elsewhere.Single().Status);
    }
}
