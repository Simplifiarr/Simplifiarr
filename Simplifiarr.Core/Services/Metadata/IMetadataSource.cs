using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// One place metadata comes from (TMDB, fanart.tv, MusicBrainz...), for
/// one kind of media.
/// </summary>
public interface IMetadataSource
{
    /// <summary>Its name as people know it; also how rules refer to it.</summary>
    string Name { get; }

    MetadataKind Kind { get; }

    /// <summary>
    /// A source that works out which title an item is (by name and year,
    /// or an id). Other sources then look it up by the ids it found.
    /// </summary>
    bool IsMatcher { get; }

    /// <summary>
    /// A matcher asked only when the ones before it found nothing: one
    /// with a small daily allowance (OMDb).
    /// </summary>
    bool IsBackup => false;

    /// <summary>The fields it can fill.</summary>
    IReadOnlyCollection<string> Provides { get; }

    /// <summary>Why it can't be used now (no API key...), or null when it can.</summary>
    string? NotReady(SimplifiarrSettings settings);

    /// <summary>
    /// What it has for this item, or null when it couldn't tell.
    /// <paramref name="ids"/> are the ids known so far ("tmdb:603"...);
    /// <paramref name="chosenId"/>, when given, is the id someone picked
    /// by hand, which is used as it is.
    /// </summary>
    Task<MetadataFound?> LookupAsync(
        MetadataItem item,
        IReadOnlyList<string> ids,
        SimplifiarrSettings settings,
        string? chosenId,
        CancellationToken cancellationToken);
}
