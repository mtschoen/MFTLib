using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MFTLib.NativeInterop;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Index;

/// <summary>
///     Opens a handle on a directory by path. .NET's own path open refuses a directory on every operating system, so
///     Windows takes <c>CreateFileW</c> with backup semantics and Linux and macOS take <c>open(2)</c>.
/// </summary>
static class DirectoryHandle
{
    const int ErrorPermissionDenied = 13; // EACCES
    const int ErrorOperationNotPermitted = 1; // EPERM
    const int ErrorNoEntry = 2; // ENOENT
    const int ErrorNotADirectory = 20; // ENOTDIR

    /// <summary>
    ///     Opens <paramref name="path" />, a directory, with the access, options and last-access request of
    ///     <paramref name="mode" />. Failures throw the types a by-id open throws.
    /// </summary>
    internal static SafeFileHandle Open(string path, FileEntry.ByIdOpenMode mode) =>
        OperatingSystem.IsWindows() ? OpenOnWindows(path, mode) : OpenOnPosix(path, mode.Access, mode.Options);

    [SupportedOSPlatform("windows")]
    static SafeFileHandle OpenOnWindows(string path, FileEntry.ByIdOpenMode mode) =>
        // A junction or directory link opens as itself, as its record does by id.
        OpenReparsePoint(path, mode, Kernel32.FileFlagBackupSemantics, "directory");

    /// <summary>
    ///     Opens what <paramref name="path" /> names without following it when it is a reparse point, with
    ///     <paramref name="extraFlags" /> added. A refusal names the thing as <paramref name="what" />.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static SafeFileHandle OpenReparsePoint(string path, FileEntry.ByIdOpenMode mode, uint extraFlags, string what)
    {
        var fullPath = LastAccessMarker.ExtendedIfLong(Path.GetFullPath(path));
        var desiredAccess = WindowsFileById.ToDesiredAccess(mode.Access);
        var flags = (uint)mode.Options | LastAccessMarker.SecurityAnonymousSqos | Kernel32.FileFlagOpenReparsePoint |
                    extraFlags;
        var call = (fullPath, desiredAccess, flags);
        if (mode.PreserveLastAccess && LastAccessMarker.TryOpenMarked(call, CreateExisting) is { } marked)
        {
            return marked;
        }

        var handle = CreateExisting(call, extraAccess: 0);
        if (!handle.IsInvalid)
        {
            return handle;
        }

        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw WindowsFileById.OpenFailure($"Could not open the {what} '{path}' (Win32 error {error}).", error);
    }

    static SafeFileHandle CreateExisting((string FullPath, uint DesiredAccess, uint Flags) call, uint extraAccess) =>
        Kernel32.Hooks._createFile(call.FullPath, call.DesiredAccess | extraAccess, Kernel32.ShareAll, IntPtr.Zero,
            Kernel32.OpenExisting, call.Flags, IntPtr.Zero);

    static SafeFileHandle OpenOnPosix(string path, FileAccess access, FileOptions options)
    {
        if (access is not (FileAccess.Read or FileAccess.Write or FileAccess.ReadWrite))
        {
            throw new ArgumentOutOfRangeException(nameof(access), access, "Unrecognized FileAccess value.");
        }

        if (access != FileAccess.Read)
        {
            throw new ArgumentException(
                $"'{path}' is a directory, and this operating system opens a directory for reading only.", nameof(access));
        }

        var platform = BlockFile.ClassifyPlatform(OperatingSystem.IsLinux(), OperatingSystem.IsMacOS());
        // open(2) has no delete-on-close flag, so the option would be silently lost.
        var flags = (options & FileOptions.DeleteOnClose) == 0
            ? Libc.SelectCloseOnExecFlag(platform)
            : throw new ArgumentException(
                $"'{path}' is a directory, and this operating system cannot delete a directory when its handle closes.",
                nameof(options));
        var descriptor = Libc.OpenDescriptor(path, flags);
        if (descriptor >= 0)
        {
            return new SafeFileHandle(descriptor, ownsHandle: true);
        }

        var error = Marshal.GetLastPInvokeError();
        var message = $"Could not open the directory '{path}' (errno {error}).";
        throw error switch
        {
            ErrorPermissionDenied or ErrorOperationNotPermitted => new UnauthorizedAccessException(message),
            ErrorNoEntry or ErrorNotADirectory => new FileNotFoundException(message),
            _ => new IOException(message, error)
        };
    }
}
