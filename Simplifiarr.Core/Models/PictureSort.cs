namespace Simplifiarr.Core.Models;

/// <summary>The orders the poster and cover lists can be shown in.</summary>
public enum PictureSort
{
    NameAscending,
    NameDescending,
    RecentlyAdded,
    NewestYear,
    OldestYear
}

/// <summary>Which titles the poster and cover lists show.</summary>
public enum PictureShow
{
    Everything,

    /// <summary>No poster or cover, or (for posters) missing a chosen picture.</summary>
    Missing,

    /// <summary>Not changed by Simplifiarr.</summary>
    Unchanged
}

public static class PictureSorts
{
    public static readonly IReadOnlyList<(PictureSort Sort, string Label)> All =
    [
        (PictureSort.NameAscending, "Name A–Z"),
        (PictureSort.NameDescending, "Name Z–A"),
        (PictureSort.RecentlyAdded, "Recently added"),
        (PictureSort.NewestYear, "Newest year"),
        (PictureSort.OldestYear, "Oldest year")
    ];

    /// <summary>
    /// Jellyfin's SortBy and SortOrder for this order. The name breaks
    /// ties, A to Z.
    /// </summary>
    public static (string SortBy, string SortOrder) ForJellyfin(PictureSort sort) =>
        sort switch
        {
            PictureSort.NameDescending => ("SortName", "Descending"),
            PictureSort.RecentlyAdded => ("DateCreated,SortName", "Descending,Ascending"),
            PictureSort.NewestYear => ("ProductionYear,SortName", "Descending,Ascending"),
            PictureSort.OldestYear => ("ProductionYear,SortName", "Ascending,Ascending"),
            _ => ("SortName", "Ascending")
        };

    /// <summary>
    /// Covers in this order. Titles with no year go last in either year
    /// order, and ones with no date added go last.
    /// </summary>
    public static List<CoverItem> Order(IEnumerable<CoverItem> items, PictureSort sort)
    {
        var byName = StringComparer.CurrentCultureIgnoreCase;

        return sort switch
        {
            PictureSort.NameDescending => items.OrderByDescending(item => item.Name, byName).ToList(),
            PictureSort.RecentlyAdded => items.OrderBy(item => item.Added is null).ThenByDescending(item => item.Added).ThenBy(item => item.Name, byName).ToList(),
            PictureSort.NewestYear => items.OrderBy(item => item.Year is null).ThenByDescending(item => item.Year).ThenBy(item => item.Name, byName).ToList(),
            PictureSort.OldestYear => items.OrderBy(item => item.Year is null).ThenBy(item => item.Year).ThenBy(item => item.Name, byName).ToList(),
            _ => items.OrderBy(item => item.Name, byName).ToList()
        };
    }
}
