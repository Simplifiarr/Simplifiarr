namespace Simplifiarr.Core.Models;

public enum HistoryActionType
{
    ConversionSucceeded,
    ConversionFailed,
    QuarantineDeleted,
    BatchCompleted,
    PromotionSucceeded,
    PromotionFailed,
    DownloadCopyRemoved,
    JunkFileQuarantined,
    QuarantineRestored,
    DuplicateQuarantined,
    PlaybackErrorFixed,
    PermissionsRestored,
    SeedMoved,
    TitleMoved,
    TitleDeleted,
    SizeReduced,
    EpisodeRolledOff,
    MovieRolledOff,
    SeasonMerged,
    MusicTidied,
    MusicConverted,
    MusicTagged,
    CoverAdded,
    MetadataFixed,
    MetadataUndone,
    LostTitleFixed,
    LostTitleUndone,
    EmptyLibraryKept,
    DoubleEpisodeFixed,
    DoubleEpisodeUndone,
    EpisodeVersionsJoined,
    EpisodeVersionsUndone
}

