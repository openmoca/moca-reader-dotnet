using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenMoca.Reader.Sources;

/// <summary>A regular file's identity on this machine: its device (or volume) and inode (or file index).</summary>
internal readonly record struct FileId(long Device, long Inode);

/// <summary>
/// Which file a path or an open handle names, with the path never followed (contract §3: symbolic links are listed,
/// never followed). The directory source records each file's identity when it lists the package, and a read must open
/// that same file: a link swapped in after listing, at the last step of the path or at any folder on it, leads to
/// another file, and is refused.
/// </summary>
internal static class FileIdentity
{
    /// <summary>The identity of the regular file at the path, not followed; null when it is not one, or cannot be told.</summary>
    public static FileId? OfPath(string path) =>
        OperatingSystem.IsWindows() ? Windows.OfPath(path) : UnixFileType.OfPath(path);

    /// <summary>The identity of the regular file a handle has open; null when it is not one, or cannot be told.</summary>
    public static FileId? OfHandle(SafeFileHandle handle) =>
        OperatingSystem.IsWindows() ? Windows.OfHandle(handle) : UnixFileType.OfHandle(handle);

    /// <summary>Whether identities can be told on this platform.</summary>
    public static bool Available => OperatingSystem.IsWindows() || UnixFileType.HasIdentity;

    /// <summary>
    /// True when the handle is the regular file listed as <paramref name="listed"/> (or, with nothing listed, the
    /// regular file at <paramref name="path"/>, not followed). Where identities cannot be told, true only when the path
    /// is still not a link after the open.
    /// </summary>
    public static bool IsListedFile(string path, SafeFileHandle handle, FileId? listed)
    {
        if (!Available)
        {
            return new FileInfo(path).LinkTarget is null;
        }

        var opened = OfHandle(handle);
        var expected = listed ?? OfPath(path);
        return opened is not null && expected is not null && opened == expected;
    }

    private static class Windows
    {
        private const uint FileReadAttributes = 0x80;
        private const uint ShareAll = 0x7;
        private const uint OpenExisting = 3;
        private const uint FlagOpenReparsePoint = 0x00200000;
        private const uint FlagBackupSemantics = 0x02000000;
        private const uint AttributeDirectory = 0x10;
        private const uint AttributeReparsePoint = 0x400;

        // BY_HANDLE_FILE_INFORMATION: each FILETIME is two 32-bit halves, so nothing is aligned past 4 bytes.
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct ByHandleFileInformation
        {
            public uint FileAttributes;
            public long CreationTime;
            public long LastAccessTime;
            public long LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        public static FileId? OfHandle(SafeFileHandle handle)
        {
            if (!GetFileInformationByHandle(handle, out var info) || (info.FileAttributes & (AttributeReparsePoint | AttributeDirectory)) != 0)
            {
                return null;
            }

            return new FileId(info.VolumeSerialNumber, ((long)info.FileIndexHigh << 32) | info.FileIndexLow);
        }

        public static FileId? OfPath(string path)
        {
            // The path itself, opened for its attributes only and without following a link or junction.
            using var named = CreateFileW(path, FileReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, FlagOpenReparsePoint | FlagBackupSemantics, IntPtr.Zero);
            return named.IsInvalid ? null : OfHandle(named);
        }
    }
}
