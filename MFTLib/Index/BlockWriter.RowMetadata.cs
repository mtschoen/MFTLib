namespace MFTLib.Index;

/// <summary>
///     The row-metadata members of <see cref="BlockWriter" />: the journal's reads and updates of an existing row's
///     flags, attributes and scanned observations, each holding the block's access scope.
/// </summary>
sealed partial class BlockWriter
{
    /// <summary>
    ///     Reads a row's state flags as part of the atomic descriptor word, inside an access scope.
    ///     An index that is neither a record slot nor a used link row reads as <see cref="RowFlags.None" />.
    /// </summary>
    /// <param name="rowIndex">Row index to read.</param>
    /// <returns>The row's flags.</returns>
    public RowFlags ReadRowFlags(uint rowIndex)
    {
        using var access = Block.TakeAccess();
        if (!Block.HoldsRow(rowIndex))
        {
            return RowFlags.None;
        }

        return FileRow.DescriptorFlags(FileRow.ReadDescriptorWord(in Block.RowAt(rowIndex)));
    }

    /// <summary>
    ///     Marks an allocated row deleted while retaining its name for change reporting. A link row also leaves its
    ///     file's chain and its slot becomes free for the next link; a record row keeps its slot and its link rows. When completing a
    ///     <see cref="RowFlags.DeletePending" /> row, restores the bare file name from the last segment of the
    ///     stored pre-move path.
    /// </summary>
    /// <param name="rowIndex">Record slot or used link row to mark.</param>
    /// <returns>
    ///     <see cref="WriteRefusal.None" /> when the row is marked; otherwise the refusal, with the row unchanged:
    ///     a past-the-end index, or a delete-pending row whose restored bare name cannot be stored or cannot take
    ///     its posting (<see cref="WriteRefusal.Delta" />). A restored name gets a delta entry like a rename.
    /// </returns>
    public WriteRefusal MarkTombstone(uint rowIndex)
    {
        using var access = Block.TakeAccess();
        return LinkLayout.IsLinkRowIndex(rowIndex)
            ? RemoveLinkRow(rowIndex)
            : AddRowFlags(rowIndex, RowFlags.Tombstone, ReadOnlySpan<char>.Empty);
    }

    /// <summary>
    ///     Marks an allocated row delete-pending so it is hidden from queries like a tombstone while storing its
    ///     full pre-move path in the name column for the later delete record that completes the tombstone. A row
    ///     becomes delete-pending only when <paramref name="preMovePath" /> is interned into the name column;
    ///     if interning fails, or the posting delta has no room for the path's association (the full path is posted
    ///     like any name), the transition is refused without changing the row.
    /// </summary>
    /// <param name="rowIndex">Zero-based row slot to mark.</param>
    /// <param name="preMovePath">The row's full path before the delete-pending rename.</param>
    /// <returns><see cref="WriteRefusal.None" /> when the pre-move path was interned and the row was marked delete-pending; otherwise the refusal.</returns>
    public WriteRefusal MarkDeletePending(uint rowIndex, ReadOnlySpan<char> preMovePath)
    {
        using var access = Block.TakeAccess();
        return AddRowFlags(rowIndex, RowFlags.DeletePending, preMovePath);
    }

    /// <summary>Marks a directory whose subtree was skipped after an access denial.</summary>
    /// <param name="rowIndex">Zero-based directory row slot to mark.</param>
    /// <returns><see cref="WriteRefusal.Slots" /> when the index is past the slot capacity; otherwise <see cref="WriteRefusal.None" />.</returns>
    public WriteRefusal MarkSubtreeSkipped(uint rowIndex)
    {
        using var access = Block.TakeAccess();
        return AddRowFlags(rowIndex, RowFlags.SubtreeSkipped, ReadOnlySpan<char>.Empty);
    }

    /// <summary>
    ///     Applies a journal event's metadata to a live row without touching its parent or name:
    ///     the attribute word is replaced, and <paramref name="freshness" /> decides which scanned
    ///     observations survive. An invalidated observation is marked unknown through the descriptor
    ///     word before its column is zeroed, so a reader never sees a zero it was told to trust. A
    ///     row that is unused or deleted, or an index that names no row, is left untouched;
    ///     callers range-check the index first, because this member never refuses.
    /// </summary>
    /// <param name="rowIndex">Zero-based row slot to update.</param>
    /// <param name="attributes">Journal attributes. The writer derives the directory bit from the stored row kind and preserves all other bits.</param>
    /// <param name="freshness">Which of the row's observations the event invalidates.</param>
    /// <returns>true when any column or flag changed.</returns>
    public bool UpdateRowMetadata(uint rowIndex, uint attributes, RowFreshness freshness)
    {
        using var access = Block.TakeAccess();
        if (!Block.HoldsRow(rowIndex))
        {
            return false;
        }

        ref var row = ref Block.RowAt(rowIndex);
        Hooks._rowCaptured?.Invoke();
        var descriptor = FileRow.ReadDescriptorWord(in row);
        var flags = FileRow.DescriptorFlags(descriptor);
        if (!FileRow.IsLiveFlags(flags))
        {
            return false;
        }

        var invalidatesLastWrite = freshness != RowFreshness.Unchanged;
        var invalidatesSize = freshness == RowFreshness.ContentInvalidated;
        var updatedFlags = flags;
        if (invalidatesLastWrite)
        {
            updatedFlags |= RowFlags.LastWriteTimeUnknown;
        }

        if (invalidatesSize)
        {
            updatedFlags |= RowFlags.SizeUnknown;
        }

        var changed = updatedFlags != flags;
        if (changed)
        {
            FileRow.WriteDescriptorWord(ref row, FileRow.DescriptorNameId(descriptor), updatedFlags);
            Hooks._stored?.Invoke();
        }

        if (invalidatesLastWrite && row.ModifiedTicks != 0)
        {
            row.ModifiedTicks = 0;
            changed = true;
            Hooks._stored?.Invoke();
        }

        if (invalidatesSize && row.Size != 0)
        {
            row.Size = 0;
            changed = true;
            Hooks._stored?.Invoke();
        }

        var projectedAttributes = FileRow.ProjectAttributes(attributes, flags);
        if (row.Attributes != projectedAttributes)
        {
            row.Attributes = projectedAttributes;
            changed = true;
            Hooks._stored?.Invoke();
        }

        return changed;
    }

    /// <summary>
    ///     Applies the data size an extension record carries to its already-scanned base row, under the rule the native
    ///     whole-result parse applies to its entries: the row was written, its sequence number matches, it is not a
    ///     directory and its size is still unknown. The size is stored before the descriptor word clears the flag.
    /// </summary>
    /// <returns>true when the size was applied.</returns>
    internal bool TryApplyScannedDataSize(uint rowIndex, ushort sequenceNumber, long size)
    {
        using var access = Block.TakeAccess();
        if (rowIndex >= Block.RowCount)
        {
            return false;
        }

        ref var row = ref Block.RowAt(rowIndex);
        var descriptor = FileRow.ReadDescriptorWord(in row);
        var flags = FileRow.DescriptorFlags(descriptor);
        if ((flags & RowFlags.InUse) == 0 ||
            (flags & (RowFlags.Directory | RowFlags.SizeUnknown)) != RowFlags.SizeUnknown ||
            Block.FileSequenceAt(rowIndex) != sequenceNumber)
        {
            return false;
        }

        row.Size = size;
        FileRow.WriteDescriptorWord(ref row, FileRow.DescriptorNameId(descriptor), flags & ~RowFlags.SizeUnknown);
        return true;
    }

    /// <summary>
    ///     Sets flag bits on a live row by rewriting the whole descriptor word. Touching the
    ///     flags field on its own would be a second independent store into the same word that a
    ///     rename publishes atomically, which is exactly the tear this layout exists to prevent.
    ///     Callers reach this only from members already holding an access scope.
    /// </summary>
    WriteRefusal AddRowFlags(uint rowIndex, RowFlags additionalFlags, ReadOnlySpan<char> replacementName)
    {
        if (!Block.HoldsRow(rowIndex))
        {
            return WriteRefusal.Slots;
        }

        ref var row = ref Block.RowAt(rowIndex);
        var descriptor = FileRow.ReadDescriptorWord(in row);
        var flags = FileRow.DescriptorFlags(descriptor);
        var previousNameId = FileRow.DescriptorNameId(descriptor);
        var nameId = previousNameId;
        if ((additionalFlags & RowFlags.DeletePending) != 0)
        {
            var refusal = ChangeName(replacementName, rowIndex, previousNameId, out nameId);
            if (refusal != WriteRefusal.None)
            {
                return refusal;
            }
        }
        else if ((additionalFlags & RowFlags.Tombstone) != 0 && (flags & RowFlags.DeletePending) != 0)
        {
            var lastSegment = IndexNavigation.LastPathSegmentString(NamePool.Read(Block, previousNameId));
            if (lastSegment.Length > 0)
            {
                var refusal = ChangeName(lastSegment, rowIndex, previousNameId, out nameId);
                if (refusal != WriteRefusal.None)
                {
                    return refusal;
                }
            }
        }

        var marksDeleted = (additionalFlags & FileRow.DeletedFlags) != 0;
        // A deleted name waits for no new one, and the store that deletes it says so.
        var updatedFlags = (flags | additionalFlags) &
            ((additionalFlags & RowFlags.Tombstone) != 0 ? ~RowFlags.DeletePending : ~RowFlags.None) &
            (marksDeleted ? ~RowFlags.RenamePending : ~RowFlags.None);
        // The counts and the row are two stores, so a linked file's are bracketed: a replay would count the name twice.
        var isLinked = marksDeleted && (flags & RowFlags.HasOtherLinks) != 0;
        var hasOtherLiveName = isLinked && HasOtherLiveName(rowIndex);
        if (isLinked)
        {
            BeginLinkChange();
        }

        AdjustLiveCounts(flags, updatedFlags, hasOtherLiveName);

        if (marksDeleted && (flags & FileRow.DeletedFlags) == 0)
        {
            Block._deletedChildren?.AddDeletedRow(rowIndex, row.ParentRow);
        }

        Hooks._stored?.Invoke();
        FileRow.WriteDescriptorWord(ref row,
            nameId,
            updatedFlags);
        Hooks._stored?.Invoke();
        if (isLinked)
        {
            EndLinkChange();
        }

        return WriteRefusal.None;
    }

    /// <summary>
    ///     Chooses the name identifier a row moves onto, the way a rename does: delta room is checked before the name
    ///     is interned, so a refusal writes nothing, and the posting is appended before the caller stores the
    ///     descriptor word, so a descriptor naming a name always has an association. As in a rename back to an old
    ///     spelling, a name the row held before gets another delta entry rather than a membership test.
    /// </summary>
    WriteRefusal ChangeName(ReadOnlySpan<char> name, uint rowIndex, uint previousNameId, out uint nameId)
    {
        nameId = previousNameId;
        if (DeltaLacksRoomFor(name, previousNameId))
        {
            return WriteRefusal.Delta;
        }

        var internRefusal = NamePool.TryGetOrAdd(Block, name, out nameId);
        if (internRefusal != WriteRefusal.None)
        {
            return internRefusal;
        }

        Hooks._stored?.Invoke();
        PublishPosting(rowIndex, previousNameId, nameId);
        return WriteRefusal.None;
    }
}
