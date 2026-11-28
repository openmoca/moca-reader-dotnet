using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenMoca.Reader.Sources;

/// <summary>
/// Whether an open handle and a path name the same regular file, with the path never followed (contract §3: symbolic
/// links are listed, never followed). The directory source opens a file and then asks this, so a link swapped in
/// between its last check and the open is refused rather than read.
/// </summary>
internal static class FileIdentity
{
    /// <summary>
    /// True when <paramref name="path"/>, not followed, is a regular file and is the file <paramref name="handle"/> has
    /// open. Where the platform gives no way to tell (no runtime shim), true only when the path is still not a link.
    /// </summary>
    public static bool IsSameRegularFile(string path, SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            return Windows.IsSameRegularFile(path, handle);
        }

        return UnixFileType.IsSameRegularFile(path, handle) ?? new FileInfo(path).LinkTarget is null;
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

        public static bool IsSameRegularFile(string path, SafeFileHandle opened)
        {
            // The path itself, opened for its attributes only and without following a link or junction.
            using var named = CreateFileW(path, FileReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, FlagOpenReparsePoint | FlagBackupSemantics, IntPtr.Zero);
            if (named.IsInvalid
                || !GetFileInformationByHandle(named, out var a)
                || !GetFileInformationByHandle(opened, out var b))
            {
                return false;
            }

            return (a.FileAttributes & (AttributeReparsePoint | AttributeDirectory)) == 0
                && (b.FileAttributes & (AttributeReparsePoint | AttributeDirectory)) == 0
                && a.VolumeSerialNumber == b.VolumeSerialNumber
                && a.FileIndexHigh == b.FileIndexHigh
                && a.FileIndexLow == b.FileIndexLow;
        }
    }
}
