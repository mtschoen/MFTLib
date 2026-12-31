using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace MFTLib.Index;

/// <summary>
///     A 16-byte value handle onto one name of one file incarnation in one mapped block: an object reference to
///     the root block, whose current mapping stays mapped while the handle is held, plus a row index and the row's
///     incarnation when the handle was minted. A file with several hard links has one row, and so one handle, per link,
///     all with the same <see cref="RecordKey" />. Row-backed property reads access the mapped
///     row. Only <see cref="Name" /> and <c>Path</c> allocate. Values are live, not frozen: a journal
///     batch that mutates the underlying row changes what this handle reports, and a deleted file
///     reads as <see cref="IsDeleted" /> rather than dangling.
/// </summary>
/// <remarks>
///     NTFS reuses a deleted record's row slot for a later file and gives that file a different sequence
///     number. A handle is bound to the NTFS file reference (record number plus sequence number) it was
///     created from; distinct references never alias, while a reference NTFS itself reuses is the same
///     reference. After a
///     journal create reuses the slot the handle is superseded: it never reports the new file's
///     values and never compares equal to a handle for it. A superseded handle reads
///     <see cref="IsDeleted" />, throws <see cref="InvalidOperationException" /> from every row
///     column, returns no <see cref="Children" />, refuses <see cref="Open" /> with
///     <see cref="FileNotFoundException" /> and is rejected as a <see cref="SearchQuery.Subtree" />
///     anchor. <see cref="Root" /> and <see cref="RecordKey" /> stay readable. A rename or move of
///     the same file keeps its sequence number, so the handle keeps tracking it.
///     A handle on a link row is superseded the same way once that link is removed and its row slot is given to
///     another link, of the same file or another. A link row's file is read from its slot, so <see cref="RecordKey" />
///     of such a superseded handle throws <see cref="InvalidOperationException" /> instead of naming the new link's file.
///     Identity is validated per access, with no lock on the read path, and the writer publishes the new
///     sequence number before it overwrites the columns. A reader that pauses between its identity check and
///     a column read can observe the replacement's columns; re-check <see cref="IsDeleted" /> after a read that
///     must be exact, or read the <see cref="FileChange" /> event fields.
///     Handles compare equal when they name the same view's root block, row and incarnation, whichever
///     query minted them.
/// </remarks>
/// <remarks>
///     The root block reference keeps that block's current mapping for as long as the handle is held, so a
///     rescan that supersedes the block cannot pull the memory out from under it while the
///     owning <see cref="FileIndex" /> lives. It holds no other mapping, not even one a watch growth replaced:
///     each read holds the mapping it reads until it ends. Once its view closes,
///     row-backed reads and access to
///     <see cref="Root" /> and <see cref="RecordKey" /> throw <see cref="ObjectDisposedException" />.
///     Equality and hashing use the stored handle identity and remain available, as do
///     <see cref="IsValid" /> and <see cref="IsDisposed" />. <see cref="ToString" /> remains safe
///     and returns a disposed marker. A held handle does not prevent that release.
///     Finish or stop every reader before the last <see cref="FileIndex.DisposeAsync" />: a property read or
///     <see cref="ToString" /> still running then can end the process with an access violation instead of throwing.
/// </remarks>
public readonly partial record struct FileEntry
{
    // The file's sequence number for a record row, and the slot reuse counter for a link row (BlockFile.IncarnationAt).
    readonly uint _incarnation;

    FileEntry(RootBlock rootBlock, uint rowIndex, uint incarnation)
    {
        NamedRootBlock = rootBlock;
        RowIndex = rowIndex;
        _incarnation = incarnation;
    }

    /// <summary>Routes an event to a view without re-reading a row's possibly replaced incarnation.</summary>
    internal FileEntry WithRootBlock(RootBlock rootBlock) => new(rootBlock, RowIndex, _incarnation);

    /// <summary>
    ///     Internal factory. Handles are only ever minted by the index and its query engines. The incarnation is read
    ///     from the pinned mapping the minting read goes through.
    /// </summary>
    internal static FileEntry Create(PinnedRootBlock pinned, uint rowIndex)
    {
        ArgumentNullException.ThrowIfNull(pinned.RootBlock);
        // A streaming scan mints one handle per row. The link path is a tail call, so the record path saves no registers
        // for a call it does not make.
        return LinkLayout.IsLinkRowIndex(rowIndex)
            ? CreateOnLinkRow(pinned, rowIndex)
            : CreateVerifiedRecord(pinned, rowIndex);
    }

    /// <summary>Mints a handle on a row already known to lie in the record region.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static FileEntry CreateRecord(PinnedRootBlock pinned, uint recordRowIndex)
    {
        ArgumentNullException.ThrowIfNull(pinned.RootBlock);
        return CreateVerifiedRecord(pinned, recordRowIndex);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static FileEntry CreateVerifiedRecord(PinnedRootBlock pinned, uint recordRowIndex) =>
        new(pinned.RootBlock, recordRowIndex,
            pinned.RootBlock.ProducerKind == ProducerKind.Mft ? pinned.Block.SequenceNumbers[(int)recordRowIndex] : 0u);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static FileEntry CreateOnLinkRow(PinnedRootBlock pinned, uint rowIndex) =>
        new(pinned.RootBlock, rowIndex, IncarnationOf(pinned, rowIndex));

    /// <summary>Mints a handle on the current mapping, for a caller that holds the write gate, where it cannot move.</summary>
    internal static FileEntry Create(RootBlock rootBlock, uint rowIndex)
    {
        ArgumentNullException.ThrowIfNull(rootBlock);
        return Create(PinnedRootBlock.Current(rootBlock), rowIndex);
    }

    internal uint RowIndex { get; }

    /// <summary>
    ///     The record and sequence number of the file this handle names, which a record read, an open by id and
    ///     <see cref="RecordKey" /> use. A record row's index is the record number and its incarnation the sequence
    ///     number, so the handle holds both. A link row's index is only its slot: the two are read from the slot's link
    ///     entry, and false means the slot has since been given to another link, so they are not this handle's file.
    /// </summary>
    internal bool TryReadFileReference(PinnedRootBlock pinned, out uint recordNumber, out ushort sequenceNumber)
    {
        if (!LinkLayout.IsLinkRowIndex(RowIndex))
        {
            recordNumber = RowIndex;
            sequenceNumber = (ushort)_incarnation;
            return !IsSupersededIn(pinned);
        }

        recordNumber = pinned.Block.LinkIdentityAt(RowIndex, out var reuseCounter, out sequenceNumber);
        return reuseCounter == _incarnation;
    }

    /// <summary><see cref="TryReadFileReference" /> on the current mapping, for a caller with no mapping of its own.</summary>
    (bool IsCurrent, uint RecordNumber, ushort SequenceNumber) ReadFileReference() =>
        Read<FileReferenceRead, (bool, uint, ushort)>();

    /// <summary>
    ///     The root block for release-checked data access. Row-backed reads, Root and RecordKey
    ///     use this check; equality, hashing and the handle-state properties use the stored identity.
    /// </summary>
    internal RootBlock RootBlock
    {
        get
        {
            var rootBlock = NamedRootBlock ?? throw new InvalidOperationException(
                "<invalid FileEntry> does not reference a root block.");
            if (rootBlock.IsReleased)
            {
                throw ReleasedRootBlock();
            }
            return rootBlock;
        }
    }

    static ObjectDisposedException ReleasedRootBlock() =>
        new(typeof(FileEntry).FullName, "<disposed FileEntry> has a released root block.");

    /// <summary>
    ///     The incarnation the root block holds for a row: the file's sequence number for a record row, the slot reuse
    ///     counter for a link row. Only an MFT block stores one; a walk block is never mutated by the journal, so its
    ///     rows keep one incarnation for the life of the block.
    /// </summary>
    static uint IncarnationOf(PinnedRootBlock pinned, uint rowIndex) =>
        pinned.RootBlock.ProducerKind == ProducerKind.Mft ? pinned.Block.IncarnationAt(rowIndex) : 0u;

    /// <summary>
    ///     True when a newer file incarnation has reused this handle's row slot, so the handle no longer
    ///     describes what the slot holds.
    /// </summary>
    /// <exception cref="InvalidOperationException">This is the default entry value.</exception>
    /// <exception cref="ObjectDisposedException">The owning <see cref="FileIndex" /> has been disposed.</exception>
    bool IsSuperseded => Read<SupersededRead, bool>();

    /// <summary>Whether a newer file has reused this handle's row slot, judged on the mapping the caller pinned.</summary>
    internal bool IsSupersededIn(PinnedRootBlock pinned) => _incarnation != IncarnationOf(pinned, RowIndex);

    /// <summary>
    ///     The root block this handle names, or null for the default value. Unlike <see cref="RootBlock" /> it
    ///     never throws, so equality holds for default and released handles.
    /// </summary>
    internal RootBlock? NamedRootBlock { get; }

    /// <summary>
    ///     Compares the view's root block, row index and incarnation. A superseded handle never equals the
    ///     handle of the name that reused its slot, and handles minted by different queries of one block
    ///     are equal. Two links of one file are different handles with equal <see cref="RecordKey" /> values.
    ///     Available after the block is released.
    /// </summary>
    /// <param name="other">The handle to compare with.</param>
    /// <returns>true when both name the same row incarnation in the same root block.</returns>
    public bool Equals(FileEntry other) =>
        ReferenceEquals(NamedRootBlock, other.NamedRootBlock) && RowIndex == other.RowIndex &&
        _incarnation == other._incarnation;

    /// <summary>Hashes the same root block, row index and incarnation <see cref="Equals(FileEntry)" /> compares. Available after the block is released.</summary>
    /// <returns>The hash code.</returns>
    public override int GetHashCode() =>
        HashCode.Combine(NamedRootBlock is { } rootBlock ? RuntimeHelpers.GetHashCode(rootBlock) : 0, RowIndex,
            _incarnation);

    /// <summary>False for the default value, which references no root block. Remains readable and true after that block is released.</summary>
    public bool IsValid => NamedRootBlock is not null;

    /// <summary>
    ///     True once the root block behind this handle has been released by index disposal.
    ///     Row-backed reads, <see cref="Root" /> and <see cref="RecordKey" /> then throw <see cref="ObjectDisposedException" />; equality,
    ///     hashing, <see cref="IsValid" />, <see cref="IsDisposed" /> and <see cref="ToString" /> remain available. False for the default value,
    ///     which references no root block: <see cref="IsValid" /> identifies that state, while <see cref="IsDeleted" /> identifies
    ///     a tombstoned or superseded row on an unreleased block.
    /// </summary>
    public bool IsDisposed => NamedRootBlock is { IsReleased: true };

    /// <summary>Gets this view's root key, including directory views and virtual dump roots. Equals <see cref="IndexRecordKey.Root" /> on <see cref="RecordKey" />.</summary>
    /// <exception cref="InvalidOperationException">This is the default entry value.</exception>
    /// <exception cref="ObjectDisposedException">The owning <see cref="FileIndex" /> has been disposed.</exception>
    public RootKey Root => RootBlock.Root;

    /// <summary>
    ///     Gets the file's root, record number, producer and the sequence number this handle was bound to: the same key
    ///     for every link of one file. A walk key names one path and holds only within one scan. See <see cref="IndexRecordKey" />.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     This is the default entry value, or it names a hard link whose row slot another link has since reused. A handle
    ///     on a file's first name keeps its key when superseded.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The owning <see cref="FileIndex" /> has been disposed.</exception>
    public IndexRecordKey RecordKey
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            var rootBlock = RootBlock;
            var recordNumber = RowIndex;
            var sequenceNumber = (ushort)_incarnation;
            if (LinkLayout.IsLinkRowIndex(recordNumber))
            {
                ReadLinkRecordIdentity(rootBlock, recordNumber, _incarnation, out recordNumber, out sequenceNumber);
            }

            return new IndexRecordKey
            {
                Root = rootBlock.Root,
                RecordNumber = recordNumber,
                ProducerKind = rootBlock.ProducerKind,
                SequenceNumber = sequenceNumber
            };
        }
    }

    // Inlined with only non-returning throw calls so a caller loop keeps caller-saved registers across RecordKey.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void ReadLinkRecordIdentity(RootBlock rootBlock, uint rowIndex, uint incarnation,
        out uint recordNumber, out ushort sequenceNumber)
    {
        var mapping = rootBlock.Mapped.Current;
        recordNumber = mapping.Block.LinkIdentityAt(rowIndex, out var reuseCounter, out sequenceNumber);
        GC.KeepAlive(mapping);
        if (reuseCounter != incarnation)
        {
            ThrowSupersededLinkRecordKey();
        }
    }

    [DoesNotReturn]
    static void ThrowSupersededLinkRecordKey() =>
        throw new InvalidOperationException(
            "This FileEntry names a hard link whose row slot another link has reused, so it no longer " +
            "identifies a file. Read FileChange.Path, PreviousPath and Timestamp for the facts of a change.");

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
    ///     last scan produced. A journal content change or a journal-created row makes the size unknown instead of
    ///     leaving a stale value, so rescan or read the file for a current length.
    /// </summary>
    public long Size => Read<SizeRead, long>();

    /// <summary>Determines whether <see cref="Size" /> is known.</summary>
    public bool IsSizeKnown => Read<SizeKnownRead, bool>();

    /// <summary>
    ///     Gets the last-write time in UTC, as the last scan observed it, or <see cref="DateTime.MinValue" /> when
    ///     <see cref="IsLastWriteTimeKnown" /> is false. A journal event never writes its own time here: it marks the
    ///     value unknown instead, so a known value is always a file system observation.
    /// </summary>
    public DateTime LastWriteTime => Read<LastWriteTimeRead, DateTime>();

    /// <summary>
    ///     Determines whether <see cref="LastWriteTime" /> is a file system observation. A row the journal created,
    ///     whose content or basic information the journal reported changed, whose last-write time the walk
    ///     could not read or represent, or whose time an MFT scan could not read or represent is unknown until a
    ///     rescan observes a valid value.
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

    /// <summary>Formats this entry for logs and debugger watches. It never throws, whatever state the handle is in.</summary>
    /// <returns>
    ///     The path and row key of a live entry, or its name and row key when no path can be built, or a marker
    ///     naming the default or disposed state.
    /// </returns>
    public override string ToString()
    {
        if (!IsValid)
        {
            return "<invalid FileEntry>";
        }

        try
        {
            var key = RecordKey;
            try
            {
                if (IsSuperseded)
                {
                    return $"<superseded FileEntry> ({key})";
                }

                return $"{TryBuildPath() ?? Name} ({key})";
            }
            catch (InvalidDataException)
            {
                return $"<unreadable FileEntry> ({key})";
            }
            catch (ObjectDisposedException)
            {
                return "<disposed FileEntry>";
            }
            catch (InvalidOperationException)
            {
                // The row slot was reused between the supersession check and the name read.
                return $"<superseded FileEntry> ({key})";
            }
        }
        catch (ObjectDisposedException)
        {
            return "<disposed FileEntry>";
        }
        catch (InvalidOperationException)
        {
            // A reused link slot: the handle no longer identifies a file.
            return "<superseded FileEntry>";
        }
    }

    /// <summary>
    ///     The path for diagnostics, or null when none can be built: a parent chain past the depth limit, a root
    ///     with no configured root, or a release that raced the read. Formatting must not fail for any of them.
    /// </summary>
    string? TryBuildPath()
    {
        try
        {
            return Path;
        }
        catch (InvalidDataException)
        {
            // The parent chain is deeper than the path depth limit.
            return null;
        }
        catch (InvalidOperationException)
        {
            // No configured root, or a release racing the read (ObjectDisposedException derives from this).
            return null;
        }
    }
}
