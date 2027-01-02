namespace MFTLib.Index;

/// <summary>
///     The link members of <see cref="BlockWriter" />: adding, finding and removing the names of a file after its first,
///     and the header state that makes a link change safe to repeat after a crash. A link row is addressed like any other
///     row, so rename, metadata, delete-pending, detach and <see cref="MarkTombstone" /> take its index too.
/// </summary>
sealed partial class BlockWriter
{
    int _openLinkChanges;

    /// <summary>Undo a name seen during an unpublished scan. It was never a deleted search result.</summary>
    internal void ForgetScannedName(uint rowIndex)
    {
        using var access = Block.TakeAccess();
        if (Block.Header.IsComplete || MarkTombstone(rowIndex) != WriteRefusal.None)
        {
            throw new InvalidOperationException("Cannot discard a scanned name.");
        }

        ref var row = ref Block.RowAt(rowIndex);
        var flags = LinkLayout.IsLinkRowIndex(rowIndex) ? RowFlags.Tombstone | RowFlags.HasOtherLinks : default;
        FileRow.WriteDescriptorWord(ref row, 0, flags);
    }

    /// <summary>Gets the crash note of the last hard-link journal record begun, or null when there is none.</summary>
    public LinkChangeNote? LinkChange
    {
        get
        {
            using var access = Block.TakeAccess();
            return LinkChangeNote.Decode(Block.Header.LinkChangeNote);
        }
    }

    /// <summary>
    ///     Finds the live row of a file that has a name in a directory, compared exactly: the record row first, then the
    ///     link rows. A delete-pending row holds its old path instead of its name, so it is never found.
    /// </summary>
    /// <param name="recordNumber">MFT record number of the file.</param>
    /// <param name="parentRow">Row index of the directory.</param>
    /// <param name="name">The name, compared by ordinal.</param>
    /// <param name="rowIndex">The row found, or zero.</param>
    /// <returns>true when the file has that name there.</returns>
    /// <exception cref="InvalidDataException">The link region or a name entry is corrupt.</exception>
    public bool TryFindFileRow(uint recordNumber, uint parentRow, ReadOnlySpan<char> name, out uint rowIndex)
    {
        using var access = Block.TakeAccess();
        rowIndex = 0;
        if (recordNumber >= Block.RowCount || !NamePool.TryFindOrdinal(Block, name, out var nameId))
        {
            return false;
        }

        if (IsLiveAs(recordNumber, parentRow, nameId))
        {
            rowIndex = recordNumber;
            return true;
        }

        var links = FileLinks(recordNumber, out var hasLinks);
        while (hasLinks)
        {
            if (IsLiveAs(links.Row, parentRow, nameId))
            {
                rowIndex = links.Row;
                return true;
            }

            hasLinks = links.MoveNextOf(recordNumber);
        }

        return false;
    }

    /// <summary>
    ///     Appends the link rows of a file, delete-pending ones included, to a list, so a caller can change or remove
    ///     them while it goes through it. The record row is not among them.
    /// </summary>
    /// <param name="recordNumber">MFT record number of the file.</param>
    /// <param name="rows">Receives the row indexes, newest link first.</param>
    /// <exception cref="InvalidDataException">The link region is corrupt.</exception>
    public void CollectLinkRows(uint recordNumber, List<uint> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        using var access = Block.TakeAccess();
        if (recordNumber >= Block.RowCount)
        {
            return;
        }

        var links = FileLinks(recordNumber, out var hasLinks);
        while (hasLinks)
        {
            rows.Add(links.Row);
            hasLinks = links.MoveNextOf(recordNumber);
        }
    }

    /// <summary>Sets or clears <see cref="RowFlags.RenamePending" /> on a row of either region.</summary>
    /// <param name="rowIndex">Record slot or used link row.</param>
    /// <param name="pending">Whether the row waits for the new name of a rename.</param>
    /// <returns><see cref="WriteRefusal.Slots" /> when the index is neither; otherwise <see cref="WriteRefusal.None" />.</returns>
    public WriteRefusal SetRenamePending(uint rowIndex, bool pending)
    {
        using var access = Block.TakeAccess();
        if (!Block.HoldsRow(rowIndex))
        {
            return WriteRefusal.Slots;
        }

        ReplaceFlag(ref Block.RowAt(rowIndex), RowFlags.RenamePending, pending);
        Hooks._stored?.Invoke();
        return WriteRefusal.None;
    }

    /// <summary>
    ///     Records that a hard-link journal record is about to be applied: the journal position first, then the note.
    ///     A crash between the two leaves a position whose record matches no note and whose change has not begun.
    /// </summary>
    /// <param name="position">The position a replay resumes from: the record itself.</param>
    /// <param name="note">The record and what it does.</param>
    public void NoteLinkChange(UsnJournalCursor position, LinkChangeNote note)
    {
        using var access = Block.TakeAccess();
        var stored = note.Encode();
        Volatile.WriteBarrier();
        SetJournalCursor(position);
        Volatile.Write(ref Block.Header.LinkChangeNote, stored);
        Volatile.WriteBarrier();
        Hooks._stored?.Invoke();
    }

    /// <summary>
    ///     Marks the block open for link changes under the running boot, on the disk before it returns, unless it already
    ///     is. Releasing the block clears the mark (<see cref="BlockFile.TryCloseCleanly" />).
    /// </summary>
    public void MarkOpenForThisBoot()
    {
        using var access = Block.TakeAccess();
        if (Block.Header.OpenBootIdentity != BootIdentity.Current)
        {
            Block.MarkOpenForThisBoot();
        }
    }

    /// <summary>Writes the whole block out and then clears the open mark, ending what <see cref="MarkOpenForThisBoot" /> began.</summary>
    public void MarkClosed()
    {
        using var access = Block.TakeAccess();
        Block.FlushThenMarkClosed();
    }

    /// <summary>
    ///     Deletes a link row: it keeps its name, parent and file for a handle that still reads it, leaves its bucket,
    ///     and joins the free chain. The record row loses its flag with the file's last link row. Nothing is promoted.
    ///     Removing a removed row changes nothing.
    /// </summary>
    WriteRefusal RemoveLinkRow(uint rowIndex)
    {
        if (!Block.HoldsRow(rowIndex))
        {
            return WriteRefusal.Slots;
        }

        if ((Block.RowAt(rowIndex).Flags & RowFlags.Tombstone) != 0)
        {
            return WriteRefusal.None;
        }

        ref var entry = ref LinkEntryOf(rowIndex);
        var recordNumber = entry.FileRecordNumber;
        var previous = FindPredecessor(rowIndex, recordNumber, out var hasOtherLinkRows);
        BeginLinkChange();
        try
        {
            // The only step that can refuse or throw, and it does so before it changes anything.
            var refusal = AddRowFlags(rowIndex, RowFlags.Tombstone, ReadOnlySpan<char>.Empty);
            if (refusal != WriteRefusal.None)
            {
                return refusal;
            }

            ref var link = ref previous == 0
                ? ref Block.LinkBuckets[Block.LinkBucketOf(recordNumber)]
                : ref LinkEntryOf(previous).Next;
            Volatile.Write(ref link, entry.Next);
            Hooks._stored?.Invoke();
            if (!hasOtherLinkRows)
            {
                MarkRecordRow(recordNumber, hasLinks: false);
                Hooks._stored?.Invoke();
            }

            entry.Next = Block.FreeLinkRow;
            Hooks._stored?.Invoke();
            Block.PublishFreeLinkRow(rowIndex);
            Hooks._stored?.Invoke();
            return WriteRefusal.None;
        }
        finally
        {
            EndLinkChange();
        }
    }

    /// <summary>The row before <paramref name="rowIndex" /> in its bucket, or zero when the bucket head names it.</summary>
    uint FindPredecessor(uint rowIndex, uint recordNumber, out bool hasOtherLinkRows)
    {
        hasOtherLinkRows = false;
        uint? predecessor = null;
        var walk = new LinkBucketWalk(Block, recordNumber);
        while (!(hasOtherLinkRows && predecessor.HasValue) && walk.MoveNextOf(recordNumber))
        {
            if (walk.Row == rowIndex)
            {
                predecessor = walk.Previous;
            }
            else
            {
                hasOtherLinkRows = true;
            }
        }

        return predecessor ?? throw Block.CorruptLinks($"row {rowIndex} is missing from the chain of record {recordNumber}");
    }

    /// <summary>
    ///     Starts a walk over a file's link rows, standing on the first. A record row without the flag costs one bit test
    ///     and reads no chain; one whose flag names no row is corrupt.
    /// </summary>
    LinkBucketWalk FileLinks(uint recordNumber, out bool hasLinks)
    {
        hasLinks = false;
        if ((Block.RowAt(recordNumber).Flags & RowFlags.HasOtherLinks) == 0)
        {
            return default;
        }

        var walk = new LinkBucketWalk(Block, recordNumber);
        hasLinks = walk.MoveNextOf(recordNumber);
        return hasLinks
            ? walk
            : throw Block.CorruptLinks($"record {recordNumber} is flagged as linked but has no link row");
    }

    /// <summary>Whether a linked file has a live name besides the one <paramref name="rowIndex" /> holds.</summary>
    bool HasOtherLiveName(uint rowIndex)
    {
        var recordNumber = LinkLayout.IsLinkRowIndex(rowIndex) ? LinkEntryOf(rowIndex).FileRecordNumber : rowIndex;
        return (recordNumber != rowIndex && Block.RowAt(recordNumber).IsLive) ||
               HasOtherLiveLinkRow(recordNumber, rowIndex);
    }

    bool HasOtherLiveLinkRow(uint recordNumber, uint rowIndex)
    {
        var links = FileLinks(recordNumber, out var hasLinks);
        while (hasLinks)
        {
            if (links.Row != rowIndex && Block.RowAt(links.Row).IsLive)
            {
                return true;
            }

            hasLinks = links.MoveNextOf(recordNumber);
        }

        return false;
    }

    bool IsLiveAs(uint rowIndex, uint parentRow, uint nameId)
    {
        ref readonly var row = ref Block.RowAt(rowIndex);
        return row.IsLive && row.ParentRow == parentRow && row.NameId == nameId;
    }

    void MarkRecordRow(uint recordNumber, bool hasLinks) =>
        ReplaceFlag(ref Block.RowAt(recordNumber), RowFlags.HasOtherLinks, hasLinks);

    static void ReplaceFlag(ref FileRow row, RowFlags flag, bool isSet)
    {
        var descriptor = FileRow.ReadDescriptorWord(in row);
        var flags = FileRow.DescriptorFlags(descriptor);
        var updated = isSet ? flags | flag : flags & ~flag;
        if (updated != flags)
        {
            FileRow.WriteDescriptorWord(ref row, FileRow.DescriptorNameId(descriptor), updated);
        }
    }

    ref LinkEntry LinkEntryOf(uint rowIndex) =>
        ref Block.LinkEntries[(int)(rowIndex - LinkLayout.FirstRowIndex)];

    /// <summary>
    ///     Brackets the stores of one link change. A process killed between the two leaves the header saying so, and the
    ///     next open rejects the block instead of trusting a half-linked chain. Removing a link row nests the bracket of
    ///     deleting its name.
    /// </summary>
    void BeginLinkChange()
    {
        if (_openLinkChanges++ == 0)
        {
            Volatile.Write(ref Block.Header.LinkChangeInProgress, 1);
            Volatile.WriteBarrier();
            Hooks._stored?.Invoke();
        }
    }

    void EndLinkChange()
    {
        if (--_openLinkChanges == 0)
        {
            Volatile.Write(ref Block.Header.LinkChangeInProgress, 0);
            Hooks._stored?.Invoke();
        }
    }
}
