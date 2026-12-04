using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

[TestClass]
public class SourceTallyTests
{
    [TestMethod]
    public void Requests_are_counted_by_source_and_answer_since_a_check_started()
    {
        var start = SourceTally.Snapshot();

        SourceTally.Request(new Uri("https://musicbrainz.org/ws/2/release/x"), 200);
        SourceTally.Request(new Uri("https://musicbrainz.org/ws/2/release/y"), 503);
        SourceTally.Request(new Uri("https://musicbrainz.org/ws/2/release/z"), 404);
        SourceTally.Request(new Uri("https://api.acoustid.org/v2/lookup"), 200);
        SourceTally.Add(SourceTally.AcoustId, SourceTally.Remembered);
        SourceTally.Request(new Uri("https://api.deezer.com/search/album"), null);
        SourceTally.Request(new Uri("http://localhost:8080/api/v2/torrents/info"), 200);

        var counts = SourceTally.Since(start).ToDictionary(count => count.Source);

        CollectionAssert.AreEqual(new[] { "MusicBrainz", "AcoustID", "Deezer" }, SourceTally.Since(start).Select(count => count.Source).ToList(), "MusicBrainz first, and only the metadata sources.");
        Assert.AreEqual(new SourceCount("MusicBrainz", 1, 1, 1, 0, 0), counts["MusicBrainz"]);
        Assert.AreEqual(new SourceCount("AcoustID", 1, 0, 0, 0, 1), counts["AcoustID"]);
        Assert.AreEqual(1, counts["Deezer"].Failed);
        Assert.AreEqual("refused", SourceTally.Outcome(429));
    }
}
