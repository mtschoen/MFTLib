using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MFTLib.NativeInterop;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Index;

/// <summary>
///     Opens an NTFS file by its file reference (record number plus sequence number) instead of
///     by path, through <c>OpenFileById</c>. The reference handle needs only a directory already
///     open on the target volume with backup semantics, which needs no elevation - not
///     specifically the volume root, despite the Win32 parameter's <c>hVolumeHint</c> name.
/// </summary>
static class WindowsFileById
{
    const uint GenericRead = 0x80000000;
    const uint GenericWrite = 0x40000000;

    const int ErrorFileNotFound = 2;
    const int ErrorPathNotFound = 3;
    const int ErrorAccessDenied = 5;
    const int ErrorSharingViolation = 32;
    const int ErrorInvalidParameter = 87;

    const int DefaultBufferSize = 4096;

    /// <summary>The <see cref="FileStream" /> buffer size for <paramref name="options" />: 0 when unbuffered, else the default.</summary>
    internal static int BufferSizeFor(FileOptions options) =>
        (options & FileEntry.NoBuffering) != 0 ? 0 : DefaultBufferSize;

    /// <summary>
    ///     Opens one file through the block's shared <see cref="VolumeReference" />. When the file does not open and the
    ///     shared handle no longer answers for the scanned volume, as after a dismount, the open is made once more
    ///     through a newly confirmed handle that replaces it.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static SafeFileHandle Open(ByIdVolume volume, uint recordNumber, ushort sequenceNumber, FileEntry.ByIdOpenMode mode)
    {
        if (volume.ExpectedSerial == 0)
        {
            throw new IOException(
                $"The block of '{volume.AnyPathOnVolume}' records no volume serial, so the volume cannot be confirmed as the one scanned.");
        }

        var fileId = ((long)sequenceNumber << 48) | recordNumber;
        var shared = volume.Reference.Current;
        var reference = shared ?? volume.Reference.Publish(VolumeReference.OpenConfirmed(volume, recordNumber), replaced: null);
        var fileHandle = TryOpen(reference, fileId, mode, out var error);
        if (fileHandle is null && shared is not null && !IsAboutTheFile(error) && !volume.Holds(shared))
        {
            var renewed = volume.Reference.Publish(VolumeReference.OpenConfirmed(volume, recordNumber), shared);
            reference = renewed;
            fileHandle = TryOpen(reference, fileId, mode, out error);
        }

        // By id a symbolic link opens only as itself: the plain open above refuses it as an invalid parameter.
        if (fileHandle is null && error == ErrorInvalidParameter && !mode.IsDirectory)
        {
            fileHandle = TryOpenSymbolicLink(reference, fileId, mode, ref error);
        }

        if (fileHandle is null)
        {
            throw OpenFailure(
                $"Could not open record {recordNumber} (sequence {sequenceNumber}) on '{volume.AnyPathOnVolume}' (Win32 error {error}).",
                error);
        }

        if (!volume.Holds(fileHandle))
        {
            fileHandle.Dispose();
            throw volume.WrongSerial(recordNumber);
        }

        // Under POSIX delete semantics a deleted file keeps its record, and opens by id, until its last handle
        // closes. No path names it any more, so it is gone here too.
        if (HandleBoundFile.IsDeletePending(fileHandle))
        {
            fileHandle.Dispose();
            throw new FileNotFoundException(
                $"Record {recordNumber} (sequence {sequenceNumber}) on '{volume.AnyPathOnVolume}' is deleted and waits for its last handle to close.");
        }

        return fileHandle;
    }

    /// <summary>
    ///     Opens the record as a link and keeps the handle only when its reparse tag says symbolic link. Any other
    ///     record keeps the plain open's <paramref name="error" />; a symbolic link that is refused reports its own.
    /// </summary>
    static SafeFileHandle? TryOpenSymbolicLink(SafeFileHandle reference, long fileId, FileEntry.ByIdOpenMode mode,
        ref int error)
    {
        var handle = TryOpen(reference, fileId, mode with { IsReparsePointOpen = true }, out var linkError);
        if (handle is null)
        {
            error = linkError;
            return null;
        }

        if (HandleBoundFile.IsSymbolicLink(handle))
        {
            return handle;
        }

        handle.Dispose();
        return null;
    }

    /// <summary>
    ///     Opens the file, marked when asked and allowed, or returns null with the plain open's Win32 error. The plain
    ///     open comes first: a file that may not be read is refused at once there, while asking for the marker's
    ///     attribute-write right makes even a refusal many times slower.
    /// </summary>
    static SafeFileHandle? TryOpen(SafeFileHandle reference, long fileId, FileEntry.ByIdOpenMode mode, out int error)
    {
        var desiredAccess = ToDesiredAccess(mode.Access);
        // A directory needs backup semantics, and a junction or directory link opens as itself: the record is the link.
        var flags = (uint)mode.Options |
                    (mode.IsDirectory ? Kernel32.FileFlagBackupSemantics | Kernel32.FileFlagOpenReparsePoint : 0) |
                    (mode.IsReparsePointOpen ? Kernel32.FileFlagOpenReparsePoint : 0);
        var plain = Kernel32.Hooks._openFileById(reference, fileId, desiredAccess, flags);
        error = 0;
        if (plain.IsInvalid)
        {
            // Read before the handle is released, because disposing it can overwrite the last error.
            error = Marshal.GetLastPInvokeError();
            plain.Dispose();
            return null;
        }

        if (!mode.PreserveLastAccess)
        {
            return plain;
        }

        var marked = LastAccessMarker.TryOpenMarked((reference, fileId, desiredAccess, flags),
            static (call, extraAccess) =>
                Kernel32.Hooks._openFileById(call.reference, call.fileId, call.desiredAccess | extraAccess, call.flags));
        if (marked is null)
        {
            return plain;
        }

        // Closed without a read, so it leaves last access alone too.
        plain.Dispose();
        return marked;
    }

    /// <summary>
    ///     Whether <paramref name="error" /> is one a mounted volume gives for the file itself: deleted, a stale file
    ///     reference, no access, or in use. These need no check of the reference handle.
    /// </summary>
    static bool IsAboutTheFile(int error) =>
        error is ErrorFileNotFound or ErrorAccessDenied or ErrorSharingViolation or ErrorInvalidParameter;

    /// <summary>
    ///     The exception for a refused open by id, in the types an open by path throws for the same failure.
    ///     <c>OpenFileById</c> reports a file reference that no longer names a file as <c>ERROR_INVALID_PARAMETER</c>.
    ///     The open's other arguments cannot cause that error: <see cref="ToDesiredAccess" /> rejects an undefined access
    ///     before the call, the descriptor and share mode are fixed, and <c>FileEntry</c>'s opener refuses an undefined
    ///     option bit.
    /// </summary>
    internal static Exception OpenFailure(string message, int error) => error switch
    {
        ErrorAccessDenied => new UnauthorizedAccessException(message),
        ErrorFileNotFound or ErrorPathNotFound or ErrorInvalidParameter => new FileNotFoundException(message),
        _ => new IOException(message, HResultOf(error))
    };

    /// <summary>The <c>HRESULT_FROM_WIN32</c> form of a Win32 error, as <see cref="Marshal.GetHRForLastWin32Error" /> gives it.</summary>
    static int HResultOf(int error) => error <= 0 ? error : unchecked((int)0x80070000) | (error & 0xFFFF);

    /// <summary>
    ///     The stream over an opened <paramref name="handle" />, buffered and overlapped as <paramref name="options" />
    ///     ask. It takes ownership: the handle is closed with the stream, or here when no stream can be made.
    /// </summary>
    internal static FileStream AsStream(SafeFileHandle handle, FileAccess access, FileOptions options)
    {
        try
        {
            return new FileStream(handle, access, BufferSizeFor(options), (options & FileOptions.Asynchronous) != 0);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static uint ToDesiredAccess(FileAccess access)
    {
        return access switch
        {
            FileAccess.Read => GenericRead,
            FileAccess.Write => GenericWrite,
            FileAccess.ReadWrite => GenericRead | GenericWrite,
            _ => throw new ArgumentOutOfRangeException(nameof(access), access, "Unrecognized FileAccess value.")
        };
    }
}
