using Simplifiarr.Core.Models;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// The Music tab's source. Albums are matched track by track (see
/// <see cref="MusicAlbumPlanner"/>), which the fixer does itself; this says
/// what the tab offers and that it needs no key.
/// </summary>
public sealed class MusicBrainzSource : IMetadataSource
{
    public string Name => MusicAlbumPlanner.SourceName;

    public MetadataKind Kind => MetadataKind.Music;

    public bool IsMatcher => true;

    public IReadOnlyCollection<string> Provides { get; } = MetadataFields.Album.Select(field => field.Key).ToList();

    public string? NotReady(SimplifiarrSettings settings) => null;

    public Task<MetadataFound?> LookupAsync(
        MetadataItem item,
        IReadOnlyList<string> ids,
        SimplifiarrSettings settings,
        string? chosenId,
        CancellationToken cancellationToken) =>
        Task.FromResult<MetadataFound?>(null);
}
