using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.NativeInterop;

/// <summary>
///     Opens a handle whose reads leave a file's NTFS last-access time alone: the handle is opened with the extra
///     <c>FILE_WRITE_ATTRIBUTES</c> right and, before any read or write, <c>SetFileTime</c> is called with a
///     last-access value of -1, which tells NTFS not to update that field for this handle's operations. The marker
///     belongs to the handle, so it is set on the handle that does the I/O. Every failure of either step returns
///     null, and the caller then makes its ordinary open, which reports its own errors in full.
/// </summary>
static partial class LastAccessMarker
{
    const uint FileWriteAttributes = 0x100;
    const long LeaveUnchanged = -1;
    const uint SecurityAnonymousSqos = 0x00100000;
    const int ExtendedPathThreshold = 260;

    /// <summary>
    ///     Returns the handle <paramref name="open" /> makes with <c>FILE_WRITE_ATTRIBUTES</c> added to the access it
    ///     asks for, marked so reads leave last access alone, or null when the open or the marker is refused; a
    ///     refused handle is closed first.
    /// </summary>
    internal static SafeFileHandle? TryOpenMarked<TState>(TState state, Func<TState, uint, SafeFileHandle> open)
    {
        var handle = open(state, FileWriteAttributes);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        if (!Kernel32.Hooks._markLastAccessUnchanged(handle))
        {
            handle.Dispose();
            return null;
        }

        return handle;
    }

    /// <summary>
    ///     Opens <paramref name="path" /> marked, with the share mode, open flags and long-path prefix a
    ///     <see cref="FileStream" /> open of the same path uses, or returns null when the caller must open plainly.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static FileStream? TryOpenByPath(string path, FileAccess access, FileOptions options)
    {
        var fullPath = ExtendedIfLong(Path.GetFullPath(path));
        var desiredAccess = WindowsFileById.ToDesiredAccess(access);
        var flags = (uint)options | SecurityAnonymousSqos;
        var handle = TryOpenMarked((fullPath, desiredAccess, flags), static (call, extraAccess) =>
            Kernel32.Hooks._createFile(call.fullPath, call.desiredAccess | extraAccess, Kernel32.ShareAll, IntPtr.Zero,
                Kernel32.OpenExisting, call.flags, IntPtr.Zero));
        return handle is null ? null : WindowsFileById.AsStream(handle, access, options);
    }

    // The framework prefixes a full path of 260 characters or more so the open is not limited to MAX_PATH.
    static string ExtendedIfLong(string fullPath)
    {
        if (fullPath.Length < ExtendedPathThreshold || fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + fullPath[2..] : @"\\?\" + fullPath;
    }

    internal static bool NativeMark(SafeFileHandle handle)
    {
        var lastAccess = LeaveUnchanged;
        return SetFileTime(handle, IntPtr.Zero, in lastAccess, IntPtr.Zero);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileTime", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileTime(SafeFileHandle file, IntPtr creationTime, in long lastAccessTime,
        IntPtr lastWriteTime);
}
