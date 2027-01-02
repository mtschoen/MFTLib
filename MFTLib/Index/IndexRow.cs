namespace MFTLib.Index;

/// <summary>
///     A non-allocating view of one row, produced by <see cref="FileIndex.EnumerateRows" />. Valid only until
///     any copy of the enumerator advances or is disposed; call <see cref="ToEntry" /> to keep a durable handle.
/// </summary>
public readonly ref struct IndexRow
{
    readonly PinnedRootBlock _pinned;
    readonly ref readonly FileRow _row;
    readonly uint _rowIndex;
    readonly uint _nameId;
    readonly RowEnumerationResources _resources;
    readonly int _advanceVersion;

    internal IndexRow(PinnedRootBlock pinned, uint rowIndex, ref readonly FileRow row, uint nameId,
        RowEnumerationResources resources, int advanceVersion)
    {
        _pinned = pinned;
        _rowIndex = rowIndex;
        _row = ref row;
        _nameId = nameId;
        _resources = resources;
        _advanceVersion = advanceVersion;
    }

    // Every mapped read ends by keeping _resources alive: they own the borrow that keeps the mapping, and an enumerator
    // its caller never disposes is otherwise collectible, and its retired mapping unmapped, from the last use of the row.

    /// <summary>The captured name, resolved on first access, borrowing mapped UTF-16 text or the enumerator's reusable ASCII conversion buffer.</summary>
    /// <exception cref="InvalidDataException">The block's name entry for this row is corrupt. <see cref="FileIndex.RescanAsync" /> rebuilds the block.</exception>
    public ReadOnlySpan<char> Name
    {
        get
        {
            ObjectDisposedException.ThrowIf(_pinned.RootBlock.IsReleased, nameof(IndexRow));
            _resources.ValidateVersion(_advanceVersion);
            var name = _resources.Capture(_pinned.Block, _nameId);
            GC.KeepAlive(_resources);
            return name;
        }
    }

    /// <summary>The configured root key, including for virtual dump roots.</summary>
    public RootKey Root => _pinned.RootBlock.Root;

    /// <summary>
    ///     The identity of the file this row names, the same for every link of the file: what
    ///     <see cref="FileEntry.RecordKey" /> of <see cref="ToEntry" /> reports.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The owning <see cref="FileIndex" /> has been disposed.</exception>
    public IndexRecordKey RecordKey
    {
        get
        {
            var key = ToEntry().RecordKey;
            GC.KeepAlive(_resources);
            return key;
        }
    }

    /// <summary>Whether the file can have other rows. Same value as <see cref="FileEntry.HasOtherLinks" />.</summary>
    public bool HasOtherLinks
    {
        get
        {
            var value = (_row.Flags & RowFlags.HasOtherLinks) != 0;
            GC.KeepAlive(_resources);
            return value;
        }
    }

    /// <summary>
    ///     The file length in bytes, or zero for directories and unknown sizes. This is the length the last
    ///     scan produced; a journal content change or a journal-created row makes it unknown instead, while a file
    ///     held open by a writer can change length on disk with no further journal record until close, so a watched
    ///     row and a fresh scan can each hold a different known length. Read the file or rescan after writers close
    ///     when the current length is required. Same value as <see cref="FileEntry.Size" />.
    /// </summary>
    public long Size
    {
        get
        {
            var value = _row.KnownSizeOrZero;
            GC.KeepAlive(_resources);
            return value;
        }
    }

    /// <summary>
    ///     Whether <see cref="Size" /> is a scan observation that no applied journal content change has invalidated.
    ///     Same value as <see cref="FileEntry.IsSizeKnown" />.
    /// </summary>
    public bool IsSizeKnown
    {
        get
        {
            var value = _row.SizeKnown;
            GC.KeepAlive(_resources);
            return value;
        }
    }

    /// <summary>
    ///     Last observed length in bytes, including zero, or null if the index has no observation.
    ///     A value is only an estimate when <see cref="IsSizeKnown" /> is false.
    ///     Same value as <see cref="FileEntry.LastObservedSize" />.
    /// </summary>
    public long? LastObservedSize
    {
        get
        {
            var value = _row.LastObservedSize;
            GC.KeepAlive(_resources);
            return value;
        }
    }

    /// <summary>
    ///     The last-write time in UTC, as the last scan observed it, or <see cref="DateTime.MinValue" /> when
    ///     <see cref="IsLastWriteTimeKnown" /> is false. Same value as <see cref="FileEntry.LastWriteTime" />.
    /// </summary>
    public DateTime LastWriteTime
    {
        get
        {
            var value = _row.ModifiedUtc;
            GC.KeepAlive(_resources);
            return value;
        }
    }

    /// <summary>
    ///     Whether <see cref="LastWriteTime" /> is a file system observation rather than unknown. Creating,
    ///     renaming or deleting a child without a journal record for the parent leaves the directory's time and
    ///     known flag unchanged. A file held open by a writer can keep its scanned observation across coalesced
    ///     writes until an applied record, including a close, reports a new data or basic-information reason for
    ///     that open cycle. Stat the path or rescan after writers close when the current time is required.
    ///     Same value as <see cref="FileEntry.IsLastWriteTimeKnown" />.
    /// </summary>
    public bool IsLastWriteTimeKnown
    {
        get
        {
            var value = _row.LastWriteTimeKnown;
            GC.KeepAlive(_resources);
            return value;
        }
    }

    /// <summary>The attribute flags the index holds for the row. Same value as <see cref="FileEntry.Attributes" />.</summary>
    public FileAttributes Attributes
    {
        get
        {
            var value = (FileAttributes)_row.Attributes;
            GC.KeepAlive(_resources);
            return value;
        }
    }

    /// <summary>Whether the row is a directory.</summary>
    public bool IsDirectory
    {
        get
        {
            var value = _row.IsDirectory;
            GC.KeepAlive(_resources);
            return value;
        }
    }

    /// <summary>Whether the row is a retained deletion tombstone.</summary>
    public bool IsDeleted
    {
        get
        {
            var value = _row.IsDeleted;
            GC.KeepAlive(_resources);
            return value;
        }
    }

    /// <summary>Returns a durable handle for this row, usable after the enumeration ends.</summary>
    public FileEntry ToEntry()
    {
        var entry = FileEntry.Create(_pinned, _rowIndex);
        GC.KeepAlive(_resources);
        return entry;
    }
}
