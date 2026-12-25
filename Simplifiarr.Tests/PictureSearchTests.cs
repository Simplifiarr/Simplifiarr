using Simplifiarr.Core.Services;

namespace Simplifiarr.Tests;

[TestClass]
public sealed class PictureSearchTests
{
    [TestMethod]
    public void TheWordsAreEscapedAndTidied()
    {
        Assert.AreEqual(
            "https://www.bing.com/images/search?q=Simon%20%26%20Garfunkel%20photo",
            PictureSearch.Url("bing", "  Simon &  Garfunkel photo "));
    }

    [TestMethod]
    public void EverySiteTakesTheWords()
    {
        foreach (var site in PictureSearch.Sites)
        {
            StringAssert.EndsWith(PictureSearch.Url(site.Key, "a {0} b"), "=a%20%7B0%7D%20b");
        }
    }

    [TestMethod]
    public void AnUnknownSiteIsGoogle()
    {
        Assert.AreEqual("google", PictureSearch.Find("gone").Key);
        Assert.AreEqual("google", PictureSearch.Find(null).Key);
    }
}
