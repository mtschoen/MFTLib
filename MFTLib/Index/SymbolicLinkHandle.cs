using Microsoft.Win32.SafeHandles;

namespace MFTLib.Index;

/// <summary>
///     Opens a walked file entry whose path is a symbolic link as the link itself. .NET's path open follows a link, so
///     Windows takes <c>CreateFileW</c> with the reparse point flag. Linux and macOS have no readable handle on a link,
///     so the open is refused there rather than followed.
/// </summary>
static class SymbolicLinkHandle
{
    /// <summary>
    ///     Whether <paramref name="path" /> is a symbolic link that is not a directory. <see cref="FileSystemInfo.LinkTarget" />
    ///     reads the reparse tag and answers only for symbolic links and junctions, and a junction is a directory.
    /// </summary>
    internal static bool IsAt(string path)
    {
        var file = new FileInfo(path);
        return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) != 0 && file.LinkTarget is not null;
    }

    /// <summary>Opens the link at <paramref name="path" /> with the access, options and last-access request of <paramref name="mode" />.</summary>
    internal static SafeFileHandle Open(string path, FileEntry.ByIdOpenMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            return DirectoryHandle.OpenReparsePoint(path, mode, extraFlags: 0, "symbolic link");
        }

        _ = WindowsFileById.ToDesiredAccess(mode.Access); // An undefined access is refused as on every other open.
        throw new IOException(
            $"'{path}' is a symbolic link, and this operating system has no readable handle on a link itself.");
    }
}
