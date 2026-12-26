using System.Runtime.CompilerServices;

namespace MFTLib.Index;

public readonly partial record struct FileEntry
{
    internal static readonly OpenDependencies Dependencies = new();

    /// <summary>Process-global test dependencies for opening MFT entries by file id.</summary>
    internal sealed class OpenDependencies
    {
        internal Func<ByIdVolume, uint, ushort, ByIdOpenMode, FileStream> _openById = DefaultOpenById;

        internal void ResetToDefaults() => _openById = DefaultOpenById;
    }

    /// <summary>
    ///     Opens the underlying file. Enumeration entries open by path. For MFT entries,
    ///     the route is the NTFS file id opened against a handle on the target volume,
    ///     which needs no elevation, with the sequence number this handle was minted with, so it can
    ///     only ever open the file it names. The opened handle's full 64-bit volume serial must equal the
    ///     serial the root block records. A different or unreadable serial is refused; a clone that retains
    ///     the serial and file reference is outside this check.
    /// </summary>
    /// <remarks>
    ///     A failed open throws the same type for an MFT entry and for a walked entry: <see cref="UnauthorizedAccessException" />
    ///     when access is denied, <see cref="FileNotFoundException" /> when the file is gone, and <see cref="IOException" />
    ///     for every other operating system failure. <see cref="UnauthorizedAccessException" /> is not an
    ///     <see cref="IOException" />, so a caller that handles both catches both.
    /// </remarks>
    /// <exception cref="FileNotFoundException">The file no longer exists: an MFT entry's file reference no longer names a file, or a walked entry's path has no file. Also thrown, with nothing opened, when a newer file has reused this entry's row slot; that refusal message includes this entry's <see cref="ToString" /> text.</exception>
    /// <exception cref="DirectoryNotFoundException">The entry is a walked entry and a directory on its path no longer exists. An MFT entry reports <see cref="FileNotFoundException" /> instead.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the file is denied: its permissions refuse the requested access, it is read-only and write access was asked, or it is pending deletion.</exception>
    /// <exception cref="IOException">
    ///     Any other failure to open the file, with the Win32 error in <see cref="Exception.HResult" />, such as 0x80070020
    ///     for a file another handle does not share. For an MFT entry also: the directory the volume handle is opened on
    ///     does not open, the volume serial differs from the serial the block records, the serial cannot be read, or the
    ///     block records none; nothing is returned.
    /// </exception>
    /// <exception cref="InvalidDataException">
    ///     An enumeration entry's <see cref="Path" /> cannot be built because the block is corrupt.
    ///     <see cref="FileIndex.RescanAsync" /> rebuilds the block.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The owning index has released this handle's root block. The message includes this entry's <see cref="ToString" /> text.</exception>
    /// <exception cref="PlatformNotSupportedException">The entry is an MFT entry and the host is not Windows.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="access" /> is not a defined <see cref="FileAccess" /> value, or the entry is a walked entry and <see cref="FileStream" /> rejects the options.</exception>
    /// <exception cref="InvalidOperationException">The entry is default, belongs to an MFT dump, or its MFT volume has no configured root directory. The refusal message includes this entry's <see cref="ToString" /> text.</exception>
    public FileStream Open(FileAccess access) => Open(access, FileOptions.None);

    /// <summary>
    ///     <c>FILE_FLAG_NO_BUFFERING</c>, as a <see cref="FileOptions" /> value for <see cref="Open(FileAccess, FileOptions)" />.
    ///     With it the returned stream does no buffering of its own and the operating system bypasses its file cache,
    ///     so every read must use a sector-aligned buffer address, length and file offset; a read that does not fails.
    /// </summary>
    public const FileOptions NoBuffering = (FileOptions)0x20000000;

    /// <summary>
    ///     Opens the underlying file like <see cref="Open(FileAccess)" />, with <paramref name="options" /> applied to the
    ///     handle by id or by path alike. <see cref="NoBuffering" /> requests unbuffered reads and opens the stream with
    ///     buffer size 0; the caller then owns sector alignment of buffer address, length and file offset.
    ///     <see cref="FileOptions.Asynchronous" /> opens the handle overlapped and returns an asynchronous stream.
    ///     Other values, such as <see cref="FileOptions.SequentialScan" />, pass through to the handle unchanged.
    ///     Every exception <see cref="Open(FileAccess)" /> documents applies here too.
    /// </summary>
    public FileStream Open(FileAccess access, FileOptions options) => Open(access, options, preserveLastAccess: false);

    /// <summary>
    ///     Opens the underlying file like <see cref="Open(FileAccess, FileOptions)" />. With
    ///     <paramref name="preserveLastAccess" /> true on Windows, the handle asks NTFS to leave the file's last-access
    ///     time alone for everything it does, so reading through it does not move that time even while Windows
    ///     last-access updates are on. The request is made by opening with <c>FILE_WRITE_ATTRIBUTES</c> added and
    ///     calling <c>SetFileTime</c> with a last-access value of -1 before the stream is returned, by id and by path alike.
    ///     A file that refuses the extra right (some system files owned by TrustedInstaller do), or a refused
    ///     marker call, is opened plainly instead, never skipped and never reported, so that file's last access can
    ///     still move. Off Windows the argument has no effect. With <see cref="FileAccess.Write" /> or
    ///     <see cref="FileAccess.ReadWrite" /> the marker covers last access only; writing still changes the file's
    ///     last-write time. Every exception <see cref="Open(FileAccess)" /> documents applies here too.
    /// </summary>
    public FileStream Open(FileAccess access, FileOptions options, bool preserveLastAccess)
    {
        var rootBlock = RootBlock;
        if (IsSuperseded)
        {
            throw new FileNotFoundException($"{this}: The entry has been deleted.");
        }

        if (!rootBlock.Kind.CanOpen)
        {
            throw new InvalidOperationException($"{this}: Files in an MFT dump cannot be opened through the index.");
        }

        if (rootBlock.ProducerKind == ProducerKind.Enumeration)
        {
            var hostPath = PlatformFinalPath.ToHostPath(Path);
            if (preserveLastAccess && OperatingSystem.IsWindows() &&
                LastAccessMarker.TryOpenByPath(hostPath, access, options) is { } marked)
            {
                return marked;
            }

            return new FileStream(hostPath, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = access,
                Share = FileShare.ReadWrite | FileShare.Delete,
                Options = options,
                BufferSize = WindowsFileById.BufferSizeFor(options),
            });
        }

        if (rootBlock.RootDirectoryPath is not { } anyPathOnVolume)
        {
            throw new InvalidOperationException(
                $"{this}: Root block {rootBlock.Root} has no configured root directory to open by file id.");
        }

        try
        {
            return OpenHoldingTheMapping(rootBlock.Mapped, anyPathOnVolume, new ByIdOpenMode(access, options, preserveLastAccess));
        }
        catch (ObjectDisposedException) when (rootBlock.IsReleased)
        {
            // The release closed the shared volume handle after this call's own check; report it as that check does.
            throw ReleasedRootBlock();
        }
    }

    /// <summary>
    ///     Opens by id with the volume handle of the lineage's current mapping, held to the end of the open because its
    ///     release closes that handle. Inlined, so a caller compiled optimized ends the mapping's life where this does.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal FileStream OpenHoldingTheMapping(MappedBlock lineage, string anyPathOnVolume, ByIdOpenMode mode)
    {
        var mapping = lineage.Current;
        var volume = new ByIdVolume(mapping.Block.VolumeReference, anyPathOnVolume, mapping.Block.Header.VolumeSerial);
        var stream = Dependencies._openById(volume, RowIndex, _sequenceNumber, mode);
        GC.KeepAlive(mapping);
        return stream;
    }

    static FileStream DefaultOpenById(ByIdVolume volume, uint recordNumber, ushort sequenceNumber, ByIdOpenMode mode) =>
        OpenById(OperatingSystem.IsWindows(), volume, recordNumber, sequenceNumber, mode);

    /// <summary>
    ///     The route behind <see cref="DefaultOpenById" />, given whether the host is Windows, so the
    ///     refusal off Windows is tested on every platform.
    /// </summary>
    internal static FileStream OpenById(bool isWindows, ByIdVolume volume, uint recordNumber,
        ushort sequenceNumber, ByIdOpenMode mode)
    {
        if (!isWindows || !OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "Opening an MFT entry by file id is only supported on Windows.");
        }

        return WindowsFileById.Open(volume, recordNumber, sequenceNumber, mode);
    }

    /// <summary>The access and file options a by-id open applies to the handle.</summary>
    internal readonly record struct ByIdOpenMode(
        FileAccess Access, FileOptions Options = FileOptions.None, bool PreserveLastAccess = false)
    {
        public static implicit operator ByIdOpenMode(FileAccess access) => new(access);
    }
}
