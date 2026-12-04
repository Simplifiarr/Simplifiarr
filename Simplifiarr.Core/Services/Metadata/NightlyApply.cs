using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>What a nightly check applies by itself.</summary>
public static class NightlyApply
{
    /// <summary>The exact matches with something to change and nothing to ask, with every change they have.</summary>
    public static List<MetadataApply> Exact(IEnumerable<MetadataReview> reviews) =>
        reviews
            .Where(review => review.Match == MetadataMatch.Exact && review.Changes.Count > 0 && review.Questions.Count == 0 && review.SoundMismatches.Count == 0)
            .Select(review => new MetadataApply(review, review.Changes.Select(change => change.Field).ToList()))
            .ToList();
}
