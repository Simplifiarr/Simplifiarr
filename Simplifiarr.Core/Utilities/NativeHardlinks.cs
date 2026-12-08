using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Win32.SafeHandles;

namespace Simplifiarr.Core.Utilities;

/// <summary>
/// Direct Windows calls for hardlink work. These replace launching
/// fsutil.exe / cmd.exe once per file, which was by far the slowest part
/// of a scan. No third-party code: just kernel32.
/// </summary>
public static class NativeHardlinks
{
    /// <summary>
    /// What Windows knows about a file's identity: how many names point at
    /// it, and an id that is the same for every one of those names.
    /// </summary>
    public readonly record struct FileIdentity(
        uint VolumeSerialNumber,
        ulong FileIndex,
        int LinkCount);

    public static bool IsSupported =>
        OperatingSystem.IsWindows();

    /// <summary>
    /// True for a name inside a drive's Recycle Bin ("C:\$Recycle.Bin\...").
    /// A hardlinked file sent there keeps its other names' data alive, but
    /// nothing uses it: it goes when the Recycle Bin is emptied.
    /// </summary>
    public static bool IsInRecycleBin(string path) =>
        path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => string.Equals(part, "$Recycle.Bin", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// How much space removing these files gives back. A file only frees
    /// its size when every name it has goes with it: one that also has a
    /// name outside <paramref name="folder"/> (the library's copy, say) is
    /// counted as Shared instead. Two names of one file count once. A file
    /// Windows can't tell about counts as freed, as before.
    /// </summary>
    public static (long Freed, long Shared) MeasureRemoval(IEnumerable<(string Path, long SizeBytes)> files, string folder)
    {
        long freed = 0;
        long shared = 0;
        var counted = new HashSet<(uint, ulong)>();

        foreach (var (path, size) in files)
        {
            if (GetIdentity(path) is not { } identity || identity.LinkCount <= 1)
            {
                freed += size;
                continue;
            }

            if (!counted.Add((identity.VolumeSerialNumber, identity.FileIndex)))
            {
                continue;
            }

            var names = GetLinkPaths(path);

            var allGo =
                names.Count >= identity.LinkCount &&
                names.All(name =>
                    string.Equals(name, folder, StringComparison.OrdinalIgnoreCase) ||
                    PathContainment.IsPathUnderRoot(name, folder) ||
                    IsInRecycleBin(name));

            if (allGo)
            {
                freed += size;
            }
            else
            {
                shared += size;
            }
        }

        return (freed, shared);
    }

    /// <summary>
    /// This file's names other than <paramref name="known"/>, when every one
    /// of them is in the Recycle Bin; null when any is somewhere else, or
    /// they can't be read.
    /// </summary>
    public static List<string>? OtherNamesOnlyInRecycleBin(string path, IEnumerable<string> known)
    {
        if (GetIdentity(path) is not { LinkCount: > 1 } identity)
        {
            return [];
        }

        var knownNames = new HashSet<string>(known.Append(path), StringComparer.OrdinalIgnoreCase);
        var others = GetLinkPaths(path).Where(name => !knownNames.Contains(name)).ToList();

        // Windows said there are more names than it listed: can't be sure.
        if (others.Count + knownNames.Count(name => File.Exists(name)) < identity.LinkCount)
        {
            return null;
        }

        return others.All(IsInRecycleBin) ? others : null;
    }

    /// <summary>
    /// Returns null when the file can't be opened (missing, no access).
    /// </summary>
    public static FileIdentity? GetIdentity(string path)
    {
        if (!IsSupported)
        {
            return null;
        }

        // Asking for no access rights (0) reads metadata only, so this
        // works even while a torrent client has the file open.
        using var handle =
            CreateFileW(
                ToExtendedPath(path),
                0,
                FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero,
                FileMode.Open,
                FileFlagBackupSemantics,
                IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return null;
        }

        if (!GetFileInformationByHandle(handle, out var info))
        {
            return null;
        }

        return new FileIdentity(
            info.VolumeSerialNumber,
            ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow,
            (int)info.NumberOfLinks);
    }

    /// <summary>
    /// Creates <paramref name="newLinkPath"/> as another name for
    /// <paramref name="existingFilePath"/>. Returns null on success, or
    /// Windows' own explanation of what went wrong.
    /// </summary>
    public static string? CreateHardlink(
        string existingFilePath,
        string newLinkPath)
    {
        if (!IsSupported)
        {
            return "Hardlinks are only supported on Windows.";
        }

        if (CreateHardLinkW(
                ToExtendedPath(newLinkPath),
                ToExtendedPath(existingFilePath),
                IntPtr.Zero))
        {
            return null;
        }

        var error = Marshal.GetLastWin32Error();

        // "Incorrect function": the drive's file system has no hardlinks at all.
        if (error == 1 && WhyNoHardlinks(newLinkPath) is { } why)
        {
            return why;
        }

        return $"{new Win32Exception(error).Message} (Windows error {error})";
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> FormatNotes =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Why the drive <paramref name="path"/> is on can't hold hardlinks
    /// (exFAT, FAT32: only NTFS and ReFS can), or null when it can or it
    /// can't be told. Remembered per drive while the app runs.
    /// </summary>
    public static string? WhyNoHardlinks(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.GetPathRoot(Path.GetFullPath(path)) is not { Length: > 0 } root)
        {
            return null;
        }

        return FormatNotes.GetOrAdd(root, drive =>
        {
            try
            {
                var format = new DriveInfo(drive).DriveFormat;

                return format.Equals("NTFS", StringComparison.OrdinalIgnoreCase) || format.Equals("ReFS", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : $"{drive} is formatted {format}, which can't hold hardlinks (only NTFS and ReFS can)";
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        });
    }

    /// <summary>
    /// Every name this file has on its drive, including
    /// <paramref name="path"/> itself. Empty when the file can't be read.
    /// </summary>
    public static List<string> GetLinkPaths(string path)
    {
        var names = new List<string>();

        if (!IsSupported)
        {
            return names;
        }

        var root = Path.GetPathRoot(Path.GetFullPath(path));

        if (string.IsNullOrEmpty(root))
        {
            return names;
        }

        var buffer = new char[4096];
        var length = (uint)buffer.Length;

        var search = FindFirstFileNameW(ToExtendedPath(path), 0, ref length, buffer);

        if (search == InvalidHandle)
        {
            return names;
        }

        try
        {
            do
            {
                // Windows gives each name from the drive's root, without
                // the drive letter: "\Movies\Film\Film.mkv".
                var end = Array.IndexOf(buffer, '\0');
                var name = new string(buffer, 0, end < 0 ? buffer.Length : end);

                names.Add(Path.Combine(root, name.TrimStart('\\')));

                length = (uint)buffer.Length;
            }
            while (FindNextFileNameW(search, ref length, buffer));
        }
        finally
        {
            FindClose(search);
        }

        return names;
    }

    /// <summary>
    /// Windows' classic path limit is 260 characters; the \\?\ prefix lifts
    /// it. .NET's own file APIs add this automatically, raw kernel32 calls
    /// don't.
    /// </summary>
    private static string ToExtendedPath(string path)
    {
        var fullPath = Path.GetFullPath(path);

        if (fullPath.Length < 248 ||
            fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + fullPath[2..]
            : @"\\?\" + fullPath;
    }

    private const uint FileFlagBackupSemantics = 0x02000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public FILETIME CreationTime;
        public FILETIME LastAccessTime;
        public FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        FileShare shareMode,
        IntPtr securityAttributes,
        FileMode creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle file,
        out ByHandleFileInformation fileInformation);

    private static readonly IntPtr InvalidHandle = new(-1);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileNameW(
        string fileName,
        uint flags,
        ref uint stringLength,
        [Out] char[] linkName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextFileNameW(
        IntPtr findStream,
        ref uint stringLength,
        [Out] char[] linkName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr findFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(
        string fileName,
        string existingFileName,
        IntPtr securityAttributes);
}
