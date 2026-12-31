using System.Runtime.CompilerServices;

namespace MFTLib.Index;

/// <summary>
///     The link region and the row accessors that span both row regions. A row index below
///     <see cref="LinkLayout.FirstRowIndex" /> is a record slot and one at or above it a link row, so every read by row
///     index goes through <see cref="RowAt" />, <see cref="FileSequenceAt" /> or <see cref="IncarnationAt" />. The used
///     count and the free head are tracked here and published to the header, never read back from it.
/// </summary>
sealed unsafe partial class BlockFile
{
    readonly long _linkRowRegionOffset;
    readonly long _linkEntryRegionOffset;
    readonly long _linkBucketRegionOffset;
    uint _linkRowCount;
    uint _freeLinkRow;

    /// <summary>Link row capacity from the validated layout; zero for a block with no link region.</summary>
    internal uint LinkCapacity { get; }

    /// <summary>Link bucket heads, derived from <see cref="LinkCapacity" />.</summary>
    internal uint LinkBucketCount { get; }

    /// <summary>Highest used link row plus one, removed rows included, as this block's writers have published it.</summary>
    internal uint LinkRowCount => Volatile.Read(ref _linkRowCount);

    /// <summary>The row index of the newest removed link row, whose slot the next link takes; zero when none is free.</summary>
    internal uint FreeLinkRow => _freeLinkRow;

    /// <summary>The whole link row region, <see cref="LinkCapacity" /> rows long. Element <c>i</c> is row <see cref="LinkLayout.FirstRowIndex" /> plus <c>i</c>.</summary>
    internal Span<FileRow> LinkRows
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new Span<FileRow>(_base + _linkRowRegionOffset, (int)LinkCapacity);
        }
    }

    /// <summary>The link entries, one per link row.</summary>
    internal Span<LinkEntry> LinkEntries
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new Span<LinkEntry>(_base + _linkEntryRegionOffset, (int)LinkCapacity);
        }
    }

    /// <summary>The link bucket heads: the row index of the newest link row of each bucket, or zero.</summary>
    internal Span<uint> LinkBuckets
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new Span<uint>(_base + _linkBucketRegionOffset, (int)LinkBucketCount);
        }
    }

    /// <summary>
    ///     The row at an index of either region. A record slot costs the one comparison its bounds check needs anyway;
    ///     only an index past the slots reaches the link region.
    /// </summary>
    /// <exception cref="IndexOutOfRangeException">The index is past the capacity of its region.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref FileRow RowAt(uint rowIndex)
    {
        if (rowIndex < SlotCapacity)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return ref ((FileRow*)(_base + BlockLayout.RowRegionOffset))[rowIndex];
        }

        return ref LinkRowAt(rowIndex);
    }

    /// <summary>The NTFS sequence number of the file a row names, for an index of either region.</summary>
    /// <exception cref="IndexOutOfRangeException">The index is past the capacity of its region.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ushort FileSequenceAt(uint rowIndex)
    {
        return rowIndex < SlotCapacity
            ? SequenceNumberAtSlot(rowIndex)
            : LinkEntryAt(rowIndex).FileSequenceNumber;
    }

    /// <summary>
    ///     What tells one occupant of a row slot from the next: the file's sequence number for a record slot, which NTFS
    ///     changes when it reuses the record, and the slot reuse counter for a link row.
    /// </summary>
    /// <exception cref="IndexOutOfRangeException">The index is past the capacity of its region.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint IncarnationAt(uint rowIndex)
    {
        return rowIndex < SlotCapacity
            ? SequenceNumberAtSlot(rowIndex)
            : LinkEntryAt(rowIndex).ReuseCounter;
    }

    /// <summary>
    ///     The file a used link row names and the reuse counter of its slot. The record number and the counter are one
    ///     aligned word, read at once and after the sequence number. A writer reusing the slot raises the counter before it
    ///     stores either number, so a caller that finds the counter it expects holds that occupant's numbers.
    /// </summary>
    /// <exception cref="IndexOutOfRangeException">The index is past the capacity of the link region.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint LinkIdentityAt(uint rowIndex, out uint reuseCounter, out ushort fileSequenceNumber)
    {
        ref var entry = ref LinkEntries[LinkOrdinal(rowIndex)];
        fileSequenceNumber = Volatile.Read(ref entry.FileSequenceNumber);
        var word = Volatile.Read(ref Unsafe.As<uint, ulong>(ref entry.FileRecordNumber));
        reuseCounter = (uint)(word >> 32);
        return (uint)word;
    }

    /// <summary>Whether a row index can be written in place: a record slot, or a link row already in use.</summary>
    internal bool HoldsRow(uint rowIndex) => rowIndex < SlotCapacity || IsUsedLinkRow(rowIndex);

    /// <summary>Whether a row index was published: a record row below <see cref="RowCount" />, or a used link row.</summary>
    internal bool IsPublishedRow(uint rowIndex) => rowIndex < RowCount || IsUsedLinkRow(rowIndex);

    /// <summary>Whether a row index names a link row below <see cref="LinkRowCount" />, removed or not.</summary>
    internal bool IsUsedLinkRow(uint rowIndex) =>
        LinkLayout.IsLinkRowIndex(rowIndex) && rowIndex - LinkLayout.FirstRowIndex < LinkRowCount;

    /// <summary>The bucket of a file's link rows. Only a block with a link region has buckets.</summary>
    internal int LinkBucketOf(uint fileRecordNumber) => (int)(fileRecordNumber & (LinkBucketCount - 1));

    /// <summary>Records a new used link row count and publishes it to the header.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count" /> exceeds <see cref="LinkCapacity" />.</exception>
    internal void PublishLinkRowCount(uint count)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, LinkCapacity);
        Volatile.Write(ref _linkRowCount, count);
        Header.LinkRowCount = count;
    }

    /// <summary>Records the newest free link row, or zero, and publishes it to the header.</summary>
    internal void PublishFreeLinkRow(uint rowIndex)
    {
        _freeLinkRow = rowIndex;
        Header.FreeLinkRow = rowIndex;
    }

    /// <summary>Links every live link row of a freshly copied region into the buckets of this block's own bucket count.</summary>
    internal void RebuildLinkBuckets(uint linkRowCount)
    {
        var rows = LinkRows;
        var entries = LinkEntries;
        var buckets = LinkBuckets;
        for (var ordinal = 0; ordinal < linkRowCount; ordinal++)
        {
            // A removed row's Next belongs to the free chain, which does not depend on the buckets.
            if ((rows[ordinal].Flags & RowFlags.Tombstone) == 0)
            {
                ref var head = ref buckets[LinkBucketOf(entries[ordinal].FileRecordNumber)];
                entries[ordinal].Next = head;
                head = LinkLayout.FirstRowIndex + (uint)ordinal;
            }
        }
    }

    /// <summary>Reports a corrupt link region through <see cref="Diagnostics" /> and returns the exception to throw.</summary>
    internal InvalidDataException CorruptLinks(string failure)
    {
        var message = $"Block file '{Path}' has a corrupt link region: {failure}.";
        DiagnosticsReport.Send(Diagnostics, message);
        return new InvalidDataException(message);
    }

    // Kept out of line so the record path of every caller stays as small as an indexer.
    [MethodImpl(MethodImplOptions.NoInlining)]
    ref FileRow LinkRowAt(uint rowIndex) => ref LinkRows[LinkOrdinal(rowIndex)];

    [MethodImpl(MethodImplOptions.NoInlining)]
    LinkEntry LinkEntryAt(uint rowIndex) => LinkEntries[LinkOrdinal(rowIndex)];

    // An index between the slots and the link region wraps to a negative ordinal, which the span refuses.
    static int LinkOrdinal(uint rowIndex) => unchecked((int)(rowIndex - LinkLayout.FirstRowIndex));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    ushort SequenceNumberAtSlot(uint rowIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return ((ushort*)(_base + _sequenceRegionOffset))[rowIndex];
    }

    void AdoptLinkCursors(BlockHeader published)
    {
        Volatile.Write(ref _linkRowCount, published.LinkRowCount);
        _freeLinkRow = published.FreeLinkRow;
    }
}
