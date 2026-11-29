namespace Simplifiarr.Core.Models;

public enum MediaType
{
    Unknown = 0,

    Movie = 1,

    TvEpisode = 2,

    TvSeason = 3,

    Music = 4,

    Book = 5,

    Audiobook = 6,

    Comic = 7,

    /// <summary>A video that isn't a film or an episode: a custom "plain videos" library's.</summary>
    Video = 8,

    Other = 99
}
