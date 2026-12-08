namespace Simplifiarr.Core.Utilities;

/// <summary>"just now", "5 minutes ago", "yesterday": how long ago something happened.</summary>
public static class TimeAgo
{
    public static string Since(DateTime utc)
    {
        var age = DateTime.UtcNow - utc;

        return age.TotalMinutes < 1 ? "just now"
            : age.TotalMinutes < 2 ? "a minute ago"
            : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} minutes ago"
            : age.TotalHours < 2 ? "an hour ago"
            : age.TotalDays < 1 ? $"{(int)age.TotalHours} hours ago"
            : age.TotalDays < 2 ? "yesterday"
            : $"{(int)age.TotalDays} days ago";
    }
}
