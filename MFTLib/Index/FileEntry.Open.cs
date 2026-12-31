using System.Runtime.CompilerServices;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Index;

public readonly partial record struct FileEntry
{
    internal static readonly OpenDependencies Dependencies = new();

    /// <summary>Process-global test dependencies for opening MFT entries by file id.</summary>
    internal sealed class OpenDependencies
    {
        internal Func<ByIdVolume, uint, ushort, ByIdOpenMode, SafeFileHandle> _openById = DefaultOpenById;

        internal void ResetToDefaults() => _openById = DefaultOpenById;
    }

    /// <summary>
    ///     <c>FILE_FLAG_NO_BUFFERING</c>, as a <see cref="FileOptions" /> value for <see cref="Open" /> and
    ///     <see cref="OpenStream" />. With it the handle bypasses the operating system's file cache and a returned stream
    ///     does no buffering of its own, so every read must use a sector-aligned buffer address, length and file offset;
    ///     a read that does not fails.
    /// </summary>
    public const FileOptions NoBuffering = (FileOptions)0x20000000;

    // FileStream validates the same set; OpenFileById ignores an unknown bit, so the opener checks it for both routes.
    const FileOptions DefinedOptions = FileOptions.WriteThrough | FileOptions.Asynchronous | FileOptions.RandomAccess |
                                       FileOptions.DeleteOnClose | FileOptions.SequentialScan | FileOptions.Encrypted |
                                       NoBuffering;

    /// <summary>
    ///     Opens a handle on the underlying file or directory; the caller disposes it. Walk entries open by path, and
    ///     the handle is on what the path names now. For MFT entries, the route is the NTFS file id opened against a
    ///     handle on the target volume, which needs no elevation, with the sequence number this handle was minted with,
    ///     so it can only ever open the file or directory it names. The opened handle's full 64-bit volume serial must
    ///     equal the serial the root block records. A different or unreadable serial is refused; a clone that retains
    ///     the serial and file reference is outside this check.
    /// </summary>
    /// <param name="access">
    ///     The access the handle has. A directory opens with any access on Windows. On Linux and macOS a directory
    ///     opens with <see cref="FileAccess.Read" /> only, since the operating system has no writable directory handle.
    /// </param>
    /// <param name="options">
    ///     Applied to the handle by id or by path alike. <see cref="NoBuffering" /> requests unbuffered reads; the caller
    ///     then owns sector alignment of buffer address, length and file offset. <see cref="FileOptions.Asynchronous" />
    ///     opens the handle overlapped. Other <see cref="FileOptions" /> values, such as
    ///     <see cref="FileOptions.SequentialScan" />, pass through to the handle unchanged. A bit that is neither a
    ///     <see cref="FileOptions" /> value nor <see cref="NoBuffering" /> is refused. On a directory on Linux and macOS
    ///     the options have no effect, except <see cref="FileOptions.DeleteOnClose" />, which is refused. On Windows
    ///     <see cref="FileOptions.DeleteOnClose" /> removes an empty directory when the handle closes, and the operating
    ///     system keeps a directory that is not empty without reporting it.
    /// </param>
    /// <param name="preserveLastAccess">
    ///     When true on Windows, the handle asks NTFS to leave the last-access time alone for everything it does,
    ///     so reading through it does not move that time even while Windows last-access updates are on. The request is
    ///     made by opening with <c>FILE_WRITE_ATTRIBUTES</c> added and calling <c>SetFileTime</c> with a last-access
    ///     value of -1 before the handle is returned, by id and by path alike. A file that refuses the extra right (some
    ///     system files owned by TrustedInstaller do), or a refused marker call, is opened plainly instead, never
    ///     skipped and never reported, so that file's last access can still move. Off Windows the argument has no
    ///     effect. With <see cref="FileAccess.Write" /> or <see cref="FileAccess.ReadWrite" /> the marker covers last
    ///     access only; writing still changes the file's last-write time.
    /// </param>
    /// <remarks>
    ///     A symbolic link to a file opens as the link itself on Windows, by id and by path, so its handle has no
    ///     bytes. A consumer that wants the target resolves it with <see cref="File.ResolveLinkTarget" /> on the entry's
    ///     <see cref="Path" /> and opens the result itself. Linux and macOS have no readable
    ///     handle on a link, so there the open of a walked file link throws <see cref="IOException" /> and never
    ///     follows it. A directory that is a junction or symbolic link opens as the link itself on Windows, and on
    ///     Linux and macOS the open follows it to its target. Other reparse points, such as cloud placeholders, open
    ///     as the operating system opens them. A failed open throws the same type for an MFT entry
    ///     and for a walked entry: <see cref="UnauthorizedAccessException" /> when access is denied,
    ///     <see cref="FileNotFoundException" /> when the file or a directory above it is gone, and
    ///     <see cref="IOException" /> for every other operating system failure.
    ///     <see cref="UnauthorizedAccessException" /> is not an <see cref="IOException" />, so a caller that handles both
    ///     catches both.
    /// </remarks>
    /// <exception cref="FileNotFoundException">The file or directory no longer exists: an MFT entry's file reference no longer names one, or names one that is deleted and waiting for its last handle to close, or a walked entry's path names nothing or a directory on it no longer exists. Also thrown, with nothing opened, when a newer file has reused this entry's row slot; that refusal message includes this entry's <see cref="ToString" /> text.</exception>
    /// <exception cref="UnauthorizedAccessException">Access is denied: the permissions refuse the requested access, the file is read-only and write access was asked, or it is pending deletion.</exception>
    /// <exception cref="IOException">
    ///     On Linux and macOS, the entry's path is a symbolic link to a file. Also any other failure to open, with the Win32 error in <see cref="Exception.HResult" />, such as 0x80070020
    ///     for a file another handle does not share. For an MFT entry also: the directory the volume handle is opened on
    ///     does not open, the volume serial differs from the serial the block records, the serial cannot be read, or the
    ///     block records none; nothing is returned.
    /// </exception>
    /// <exception cref="ArgumentException">On Linux and macOS, a directory was asked for with write access or with <see cref="FileOptions.DeleteOnClose" />.</exception>
    /// <exception cref="InvalidDataException">
    ///     A walk entry's <see cref="Path" /> cannot be built because the block is corrupt.
    ///     <see cref="FileIndex.RescanAsync" /> rebuilds the block.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The owning index has released this handle's root block. The message includes this entry's <see cref="ToString" /> text.</exception>
    /// <exception cref="PlatformNotSupportedException">The entry is an MFT entry and the host is not Windows.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="access" /> is not a defined <see cref="FileAccess" /> value, or <paramref name="options" /> has a bit that is neither a <see cref="FileOptions" /> value nor <see cref="NoBuffering" />.</exception>
    /// <exception cref="InvalidOperationException">The entry is default, belongs to an MFT dump, or its MFT volume has no configured root directory. The refusal message includes this entry's <see cref="ToString" /> text.</exception>
    public SafeFileHandle Open(FileAccess access, FileOptions options = FileOptions.None, bool preserveLastAccess = false) =>
        OpenEntry(access, options, preserveLastAccess, filesOnly: false);

    /// <summary>
    ///     Opens the underlying file as a <see cref="FileStream" /> over the handle <see cref="Open" /> would return; a
    ///     directory is refused. A symbolic link to a file gives the link's own stream, of length 0, on Windows, and is
    ///     refused with <see cref="IOException" /> on Linux and macOS. The parameters, the two routes and the exceptions are those of <see cref="Open" />.
    ///     With <see cref="NoBuffering" /> the stream has buffer size 0, and with <see cref="FileOptions.Asynchronous" />
    ///     it is asynchronous. Disposing the stream closes the handle.
    /// </summary>
    /// <param name="access">The access the returned stream has.</param>
    /// <param name="options">As for <see cref="Open" />.</param>
    /// <param name="preserveLastAccess">As for <see cref="Open" />.</param>
    /// <exception cref="EntryIsDirectoryException">The entry is a directory, or it is a walked entry whose path names a directory now. The message includes this entry's <see cref="ToString" /> text.</exception>
    public FileStream OpenStream(FileAccess access, FileOptions options = FileOptions.None, bool preserveLastAccess = false) =>
        WindowsFileById.AsStream(OpenEntry(access, options, preserveLastAccess, filesOnly: true), access, options);

    /// <summary>The one opener behind <see cref="Open" /> and <see cref="OpenStream" />.</summary>
    SafeFileHandle OpenEntry(FileAccess access, FileOptions options, bool preserveLastAccess, bool filesOnly)
    {
        var rootBlock = RootBlock;
        var (isCurrent, recordNumber, sequenceNumber) = ReadFileReference();
        if (!isCurrent)
        {
            throw new FileNotFoundException($"{this}: The entry has been deleted.");
        }

        if (!rootBlock.Kind.CanOpen)
        {
            throw new InvalidOperationException($"{this}: Files in an MFT dump cannot be opened through the index.");
        }

        var isDirectory = IsDirectory;
        if (filesOnly && isDirectory)
        {
            throw new EntryIsDirectoryException($"{this}: The entry is a directory, which has no file to stream.");
        }

        if ((options & ~DefinedOptions) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options, "Unrecognized FileOptions value.");
        }

        var mode = new ByIdOpenMode(access, options, preserveLastAccess, isDirectory);

        if (rootBlock.ProducerKind == ProducerKind.Walk)
        {
            return OpenByPath(PlatformFinalPath.ToHostPath(Path), mode, filesOnly);
        }

        if (rootBlock.RootDirectoryPath is not { } anyPathOnVolume)
        {
            throw new InvalidOperationException(
                $"{this}: Root block {rootBlock.Root} has no configured root directory to open by file id.");
        }

        try
        {
            return OpenHoldingTheMapping(rootBlock.Mapped, anyPathOnVolume, recordNumber, sequenceNumber, mode);
        }
        catch (ObjectDisposedException) when (rootBlock.IsReleased)
        {
            // The release closed the shared volume handle after this call's own check; report it as that check does.
            throw ReleasedRootBlock();
        }
    }

    /// <summary>
    ///     A walk entry's open by path, refused in the types the by-id route uses for the same failure. A path that
    ///     names a directory gives a directory handle, unless <paramref name="filesOnly" />.
    /// </summary>
    SafeFileHandle OpenByPath(string hostPath, ByIdOpenMode mode, bool filesOnly)
    {
        try
        {
            if (!filesOnly && Directory.Exists(hostPath))
            {
                return DirectoryHandle.Open(hostPath, mode);
            }

            if (SymbolicLinkHandle.IsAt(hostPath))
            {
                return SymbolicLinkHandle.Open(hostPath, mode);
            }

            if (mode.PreserveLastAccess && OperatingSystem.IsWindows() &&
                LastAccessMarker.TryOpenByPath(hostPath, mode.Access, mode.Options) is { } marked)
            {
                return marked;
            }

            return File.OpenHandle(hostPath, FileMode.Open, mode.Access, FileShare.ReadWrite | FileShare.Delete,
                mode.Options);
        }
        catch (DirectoryNotFoundException exception)
        {
            throw new FileNotFoundException($"{this}: A directory on '{hostPath}' no longer exists.", exception);
        }
        catch (UnauthorizedAccessException exception) when (filesOnly && Directory.Exists(hostPath))
        {
            // The scan recorded a file here; .NET reports the directory that replaced it as denied access.
            throw new EntryIsDirectoryException($"{this}: The path is now a directory, so there is no file to stream.",
                exception);
        }
    }

    /// <summary>
    ///     Opens by id with the volume handle of the lineage's current mapping, held to the end of the open because its
    ///     release closes that handle. Inlined, so a caller compiled optimized ends the mapping's life where this does.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static SafeFileHandle OpenHoldingTheMapping(MappedBlock lineage, string anyPathOnVolume, uint recordNumber,
        ushort sequenceNumber, ByIdOpenMode mode)
    {
        var mapping = lineage.Current;
        var volume = new ByIdVolume(mapping.Block.VolumeReference, anyPathOnVolume, mapping.Block.Header.VolumeSerial);
        var handle = Dependencies._openById(volume, recordNumber, sequenceNumber, mode);
        GC.KeepAlive(mapping);
        return handle;
    }

    static SafeFileHandle DefaultOpenById(ByIdVolume volume, uint recordNumber, ushort sequenceNumber, ByIdOpenMode mode) =>
        OpenById(OperatingSystem.IsWindows(), volume, recordNumber, sequenceNumber, mode);

    /// <summary>
    ///     The route behind <see cref="DefaultOpenById" />, given whether the host is Windows, so the
    ///     refusal off Windows is tested on every platform.
    /// </summary>
    internal static SafeFileHandle OpenById(bool isWindows, ByIdVolume volume, uint recordNumber,
        ushort sequenceNumber, ByIdOpenMode mode)
    {
        if (!isWindows || !OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "Opening an MFT entry by file id is only supported on Windows.");
        }

        return WindowsFileById.Open(volume, recordNumber, sequenceNumber, mode);
    }

    /// <summary>
    ///     The access and file options an open applies to the handle. A by-id open also needs to know that the record
    ///     is a directory.
    /// </summary>
    internal readonly record struct ByIdOpenMode(
        FileAccess Access, FileOptions Options = FileOptions.None, bool PreserveLastAccess = false,
        bool IsDirectory = false, bool IsReparsePointOpen = false)
    {
        public static implicit operator ByIdOpenMode(FileAccess access) => new(access);
    }
}
