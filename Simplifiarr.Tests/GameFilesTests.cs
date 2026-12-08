using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

[TestClass]
public class GameFilesTests
{
    [TestMethod]
    [DataRow(@"G:\Games\psx\Pier Racer (USA)\Pier Racer (USA).bin", true)]
    [DataRow(@"G:\Games\psx\Pier Racer (USA)\Pier Racer (USA).cue", true)]
    [DataRow(@"G:\Stuff\roms\snes\Gulls.sfc", true)]
    [DataRow(@"G:\Stuff\Roms\psx\Night Pier (USA)", true)]
    [DataRow(@"M:\Movies\Night Pier (2021)\Night Pier (2021).mkv", false)]
    [DataRow(@"M:\Movies\Night Pier (2021)\Night Pier (2021).iso", false)]
    public void Game_files_are_told_from_films(string path, bool isGame) =>
        Assert.AreEqual(isGame, GameFiles.IsGame(path));
}
