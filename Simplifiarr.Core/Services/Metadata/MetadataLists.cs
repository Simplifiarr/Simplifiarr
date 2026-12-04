using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>Which list a checked item goes on.</summary>
public enum MetadataList
{
    /// <summary>Something to apply, a film in a show folder, or a question to answer.</summary>
    ToReview,

    /// <summary>Nothing found (or nothing safe): kept out of the way until wanted.</summary>
    NotFound,

    /// <summary>Found, but MusicBrainz hasn't answered for its IDs yet.</summary>
    Waiting
}

/// <summary>
/// The lists the Metadata Fixer shows, in one place, so the page, its tab
/// counts and the nightly log all agree on what's waiting for someone.
/// </summary>
public static class MetadataLists
{
    public static MetadataList Of(MetadataReview review) =>
        review.WaitingForMusicBrainz ? MetadataList.Waiting
        : review.Changes.Count > 0 || review.Film is not null || review.Questions.Count > 0 || review.SoundMismatches.Count > 0 ? MetadataList.ToReview
        : MetadataList.NotFound;

    public static IEnumerable<MetadataReview> On(IEnumerable<MetadataReview> reviews, MetadataList list) =>
        reviews.Where(review => Of(review) == list);

    /// <summary>What needs someone: the count on a tab.</summary>
    public static int ToReview(IEnumerable<MetadataReview> reviews) =>
        reviews.Count(review => Of(review) == MetadataList.ToReview);
}
