namespace MFTLib.Index;

/// <summary>
///     Writes rows and names; a row or name that cannot fit is refused with a <see cref="WriteRefusal" />
///     that names the full region and writes nothing. The writer never sets the capacity-exhausted flag
///     for a refusal: the caller decides between flagging the block (<see cref="MarkCapacityExhausted" />),
///     growing it, and skipping the record.
///     Each public member holds a <see cref="BlockAccessScope" /> throughout: it either completes
///     before unmapping or throws <see cref="ObjectDisposedException" /> when disposal began first.
/// </summary>
sealed partial class BlockWriter
{
    /// <summary>Initializes a writer for one mapped block.</summary>
    /// <param name="block">Block that receives rows, names, and header updates.</param>
    /// <exception cref="ArgumentNullException"><paramref name="block" /> is null.</exception>
    public BlockWriter(BlockFile block)
    {
        ArgumentNullException.ThrowIfNull(block);
        Block = block;
    }

    /// <summary>Provides the mapped block that each writer operation keeps accessible during its lifetime.</summary>
    public BlockFile Block { get; }

    /// <summary>Gets the highest written row index plus one, including tombstones and unpopulated gaps.</summary>
    public uint RowCount
    {
        get
        {
            using var access = Block.TakeAccess();
            return Block.RowCount;
        }
    }

    /// <summary>The row slot count fixed at creation; a journal record for a record number at or past it cannot be stored.</summary>
    public uint SlotCapacity
    {
        get
        {
            using var access = Block.TakeAccess();
            return Block.SlotCapacity;
        }
    }

    /// <summary>Determines whether the block has exhausted row, name-entry or name-pool capacity.</summary>
    public bool CapacityExhausted
    {
        get
        {
            using var access = Block.TakeAccess();
            return Block.Header.IsCapacityExhausted;
        }
    }

    /// <summary>Whether name entries or the name pool ran out (rows did not) and a larger block could hold them, so a re-runnable scan can stop and retry.</summary>
    public bool NameRegionsNeedGrowth
    {
        get
        {
            using var access = Block.TakeAccess();
            return BlockLayout.RetryGrowsCapacity(in Block.Header);
        }
    }

    /// <summary>Fills one slot, or refuses without writing anything (no row, name entry or posting) when the slot, name or posting delta cannot fit.</summary>
    /// <param name="rowIndex">Zero-based row slot to populate.</param>
    /// <param name="name">File or directory name to intern in the block's name pool.</param>
    /// <param name="columns">Remaining row values, including parent, attributes, size, and flags.</param>
    /// <returns><see cref="WriteRefusal.None" /> when the row and name fit; otherwise the full region.</returns>
    public WriteRefusal TryWriteRow(uint rowIndex, ReadOnlySpan<char> name, in RowColumns columns)
    {
        using var access = Block.TakeAccess();
        return TryWriteRowCore(rowIndex, name, in columns);
    }

    /// <summary>Writes a row using the caller's live batch scope, preserving the single-row publication protocol.</summary>
    internal WriteRefusal TryWriteRowUnderAccess(BlockAccessScope access, uint rowIndex, ReadOnlySpan<char> name, in RowColumns columns)
    {
        access.Validate(Block);
        return TryWriteRowCore(rowIndex, name, in columns);
    }

    /// <summary>
    ///     Shared publication path; callers hold either a single-row or a validated batch access scope. Delta room is
    ///     checked before the name is interned, so every refusal writes nothing.
    /// </summary>
    WriteRefusal TryWriteRowCore(uint rowIndex, ReadOnlySpan<char> name, in RowColumns columns)
    {
        if (rowIndex >= Block.SlotCapacity)
        {
            return WriteRefusal.Slots;
        }

        var previousNameId = FileRow.DescriptorNameId(FileRow.ReadDescriptorWord(in Block.Rows[(int)rowIndex]));
        if (DeltaLacksRoomFor(name, previousNameId))
        {
            return WriteRefusal.Delta;
        }

        var internRefusal = NamePool.TryGetOrAdd(Block, name, out var nameId);
        if (internRefusal != WriteRefusal.None)
        {
            return internRefusal;
        }

        // A create can reuse the row index of a previously deleted record, which is inside
        // the published range a reader may already be scanning. Every field except the
        // descriptor word is written first, then the name identifier and flags are
        // published together as one atomic store, exactly as a rename publishes them. That
        // ordering holds for a fresh slot too, so there is no separate unpublished-slot case.
        ref var row = ref Block.Rows[(int)rowIndex];
        Hooks._rowCaptured?.Invoke();
        var previousDescriptor = FileRow.ReadDescriptorWord(in row);
        var previousFlags = FileRow.DescriptorFlags(previousDescriptor);
        PublishPosting(rowIndex, FileRow.DescriptorNameId(previousDescriptor), nameId);

        var previousParentRow = row.ParentRow;
        // The supplied NTFS sequence is stored as given and published before any column changes, so a handle
        // minted for a different file reference is refused from the first overwritten field on.
        Block.SequenceNumbers[(int)rowIndex] = columns.SequenceNumber;
#if QUERY_TEST_INSTRUMENTATION
        Hooks._afterSequencePublished?.Invoke();
#endif
        row.ParentRow = columns.ParentRow;
        row.Attributes = columns.Attributes;
        row.Size = columns.Size;
        row.ModifiedTicks = columns.ModifiedTicks;
        FileRow.WriteDescriptorWord(ref row, nameId, columns.Flags);

        AdjustLiveCounts(previousFlags, columns.Flags);

        if (rowIndex >= Block.RowCount)
        {
            Block.PublishRowCount(rowIndex + 1);
        }

        if (Block._deletedChildren is { } links)
        {
            // A create can reuse a deleted row's slot: drop the row's old link before linking its
            // new shape, so the links always mirror the rows as written.
            if ((previousFlags & FileRow.DeletedFlags) != 0)
            {
                links.RemoveDeletedRow(rowIndex, previousParentRow);
            }

            if ((columns.Flags & FileRow.DeletedFlags) != 0)
            {
                links.AddDeletedRow(rowIndex, columns.ParentRow);
            }
        }

        return WriteRefusal.None;
    }

    /// <summary>
    ///     Moves the live row and live file counts by the difference between a row's flags before and after a write. A
    ///     rewrite can change the directory flag of a row that stays live, so the file count compares its own before and
    ///     after rather than following the live row count. Both counts sit in one 8-byte-aligned header word and move
    ///     together so a concurrent status read never mixes generations.
    /// </summary>
    void AdjustLiveCounts(RowFlags previousFlags, RowFlags newFlags)
    {
        var wasLive = FileRow.IsLiveFlags(previousFlags);
        var isLive = FileRow.IsLiveFlags(newFlags);
        var wasLiveFile = wasLive && (previousFlags & RowFlags.Directory) == 0;
        var isLiveFile = isLive && (newFlags & RowFlags.Directory) == 0;
        if (isLive == wasLive && isLiveFile == wasLiveFile)
        {
            return;
        }

        ref var header = ref Block.Header;
        var (liveRowCount, liveFileCount) = BlockHeader.ReadLiveCounts(in header);
        if (isLive != wasLive)
        {
            liveRowCount = isLive ? liveRowCount + 1 : liveRowCount - 1;
        }

        if (isLiveFile != wasLiveFile)
        {
            liveFileCount = isLiveFile ? liveFileCount + 1 : liveFileCount - 1;
        }

        BlockHeader.WriteLiveCounts(ref header, liveRowCount, liveFileCount);
    }

    /// <summary>
    ///     A move whose name is unchanged writes only the parent row and leaves the descriptor
    ///     word untouched. A real rename (the name differs ordinally, so a case-only change counts)
    ///     interns the new spelling, sets the parent, and only then publishes the new name
    ///     identifier and the flags as one atomic descriptor-word store. Peers that share the old
    ///     spelling keep it, because entries are immutable. That ordering plus the single store is
    ///     the format's guarantee that a concurrent reader sees the old name or the new one.
    /// </summary>
    /// <param name="rowIndex">Zero-based row slot to rename or move.</param>
    /// <param name="name">New name, or the current name for a parent-only move.</param>
    /// <param name="parentRow">New parent-row index.</param>
    /// <returns>
    ///     <see cref="WriteRefusal.None" /> when the update fits; otherwise the full region, with nothing written
    ///     (delta room is checked before the new spelling is interned).
    /// </returns>
    public WriteRefusal TryRenameRow(uint rowIndex, ReadOnlySpan<char> name, uint parentRow)
    {
        using var access = Block.TakeAccess();
        if (rowIndex >= Block.SlotCapacity)
        {
            return WriteRefusal.Slots;
        }

        var currentName = NamePool.ReadRowName(Block, rowIndex);
        ref var row = ref Block.Rows[(int)rowIndex];
        var previousParentRow = row.ParentRow;
        var wasDeleted = row.IsDeleted;
        if (currentName.EqualsOrdinal(name))
        {
            row.ParentRow = parentRow;
            RelinkDeletedRow(rowIndex, wasDeleted, previousParentRow, parentRow);
            return WriteRefusal.None;
        }

        // A spelling that differs ordinally never shares the current identifier, so a nonempty one needs a delta entry.
        if (DeltaIsFull && !name.IsEmpty)
        {
            return WriteRefusal.Delta;
        }

        var internRefusal = NamePool.TryGetOrAdd(Block, name, out var nameId);
        if (internRefusal != WriteRefusal.None)
        {
            return internRefusal;
        }

        var previousDescriptor = FileRow.ReadDescriptorWord(in row);
        PublishPosting(rowIndex, FileRow.DescriptorNameId(previousDescriptor), nameId);

        var flags = FileRow.DescriptorFlags(previousDescriptor);
        row.ParentRow = parentRow;
        RelinkDeletedRow(rowIndex, wasDeleted, previousParentRow, parentRow);
        FileRow.WriteDescriptorWord(ref row, nameId, flags);
        return WriteRefusal.None;
    }

    /// <summary>
    ///     Keeps the block's deleted-child links consistent across a parent change. Only a deleted
    ///     row is linked, and only a create, delete, or detach changes whether a row is deleted;
    ///     the journal never renames a deleted row, but a direct writer call can, so the relink is
    ///     unconditional rather than assumed away.
    /// </summary>
    void RelinkDeletedRow(uint rowIndex, bool wasDeleted, uint previousParentRow, uint parentRow)
    {
        if (!wasDeleted || previousParentRow == parentRow || Block._deletedChildren is not { } links)
        {
            return;
        }

        links.RemoveDeletedRow(rowIndex, previousParentRow);
        links.AddDeletedRow(rowIndex, parentRow);
    }

    /// <summary>
    ///     Points a row at <see cref="BlockLayout.DetachedParentRow" />: its parent could not be verified, so it is
    ///     nobody's child and its path is its bare name. The parent column is a plain 32-bit field, so the store
    ///     is atomic by itself and leaves the descriptor word alone.
    /// </summary>
    /// <param name="rowIndex">Zero-based row slot to detach.</param>
    /// <returns><see cref="WriteRefusal.Slots" /> when the index is past the slot capacity; otherwise <see cref="WriteRefusal.None" />.</returns>
    public WriteRefusal DetachRow(uint rowIndex)
    {
        using var access = Block.TakeAccess();
        if (rowIndex >= Block.SlotCapacity)
        {
            return WriteRefusal.Slots;
        }

        ref var row = ref Block.Rows[(int)rowIndex];
        var previousParentRow = row.ParentRow;
        row.ParentRow = BlockLayout.DetachedParentRow;
        if (row.IsDeleted)
        {
            // The row's own deleted children stay linked under it: reusing its slot must still
            // find them. Only the link from its old parent is out of reach now.
            Block._deletedChildren?.RemoveDeletedRow(rowIndex, previousParentRow);
        }

        return WriteRefusal.None;
    }

    /// <summary>
    ///     Invalidates affected deleted descendant links when journal creation reuses an ancestor slot:
    ///     detaches any deleted row whose parent chain reaches <paramref name="ancestorRow" />
    ///     through deleted rows, so its path becomes its bare name, its parent is null, and subtree
    ///     queries exclude it. The work is proportional to those descendants, not to the block's
    ///     row count: <see cref="DeletedChildLinks" /> indexes deleted rows by parent once per
    ///     block and every writer mutation keeps the index current, so a create on a fresh slot or
    ///     on an all-live index costs one lookup. A deleted row whose chain reaches the slot only
    ///     through a live row keeps its parent; a live row that names a deleted slot as its parent is
    ///     a shape only a corrupt image or journal produces, and one that names a never-written slot
    ///     needs nothing here because readers already treat that link as broken.
    /// </summary>
    public void InvalidateDeletedDescendants(uint ancestorRow)
    {
        using var access = Block.TakeAccess();
        if (ancestorRow >= Block.RowCount)
        {
            return;
        }

        var links = Block._deletedChildren ??= DeletedChildLinks.Build(Block);
        links.DetachDescendants(Block, ancestorRow);
    }

    /// <summary>Marks the block stale because an update could not fit its reserved capacity.</summary>
    public void MarkCapacityExhausted()
    {
        using var access = Block.TakeAccess();
        Block.SetFlags(BlockFlags.CapacityExhausted);
    }

    /// <summary>Stores the journal checkpoint from which this completed block can be watched.</summary>
    /// <param name="cursor">Current USN journal cursor.</param>
    public void SetJournalCursor(UsnJournalCursor cursor)
    {
        using var access = Block.TakeAccess();
        ref var header = ref Block.Header;
        header.UsnJournalIdentifier = cursor.JournalIdentifier;
        header.UsnNextUsn = cursor.NextUsn;
    }

    /// <summary>Stores the walk producer's count of subtrees it could not enter, so a warm start reports it.</summary>
    /// <param name="count">The walk's access-denied subtree count.</param>
    public void SetAccessDeniedSubtreeCount(uint count)
    {
        using var access = Block.TakeAccess();
        Block.Header.AccessDeniedSubtreeCount = count;
    }

    /// <summary>Increments and returns the block's mutation generation.</summary>
    /// <returns>The incremented generation.</returns>
    public ulong BumpGeneration()
    {
        using var access = Block.TakeAccess();
        var next = Block.Generation + 1;
        Block.PublishGeneration(next);
        return next;
    }

    /// <summary>
    ///     Raises the generation of a replacement block above the superseded block's, so a root's
    ///     generation never repeats across a rescan. A generation already higher is kept.
    /// </summary>
    /// <param name="supersededGeneration">The generation of the block this one replaces.</param>
    public void AdvanceGenerationPast(ulong supersededGeneration)
    {
        using var access = Block.TakeAccess();
        Block.PublishGeneration(Math.Max(Block.Generation, supersededGeneration + 1));
    }

    /// <summary>
    ///     Builds the posting base from every row, stamps the scan timestamp, flushes, commits the file and sets the
    ///     complete flag last, so the flag never reaches the disk before the data
    ///     (<see cref="BlockFile.FlushThenMarkComplete" />, which leaves a flushed section opened by name for its creator
    ///     to mark). Cumulative bytes flushed go to
    ///     <paramref name="rangeFlushed" /> after each range when it is not null. A block created delete-on-close is not
    ///     flushed: nothing reads it back from disk. A producer that dies, a build that is cancelled or a flush that
    ///     fails before the flag is set leaves a block that validation rejects.
    /// </summary>
    /// <param name="scanTimestampUtc">UTC time at which production completed.</param>
    /// <param name="rangeFlushed">Optional callback receiving cumulative bytes flushed so far after each range.</param>
    /// <param name="postingBuildProgress">Optional callback invoked as the posting build advances, so a host can report progress.</param>
    /// <param name="buildPostings">False for a block a producer is about to discard and re-run, which skips the posting build it would never read.</param>
    /// <param name="cancellationToken">Observed every 4096 rows while the postings are built; cancelling leaves the block incomplete.</param>
    public void Complete(DateTime scanTimestampUtc, Action<long>? rangeFlushed,
        Action? postingBuildProgress = null, bool buildPostings = true, CancellationToken cancellationToken = default)
    {
        using var access = Block.TakeAccess();
        Hooks._completeAccessTaken?.Invoke();
        ref var header = ref Block.Header;
        // A block completed before is incomplete again while its postings are rebuilt.
        header.Flags &= ~BlockFlags.Complete;
        if (buildPostings)
        {
            PostingBuilder.Build(Block, postingBuildProgress, cancellationToken);
        }

        header.ScanTimestampTicks = scanTimestampUtc.Ticks;
        if (Block.Generation == 0)
        {
            Block.PublishGeneration(1);
        }

        if (Block.FlushesOnCompletion)
        {
            Block.FlushThenMarkComplete(rangeFlushed);
        }
        else
        {
            // A delete-on-close block is never read back from disk: every mapping of its file shares the page cache.
            Block.SetFlags(BlockFlags.Complete);
        }
    }

    /// <summary>
    ///     Appends the posting for a row whose name identifier is about to change to a nonzero value, before the row's
    ///     descriptor word is stored, so a descriptor naming a name always has an association. Nothing is appended before
    ///     the posting base exists, because the base build covers every row, or when the name is unchanged, because the
    ///     earlier association still holds. The caller has already checked <see cref="DeltaIsFull" />, so the append
    ///     cannot fail; the single writer holds the root's write gate. Callers reach this only from members already
    ///     holding an access scope.
    /// </summary>
    void PublishPosting(uint rowIndex, uint previousNameId, uint nameId)
    {
        if (nameId == 0 || nameId == previousNameId || !Block.PostingsBuilt)
        {
            return;
        }

        Hooks._beforePostingAppend?.Invoke(rowIndex);
        if (!Block.TryAppendDelta(rowIndex, nameId))
        {
            throw new InvalidOperationException("The posting delta filled after its room was checked.");
        }
    }

    /// <summary>True when the posting base exists and every delta entry is used, so a name change cannot be recorded.</summary>
    bool DeltaIsFull => Block.PostingsBuilt && Block.DeltaEntryCount >= Block.DeltaCapacity;

    /// <summary>
    ///     True when moving a row from <paramref name="previousNameId" /> to <paramref name="name" /> needs a delta
    ///     entry and none is left: the delta is full, the name is not empty, and it is not the spelling the row
    ///     already holds.
    /// </summary>
    bool DeltaLacksRoomFor(ReadOnlySpan<char> name, uint previousNameId)
    {
        return DeltaIsFull && !name.IsEmpty &&
               (!NamePool.TryFindOrdinal(Block, name, out var existingNameId) || existingNameId != previousNameId);
    }
}
