namespace MFTLib.Index;

/// <summary>Adding a name to a file: a journal change checks the file's chain first, a scan's own add need not.</summary>
sealed partial class BlockWriter
{
    /// <summary>
    ///     Adds a name to a file that has a record row, live or deleted, and marks that row. The newest removed link row
    ///     is reused first, with its reuse counter raised, so an old handle to the slot never reads the new link. The
    ///     caller has checked that the file does not already have the name.
    /// </summary>
    /// <param name="recordNumber">MFT record number of the file.</param>
    /// <param name="name">The name to add.</param>
    /// <param name="columns">The link's parent directory, and the file's own attributes, size, times, flags and sequence number.</param>
    /// <param name="rowIndex">The index of the new row, or zero when it was refused.</param>
    /// <returns><see cref="WriteRefusal.None" />, or the full region with nothing changed.</returns>
    /// <exception cref="ArgumentException">
    ///     No producer wrote the file's record row, the columns describe a deleted name, or their sequence number differs
    ///     from the record row's.
    /// </exception>
    /// <exception cref="InvalidDataException">The link region is corrupt; nothing was changed.</exception>
    public WriteRefusal TryAddLinkRow(uint recordNumber, ReadOnlySpan<char> name, in RowColumns columns, out uint rowIndex)
    {
        using var access = Block.TakeAccess();
        return AddLinkRow(recordNumber, name, in columns, requireNoUnflaggedLinks: true, out rowIndex);
    }

    /// <summary>
    ///     <see cref="TryAddLinkRow" /> for a further name a scan read. A scan's link region starts empty and each add
    ///     flags its record row, so no link row can be there without the flag: the bucket walk that looks for one is
    ///     left out.
    /// </summary>
    internal WriteRefusal TryAddScannedLinkRow(uint recordNumber, ReadOnlySpan<char> name, in RowColumns columns)
    {
        using var access = Block.TakeAccess();
        return AddLinkRow(recordNumber, name, in columns, requireNoUnflaggedLinks: false, out _);
    }

    /// <summary>Shared publication path of both link adds; the caller holds the access scope.</summary>
    WriteRefusal AddLinkRow(uint recordNumber, ReadOnlySpan<char> name, in RowColumns columns,
        bool requireNoUnflaggedLinks, out uint rowIndex)
    {
        rowIndex = 0;
        if (recordNumber >= Block.SlotCapacity)
        {
            return WriteRefusal.Slots;
        }

        var recordRow = Block.RowAt(recordNumber);
        if (!recordRow.IsInUse)
        {
            throw new ArgumentException($"Record {recordNumber} has no row to add a link to.", nameof(recordNumber));
        }

        if (!FileRow.IsLiveFlags(columns.Flags))
        {
            throw new ArgumentException("Only a live name can be a link row.", nameof(columns));
        }

        var recordSequence = Block.FileSequenceAt(recordNumber);
        if (columns.SequenceNumber != recordSequence)
        {
            throw new ArgumentException(
                $"Link sequence {columns.SequenceNumber} does not match record {recordNumber} sequence {recordSequence}.",
                nameof(columns));
        }

        var candidate = ChooseLinkRow();
        if (candidate == 0)
        {
            return WriteRefusal.Links;
        }

        if (requireNoUnflaggedLinks)
        {
            RequireNoUnflaggedLinks(recordNumber, recordRow.Flags);
        }

        ref var row = ref Block.RowAt(candidate);
        var previousDescriptor = FileRow.ReadDescriptorWord(in row);
        var refusal = ChangeName(name, candidate, FileRow.DescriptorNameId(previousDescriptor), out var nameId);
        if (refusal != WriteRefusal.None)
        {
            return refusal;
        }

        // The walk can find damage, so it comes before the first store.
        var hasOtherLiveName = recordRow.IsLive || HasOtherLiveLinkRow(recordNumber, candidate);
        BeginLinkChange();
        ref var entry = ref LinkEntryOf(candidate);
        if (candidate == Block.FreeLinkRow)
        {
            // The counter goes first, so an old handle is refused from the first overwritten field on.
            Volatile.Write(ref entry.ReuseCounter, unchecked(entry.ReuseCounter + 1));
            Block.PublishFreeLinkRow(entry.Next);
        }

        ref var head = ref Block.LinkBuckets[Block.LinkBucketOf(recordNumber)];
        entry.FileRecordNumber = recordNumber;
        entry.FileSequenceNumber = columns.SequenceNumber;
        entry.Next = head;
        var previousFlags = FileRow.DescriptorFlags(previousDescriptor);
        var previousParentRow = row.ParentRow;
        StoreColumns(ref row, nameId, in columns, columns.Flags | RowFlags.HasOtherLinks);
        Hooks._stored?.Invoke();
        AdjustLiveCounts(previousFlags, columns.Flags, hasOtherLiveName);
        if (Block._deletedChildren is { } links)
        {
            RelinkRewrittenRow(links, candidate, previousFlags, previousParentRow, in columns);
        }

        if (!Block.IsUsedLinkRow(candidate))
        {
            Block.PublishLinkRowCount(Block.LinkRowCount + 1);
        }

        Hooks._stored?.Invoke();
        Volatile.Write(ref head, candidate);
        Hooks._stored?.Invoke();
        MarkRecordRow(recordNumber, hasLinks: true);
        Hooks._stored?.Invoke();
        EndLinkChange();
        rowIndex = candidate;
        return WriteRefusal.None;
    }

    /// <summary>The slot the next link takes: the newest removed row, else the first unused one, else zero.</summary>
    uint ChooseLinkRow()
    {
        var free = Block.FreeLinkRow;
        if (free == 0)
        {
            return Block.LinkRowCount < Block.LinkCapacity ? LinkLayout.FirstRowIndex + Block.LinkRowCount : 0;
        }

        return Block.IsUsedLinkRow(free) && (Block.RowAt(free).Flags & RowFlags.Tombstone) != 0
            ? free
            : throw Block.CorruptLinks($"the free chain leads to row {free}, which is not a removed link row");
    }

    /// <summary>A file about to get its first link row must have none in its bucket, or its flag was lost.</summary>
    void RequireNoUnflaggedLinks(uint recordNumber, RowFlags recordFlags)
    {
        if ((recordFlags & RowFlags.HasOtherLinks) == 0 &&
            new LinkBucketWalk(Block, recordNumber).MoveNextOf(recordNumber))
        {
            throw Block.CorruptLinks($"record {recordNumber} has link rows but is not flagged as linked");
        }
    }
}
