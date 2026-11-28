using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace OpenMoca.Reader.Sources;

/// <summary>
/// Whether a path names something other than a regular file, directory or symbolic link: a named pipe, a device or a
/// socket (contract §3: only regular files are read). .NET reports these as ordinary files, and opening a named pipe
/// blocks until something writes to it, so the type is checked first, with <c>lstat</c>. This uses the .NET runtime's
/// own native shim; where it is not available (Windows, or a host that does not ship it), the answer is "unknown" and
/// the directory source falls back to never opening an entry that reports no bytes.
/// </summary>
internal static partial class UnixFileType
{
    private const int TypeMask = 0xF000;
    private const int Regular = 0x8000;
    private const int Directory = 0x4000;
    private const int Link = 0xA000;

    // The shim's struct is the runtime's own, not a public API: it is trusted only after it reads a known directory and a
    // known regular file correctly, so a layout this code does not expect can never make a regular file look special.
    private static bool _unavailable = OperatingSystem.IsWindows() || !SelfTest();

    private static bool SelfTest()
    {
        try
        {
            var file = typeof(object).Assembly.Location;
            return file.Length > 0 && TypeOf(AppContext.BaseDirectory) == Directory && TypeOf(file) == Regular;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException or BadImageFormatException)
        {
            return false;
        }
    }

    private static int? TypeOf(string path)
    {
        var status = new byte[512];
        return LStat(path.TrimEnd('/'), status) == 0 ? BitConverter.ToInt32(status, 4) & TypeMask : null;
    }

    // The runtime's FileStatus: Flags (int32), then Mode (int32). The buffer is larger than the struct.
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_LStat")]
    private static extern int LStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] status);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_FStat")]
    private static extern int FStat(SafeFileHandle fd, [Out] byte[] status);

    // FileStatus's access time (seconds and nanoseconds, after Flags, Mode, Uid, Gid and Size) is left out of the
    // comparison: another reader can change it between the two calls. Every other field, the device and inode
    // included, must be equal.
    private const int AccessTimeStart = 24;
    private const int AccessTimeEnd = 40;

    private static bool? _sameFileUnavailable;

    private static bool SameStatus(byte[] a, byte[] b) =>
        a.AsSpan(0, AccessTimeStart).SequenceEqual(b.AsSpan(0, AccessTimeStart))
        && a.AsSpan(AccessTimeEnd).SequenceEqual(b.AsSpan(AccessTimeEnd));

    private static bool? Compare(string path, SafeFileHandle handle)
    {
        var named = new byte[512];
        var opened = new byte[512];
        if (LStat(path, named) != 0 || FStat(handle, opened) != 0)
        {
            return false;
        }

        return (BitConverter.ToInt32(named, 4) & TypeMask) == Regular && SameStatus(named, opened);
    }

    /// <summary>
    /// Whether the path, not followed, is a regular file and is the file the handle has open (<c>lstat</c> against
    /// <c>fstat</c>); null when that cannot be told here. The comparison is trusted only after it says yes for a known
    /// file opened by this process.
    /// </summary>
    public static bool? IsSameRegularFile(string path, SafeFileHandle handle)
    {
        if (_unavailable)
        {
            return null;
        }

        try
        {
            if (_sameFileUnavailable is null)
            {
                var known = typeof(object).Assembly.Location;
                using var probe = File.OpenHandle(known, FileMode.Open, FileAccess.Read, FileShare.Read);
                _sameFileUnavailable = Compare(known, probe) != true;
            }

            return _sameFileUnavailable == true ? null : Compare(path, handle);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException or IOException or UnauthorizedAccessException)
        {
            _sameFileUnavailable = true;
            return null;
        }
    }

    /// <summary>True when the path is known to be a pipe, device or socket; false when it is not, or cannot be told.</summary>
    public static bool IsSpecial(string path)
    {
        if (_unavailable)
        {
            return false;
        }

        try
        {
            return TypeOf(path) is { } type && type is not (Regular or Directory or Link);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
            _unavailable = true;
            return false;
        }
    }
}
