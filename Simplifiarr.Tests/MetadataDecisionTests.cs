using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services.Metadata;

namespace Simplifiarr.Tests;

[TestClass]
public class MetadataDecisionTests : TempFolderTest
{
    private static MetadataItem Item(string id = "pier", string? genre = null) =>
        new()
        {
            Id = id,
            Kind = MetadataKind.Movies,
            Name = "Harbour Lights",
            Path = $@"M:\Movies\{id}",
            Current = genre is null ? [] : new Dictionary<string, List<string>> { [MetadataFields.Genres] = [genre] }
        };

    private static MetadataReview Review(MetadataItem item, params MetadataChange[] changes) =>
        new() { Item = item, Match = MetadataMatch.Exact, Changes = [.. changes] };

    private static MetadataChange Plot(string now, string @new) => new(MetadataFields.Plot, now.Length == 0 ? [] : [now], [@new], "TMDB");

    [TestMethod]
    public void A_change_left_unticked_isnt_offered_again_until_its_values_change()
    {
        var decisions = new MetadataDecisions(Folder);
        var item = Item();

        decisions.Record(MetadataKind.Movies, item, Plot("", "A quiet pier."), MetadataDecisionKind.Declined);

        Assert.IsNull(decisions.Screen(MetadataKind.Movies, Review(item, Plot("", "A quiet pier."))));
        Assert.IsNull(decisions.Screen(MetadataKind.Movies, Review(item, Plot("", "a  quiet pier. "))), "Case and spacing don't count.");
        Assert.IsNotNull(decisions.Screen(MetadataKind.Movies, Review(item, Plot("", "A busy pier."))), "Something new was found: offered.");
        Assert.IsNotNull(decisions.Screen(MetadataKind.Movies, Review(Item("other"), Plot("", "A quiet pier."))), "Only for that item.");
        Assert.IsNotNull(decisions.Screen(MetadataKind.Tv, Review(item, Plot("", "A quiet pier."))), "Only on that tab.");

        var genres = new MetadataChange(MetadataFields.Genres, [], ["Drama"], "TMDB");
        var left = decisions.Screen(MetadataKind.Movies, Review(item, Plot("", "A quiet pier."), genres));

        Assert.AreEqual(MetadataFields.Genres, left!.Changes.Single().Field, "The rest of the review is still offered.");

        var again = new MetadataDecisions(Folder);
        Assert.IsNull(again.Screen(MetadataKind.Movies, Review(item, Plot("", "A quiet pier."))), "Kept on disk.");

        again.Forget(again.For(MetadataKind.Movies).Single().Id);
        Assert.IsNotNull(again.Screen(MetadataKind.Movies, Review(item, Plot("", "A quiet pier."))), "Ask again.");
    }

    [TestMethod]
    public void An_applied_change_offered_again_didnt_stick_and_is_said_once()
    {
        var decisions = new MetadataDecisions(Folder);
        var item = Item();
        var cast = new MetadataChange(MetadataFields.Cast, ["Low Tide|Pier"], ["Low Tide|Gull"], "TVDB");

        decisions.Record(MetadataKind.Movies, item, cast, MetadataDecisionKind.Applied);

        Assert.IsNull(decisions.Screen(MetadataKind.Movies, Review(item, cast)));
        Assert.AreEqual(MetadataDecisionKind.DidntStick, decisions.For(MetadataKind.Movies).Single().What);
    }

    [TestMethod]
    public void A_not_found_item_edited_by_hand_is_left_until_it_changes()
    {
        var decisions = new MetadataDecisions(Folder);
        var notFound = new MetadataReview { Item = Item(genre: "Drama"), Match = MetadataMatch.None };

        decisions.RecordItem(MetadataKind.Movies, notFound, MetadataDecisionKind.Edited);

        Assert.IsNull(decisions.Screen(MetadataKind.Movies, notFound));
        Assert.IsNotNull(decisions.Screen(MetadataKind.Movies, new MetadataReview { Item = Item(genre: "Comedy"), Match = MetadataMatch.None }), "Changed since: asked again.");
    }

    [TestMethod]
    public void Curly_quotes_dashes_and_hidden_characters_dont_count()
    {
        Assert.AreEqual(MetadataPlanner.Normal("Rock 'n' Roll Star - Live"), MetadataPlanner.Normal("Rock \u2019n\u2019 Roll\u00A0Star \u2013 Live\u200B"));
    }

    [TestMethod]
    public void An_episode_whose_nfo_name_is_taken_by_release_notes_isnt_offered_as_a_sure_fix()
    {
        var season = Path.Combine(Folder, "TV", "Harbour Lights", "Season 01");
        Directory.CreateDirectory(season);
        var video = Path.Combine(season, "Harbour Lights S01E01.mkv");
        File.WriteAllText(video, "x");

        var review =
            new MetadataReview
            {
                Item = new MetadataItem { Id = "e", Kind = MetadataKind.Tv, Name = "Pier", Path = video, Level = MetadataLevel.Episode, Season = 1, Episode = 1 },
                Match = MetadataMatch.Exact,
                Changes = [new MetadataChange(MetadataFields.Genres, [], ["Drama"], "TMDB")]
            };

        Assert.AreSame(review, MetadataFixerService.Blocked(review), "Nothing in the way: offered as it is.");

        File.WriteAllText(Path.ChangeExtension(video, ".nfo"), "Release notes, not XML.");

        var blocked = MetadataFixerService.Blocked(review);

        Assert.AreEqual(MetadataMatch.Unsure, blocked.Match, "Not applied by Apply all or the nightly run.");
        StringAssert.StartsWith(blocked.Problem, "Can't be fixed yet.");
    }
}
