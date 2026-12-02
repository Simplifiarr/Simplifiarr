using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Services.Metadata;

namespace Simplifiarr.Tests;

[TestClass]
public class DailyShowTests
{
    [TestMethod]
    public void A_daily_shows_episode_is_read_by_its_air_date()
    {
        var parsed = new ReleaseParser().Parse("Night.Pier.Tonight.2026.11.30.Low.Tide.720p.WEB.h264-GRP");

        Assert.IsTrue(parsed.IsTv, "Not a film called Night Pier Tonight (2026).");
        Assert.AreEqual(new DateOnly(2026, 11, 30), parsed.AirDate);
        Assert.AreEqual("Night Pier Tonight", parsed.NormalizedTitle);
        Assert.IsNull(parsed.Year);

        Assert.AreEqual(new DateOnly(2026, 12, 1), new ReleaseParser().Parse("Night Pier Tonight - 2026-12-01 - Shore").AirDate);
    }

    [TestMethod]
    public void A_film_with_a_year_is_still_a_film()
    {
        var parsed = new ReleaseParser().Parse("Harbour.Lights.2019.1080p.WEB.h264-GRP");

        Assert.IsFalse(parsed.IsTv);
        Assert.AreEqual(2019, parsed.Year);
        Assert.IsNull(parsed.AirDate);
    }

    [TestMethod]
    public void Two_days_of_a_daily_show_are_two_episodes_and_one_day_twice_is_one()
    {
        var parser = new ReleaseParser();
        var first = CopiesService.VideoIdentity(parser, @"M:\TV\Night Pier Tonight\Season 31\Night.Pier.Tonight.2026.11.30.Low.Tide.720p.WEB.mkv", false);
        var second = CopiesService.VideoIdentity(parser, @"M:\TV\Night Pier Tonight\Season 31\Night.Pier.Tonight.2026.12.01.Shore.720p.WEB.mkv", false);
        var again = CopiesService.VideoIdentity(parser, @"N:\Downloads\Night.Pier.Tonight.2026.11.30.Low.Tide.1080p.WEB.mkv", false);

        Assert.IsNotNull(first);
        Assert.AreNotEqual(first, second);
        Assert.AreEqual(first, again, "The same day's episode in another version.");
    }

    [TestMethod]
    public void The_Metadata_TV_tab_takes_a_dated_file_for_the_episode_it_names()
    {
        var item = new MetadataItem
        {
            Id = "e",
            Kind = MetadataKind.Tv,
            Name = "Low Tide",
            Path = @"M:\TV\Night Pier Tonight\Season 31\Night.Pier.Tonight.2026.11.30.Low.Tide.720p.WEB.mkv",
            Level = MetadataLevel.Episode,
            Season = 31,
            Episode = 25
        };

        Assert.IsTrue(MetadataPlanner.FileNameHasEpisode(item), "Its air date says which episode it is: not a film kept in the show's folder.");
        Assert.AreEqual(new DateOnly(2026, 11, 30), MetadataPlanner.AirDateIn(Path.GetFileNameWithoutExtension(item.Path)));
        Assert.IsNull(MetadataPlanner.AirDateIn("Harbour Lights 2019 1080p"));
    }
}
