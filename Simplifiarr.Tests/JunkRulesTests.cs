using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;

namespace Simplifiarr.Tests;

[TestClass]
public class JunkRulesTests
{
    private static FileRecord File(string path, long size = 1000)
    {
        var extension = Path.GetExtension(path);

        return new FileRecord
        {
            FullPath = path,
            FileName = Path.GetFileName(path),
            Extension = extension,
            FileType = FileScannerService.FileTypeOf(extension),
            SizeBytes = size
        };
    }

    private static string? Why(string path, JunkRules rules, bool book = false) =>
        JunkFileScannerService.Classify(File(path), book, rules);

    [TestMethod]
    public void The_defaults_match_what_junk_always_meant()
    {
        var rules = new JunkRules();

        Assert.AreEqual("Junk file type (.sfv)", Why(@"D:\Movies\A (2020)\a.sfv", rules));
        Assert.AreEqual("Sample video file", Why(@"D:\Movies\A (2020)\a-sample.mkv", rules));
        Assert.AreEqual("Leftover file in a Sample folder", Why(@"D:\Movies\A (2020)\Sample\a.nfo", rules));
        Assert.IsNotNull(Why(@"D:\Movies\A (2020)\screen1.jpg", rules));

        Assert.IsNull(Why(@"D:\Movies\A (2020)\movie.nfo", rules));
        Assert.IsNull(Why(@"D:\Movies\A (2020)\poster.jpg", rules));

        // Every picture the Posters page can set, plus box art and
        // numbered extra backdrops, is artwork.
        foreach (var picture in new[] { "clearart.png", "logo.png", "landscape.jpg", "banner.jpg", "disc.png", "box.jpg", "backdrop1.jpg", "backdrop12.jpg" })
        {
            Assert.IsNull(Why($@"D:\Movies\A (2020)\{picture}", rules), picture);
        }

        Assert.IsNull(Why(@"D:\TV\A\season01-landscape.jpg", rules));

        // Unticking a kind of picture makes its files junk, numbered and
        // season ones included; other kinds are still kept.
        rules.UnwantedPictures.Add("Box");
        rules.UnwantedPictures.Add("Backdrop");
        Assert.AreEqual("Box art, which you don't keep", Why(@"D:\Movies\A (2020)\box.jpg", rules));
        Assert.AreEqual("Backdrops, which you don't keep", Why(@"D:\Movies\A (2020)\backdrop2.jpg", rules));
        Assert.IsNotNull(Why(@"D:\Movies\A (2020)\boxrear.jpg", rules));
        Assert.IsNull(Why(@"D:\Movies\A (2020)\folder.jpg", rules));
        rules.UnwantedPictures.Clear();
        Assert.IsNull(Why(@"D:\Movies\A (2020)\A (2020).mkv", rules, book: false));
        Assert.IsNull(Why(@"D:\Books\A\metadata.json", rules, book: true));
    }

    [TestMethod]
    public void Each_kind_can_be_turned_off()
    {
        var rules = new JunkRules
        {
            SampleVideos = false,
            SampleFolderLeftovers = false,
            UnrecognizedImages = false,
            Extensions = []
        };

        Assert.IsNull(Why(@"D:\Movies\A (2020)\a.sfv", rules));
        Assert.IsNull(Why(@"D:\Movies\A (2020)\a-sample.mkv", rules));
        Assert.IsNull(Why(@"D:\Movies\A (2020)\Sample\a.nfo", rules));
        Assert.IsNull(Why(@"D:\Movies\A (2020)\screen1.jpg", rules));
    }

    [TestMethod]
    public void Added_types_and_names_count_but_media_never_does()
    {
        var rules = new JunkRules
        {
            Extensions = [".nfo", "EXE", ".mkv"],
            JunkNames = ["RARBG*.txt", "*.website"]
        };

        Assert.AreEqual("Junk file type (.nfo)", Why(@"D:\Movies\A (2020)\movie.nfo", rules));
        Assert.AreEqual("Junk file type (.exe)", Why(@"D:\Movies\A (2020)\Setup.exe", rules));
        Assert.AreEqual("Name you marked as junk", Why(@"D:\Movies\A (2020)\RARBG_DO_NOT_MIRROR.txt", rules));
        Assert.AreEqual("Name you marked as junk", Why(@"D:\Movies\A (2020)\Visit.website", rules));

        // A media type in the list is ignored.
        Assert.IsNull(Why(@"D:\Movies\A (2020)\A (2020).mkv", rules));
    }

    [TestMethod]
    public void Never_junk_wins_over_everything()
    {
        var rules = new JunkRules { KeepNames = ["*.sfv", "sample.mkv"] };

        Assert.IsNull(Why(@"D:\Movies\A (2020)\a.sfv", rules));
        Assert.IsNull(Why(@"D:\Movies\A (2020)\Sample\sample.mkv", rules));
        Assert.IsNotNull(Why(@"D:\Movies\A (2020)\a.md5", rules));
    }

    [TestMethod]
    public void File_types_are_tidied_and_nonsense_is_refused()
    {
        Assert.AreEqual(".exe", JunkRules.NormalizeExtension("EXE"));
        Assert.AreEqual(".par2", JunkRules.NormalizeExtension(" *.PAR2 "));
        Assert.AreEqual(".!qb", JunkRules.NormalizeExtension(".!qB"));
        Assert.AreEqual("Junk file type (.!qb)", Why(@"D:\Movies\A (2020)\A (2020).mkv.!qB", new JunkRules { Extensions = [".!qb"] }));
        Assert.IsNull(JunkRules.NormalizeExtension(".a/b"));
        Assert.IsNull(JunkRules.NormalizeExtension("."));
        Assert.IsNull(JunkRules.NormalizeExtension("a b"));
        Assert.IsNull(JunkRules.NormalizeExtension(""));
    }

    [TestMethod]
    public void Name_patterns_use_star_and_question_mark()
    {
        Assert.IsTrue(JunkFileScannerService.NameMatches("RARBG.txt", "rarbg*.TXT"));
        Assert.IsTrue(JunkFileScannerService.NameMatches("a1.nfo", "a?.nfo"));
        Assert.IsFalse(JunkFileScannerService.NameMatches("a12.nfo", "a?.nfo"));
        Assert.IsFalse(JunkFileScannerService.NameMatches("movie.nfo.bak", "*.nfo"));
        Assert.IsFalse(JunkFileScannerService.NameMatches("anything", " "));
    }

    [TestMethod]
    public void A_release_nfo_is_junk_but_metadata_nfos_are_kept()
    {
        var folder = Directory.CreateTempSubdirectory("junk-nfo").FullName;

        try
        {
            string Nfo(string name, string text)
            {
                var path = Path.Combine(folder, name);
                System.IO.File.WriteAllText(path, text, new System.Text.UTF8Encoding(true));

                return path;
            }

            var rules = new JunkRules();
            var release = Nfo("Show.S01E01.nfo", "  ___  RELEASE GROUP  ___\r\n Video: x265 1080p\r\n Greets to all\r\n");
            var episode = Nfo("Show S01E02.nfo", "<?xml version=\"1.0\"?>\n<episodedetails><title>Two</title></episodedetails>");
            var link = Nfo("Film (2020).nfo", "https://www.imdb.com/title/tt0133093/");
            var broken = Nfo("tvshow.nfo", "<tvshow><title>Show</title>");

            Assert.AreEqual("Release notes .nfo (not metadata)", Why(release, rules));
            Assert.IsNull(Why(episode, rules));
            Assert.IsNull(Why(link, rules));
            Assert.IsNull(Why(broken, rules));
            Assert.IsNull(Why(Path.Combine(folder, "gone.nfo"), rules));
            Assert.IsNull(Why(release, new JunkRules { ReleaseNfos = false }));

            // Only the XML header line: empty, and the metadata writer may write over it.
            var stub = Nfo("Show S01E03.nfo", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            Assert.AreEqual("Empty .nfo (holds nothing)", Why(stub, rules));
            Assert.IsTrue(Simplifiarr.Core.Services.Metadata.MovieNfoWriter.IsNfo(stub, "episodedetails"));
            StringAssert.Contains(Simplifiarr.Core.Services.Metadata.MovieNfoWriter.Write(System.IO.File.ReadAllText(stub), [], "episodedetails"), "<episodedetails");

            // A name with a stray control character (a garbled "ō") is still read.
            var odd = Nfo("Show.S02E11.KÅ\u008D.No.Mono.nfo", "<?xml version=\"1.0\"?>\n<episodedetails><title>Eleven</title></episodedetails>");
            Assert.IsTrue(Simplifiarr.Core.Services.Metadata.MovieNfoWriter.IsNfo(odd, "episodedetails"));
            Assert.IsNull(Why(odd, rules));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
