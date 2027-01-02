using System.Runtime.CompilerServices;

namespace MFTLib.Index;

public readonly partial record struct FileEntry
{
    /// <summary>Gets the current file or directory name. This allocates a managed string.</summary>
    /// <exception cref="InvalidDataException">
    ///     The block's name entry for this row is corrupt. <see cref="FileIndex.RescanAsync" /> rebuilds the block;
    ///     query again for an entry of the new one.
    /// </exception>
    /// <exception cref="InvalidOperationException">This is the default entry value.</exception>
    /// <exception cref="ObjectDisposedException">The owning <see cref="FileIndex" /> has been disposed.</exception>
    public string Name => Read<NameRead, string>();

    /// <summary>
    ///     Gets the file length in bytes, or zero for directories and unknown sizes. This is the length the
    ///     last scan produced. A journal content change or a journal-created row makes the size unknown.
    ///     A file held open by a writer can change length on disk with no further
    ///     journal record until close, so a watched row and a fresh scan can each hold a different known length.
    ///     Read the file or rescan after writers close when the current length is required.
    /// </summary>
    public long Size => Read<SizeRead, long>();

    /// <summary>
    ///     Determines whether <see cref="Size" /> is a scan observation that no applied journal content change has
    ///     invalidated. An open writer can change the file on disk before its close record arrives, so true means
    ///     observed and not yet invalidated by the journal, not freshly queried from the file system.
    /// </summary>
    public bool IsSizeKnown => Read<SizeKnownRead, bool>();

    /// <summary>
    ///     Gets the last observed length in bytes, including zero, or null if the index has no observation.
    ///     When <see cref="IsSizeKnown" /> is false, a retained length is only an estimate and can be too
    ///     large or too small. Reading it performs no file system lookup.
    /// </summary>
    /// <exception cref="InvalidOperationException">This is the default entry value, or a newer file has reused this entry's row slot.</exception>
    /// <exception cref="ObjectDisposedException">The owning <see cref="FileIndex" /> has been disposed.</exception>
    public long? LastObservedSize => Read<LastObservedSizeRead, long?>();

    /// <summary>
    ///     Gets the last-write time in UTC, as the last scan observed it, or <see cref="DateTime.MinValue" /> when
    ///     <see cref="IsLastWriteTimeKnown" /> is false. A journal event never writes its own time here: it can
    ///     mark the value unknown, so a known value is always a file system observation. A file held open by a writer
    ///     can change time on disk with no further journal record until close, and a watched directory keeps its
    ///     time and known flag when a child changes without a parent record. Stat the path or rescan after writers
    ///     close when the current time is required.
    /// </summary>
    public DateTime LastWriteTime => Read<LastWriteTimeRead, DateTime>();

    /// <summary>
    ///     Determines whether <see cref="LastWriteTime" /> is a file system observation. A row the journal created,
    ///     whose content or basic information the journal reported changed, whose last-write time the walk
    ///     could not read or represent, or whose time an MFT scan could not read or represent is unknown until a
    ///     rescan observes a valid value. Creating, renaming or deleting a child without a journal record for the
    ///     parent leaves the directory's time and known flag unchanged; stat the directory or rescan when the
    ///     current directory time is required. A file held open by a writer can likewise keep its scanned
    ///     observation across coalesced writes until an applied record, including a close, reports a new data or
    ///     basic-information reason for that open cycle.
    /// </summary>
    public bool IsLastWriteTimeKnown => Read<LastWriteTimeKnownRead, bool>();

    /// <summary>Gets the attribute flags captured in this snapshot, which can be stale after a later change.</summary>
    public FileAttributes Attributes => Read<AttributesRead, FileAttributes>();

    /// <summary>
    ///     Whether the file can have other rows: true on every link of a file with several hard links, so only those need
    ///     comparing by <see cref="RecordKey" />. It stays true on the last link left after the others were removed
    ///     when that link is not the file's first name. False means no other row names the file; a walk entry, which
    ///     has a key of its own for every path, is always false.
    /// </summary>
    /// <exception cref="InvalidOperationException">This is the default entry value, or a newer file has reused this entry's row slot.</exception>
    /// <exception cref="ObjectDisposedException">The owning <see cref="FileIndex" /> has been disposed.</exception>
    public bool HasOtherLinks => Read<OtherLinksRead, bool>();

    /// <summary>Determines whether the entry represents a directory.</summary>
    public bool IsDirectory => Read<DirectoryRead, bool>();

    /// <summary>
    ///     Determines whether the entry is deleted: a retained deletion tombstone, a delete-pending row, or an
    ///     entry whose row slot a newer file has since reused. Never throws for a superseded handle.
    /// </summary>
    public bool IsDeleted => Read<DeletedRead, bool>();

    /// <summary>What one unborrowed read takes from the mapping <see cref="Read{TRead,TResult}" /> holds for it.</summary>
    internal interface IMappingRead<out TResult>
    {
        /// <summary>Reads through <paramref name="pinned" /> only, and returns nothing that refers into the mapping.</summary>
        static abstract TResult Read(in FileEntry entry, PinnedRootBlock pinned);
    }

    /// <summary>
    ///     The one way an unborrowed read reaches the mapping. It loads the lineage's current mapping once, so the
    ///     identity check and the column reads of one call never mix two mappings, and holds that mapping until the read has
    ///     ended: once a growth retires it, this local is all that keeps the garbage collector from releasing it. Each
    ///     read is a struct, so the runtime compiles every getter for itself with nothing between the load and the read.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal TResult Read<TRead, TResult>() where TRead : struct, IMappingRead<TResult>
    {
        var rootBlock = RootBlock;
        var mapping = rootBlock.Mapped.Current;
        var result = TRead.Read(in this, new PinnedRootBlock(rootBlock, mapping.Block));
        GC.KeepAlive(mapping);
        return result;
    }

    /// <summary>
    ///     The one place a column read learns its slot was reused, so none of them can return the replacement file's
    ///     values for a superseded handle.
    /// </summary>
    void ThrowIfSupersededIn(PinnedRootBlock pinned)
    {
        if (IsSupersededIn(pinned))
        {
            throw new InvalidOperationException(
                "This FileEntry's row slot was reused after deletion by a newer file, so its columns no longer " +
                "describe the entry. Read FileChange.Path, PreviousPath and Timestamp for the facts of a change.");
        }
    }

    /// <summary>
    ///     This handle's row on the mapping the caller holds, refused once a newer file has reused its slot. The reference
    ///     points into the mapping and does not keep it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    ref readonly FileRow RowIn(PinnedRootBlock pinned)
    {
        ThrowIfSupersededIn(pinned);
        return ref Unsafe.AsRef(in pinned.Block.RowAt(RowIndex));
    }

    readonly struct SupersededRead : IMappingRead<bool>
    {
        public static bool Read(in FileEntry entry, PinnedRootBlock pinned) => entry.IsSupersededIn(pinned);
    }

    readonly struct DeletedRead : IMappingRead<bool>
    {
        public static bool Read(in FileEntry entry, PinnedRootBlock pinned) =>
            entry.IsSupersededIn(pinned) || pinned.Block.RowAt(entry.RowIndex).IsDeleted;
    }

    readonly struct SizeRead : IMappingRead<long>
    {
        public static long Read(in FileEntry entry, PinnedRootBlock pinned) => entry.RowIn(pinned).KnownSizeOrZero;
    }

    readonly struct LastObservedSizeRead : IMappingRead<long?>
    {
        public static long? Read(in FileEntry entry, PinnedRootBlock pinned) => entry.RowIn(pinned).LastObservedSize;
    }

    readonly struct SizeKnownRead : IMappingRead<bool>
    {
        public static bool Read(in FileEntry entry, PinnedRootBlock pinned) => entry.RowIn(pinned).SizeKnown;
    }

    readonly struct LastWriteTimeRead : IMappingRead<DateTime>
    {
        public static DateTime Read(in FileEntry entry, PinnedRootBlock pinned) => entry.RowIn(pinned).ModifiedUtc;
    }

    readonly struct LastWriteTimeKnownRead : IMappingRead<bool>
    {
        public static bool Read(in FileEntry entry, PinnedRootBlock pinned) => entry.RowIn(pinned).LastWriteTimeKnown;
    }

    readonly struct AttributesRead : IMappingRead<FileAttributes>
    {
        public static FileAttributes Read(in FileEntry entry, PinnedRootBlock pinned) =>
            (FileAttributes)entry.RowIn(pinned).Attributes;
    }

    readonly struct FileReferenceRead : IMappingRead<(bool, uint, ushort)>
    {
        public static (bool, uint, ushort) Read(in FileEntry entry, PinnedRootBlock pinned) =>
            (entry.TryReadFileReference(pinned, out var recordNumber, out var sequenceNumber), recordNumber,
                sequenceNumber);
    }

    readonly struct OtherLinksRead : IMappingRead<bool>
    {
        public static bool Read(in FileEntry entry, PinnedRootBlock pinned) =>
            (entry.RowIn(pinned).Flags & RowFlags.HasOtherLinks) != 0;
    }

    readonly struct DirectoryRead : IMappingRead<bool>
    {
        public static bool Read(in FileEntry entry, PinnedRootBlock pinned) => entry.RowIn(pinned).IsDirectory;
    }

    readonly struct NameRead : IMappingRead<string>
    {
        public static string Read(in FileEntry entry, PinnedRootBlock pinned)
        {
            var descriptor = FileRow.ReadDescriptorWord(in entry.RowIn(pinned));
            var name = NamePool.Read(pinned.Block, FileRow.DescriptorNameId(descriptor));
            return (FileRow.DescriptorFlags(descriptor) & RowFlags.DeletePending) != 0
                ? IndexNavigation.LastPathSegmentString(name)
                : name.ToString();
        }
    }

    readonly struct PathRead : IMappingRead<string>
    {
        public static string Read(in FileEntry entry, PinnedRootBlock pinned)
        {
            entry.ThrowIfSupersededIn(pinned);
            return IndexNavigation.BuildPath(pinned, entry.RowIndex);
        }
    }

    readonly struct ParentRead : IMappingRead<FileEntry?>
    {
        public static FileEntry? Read(in FileEntry entry, PinnedRootBlock pinned)
        {
            entry.ThrowIfSupersededIn(pinned);
            if ((pinned.RootBlock.View.TryGetRow(out var viewRow) && entry.RowIndex == viewRow) ||
                !IndexNavigation.TryGetParentRow(pinned.Block, entry.RowIndex, out var parentRow))
            {
                return null;
            }

            return Create(pinned, parentRow);
        }
    }
}
