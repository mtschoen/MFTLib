using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace MFTLib.Index;

/// <summary>
///     Geometry of the link region, which holds every name of a file after its first: link rows, their
///     <see cref="LinkEntry" /> companions and a bucket directory keyed by record number, in that order after the name
///     byte pool. A link capacity of zero, which every walk block has, is a block with no link region. See
///     <c>docs/index-format.md</c>, "Link region".
/// </summary>
static class LinkLayout
{
    /// <summary>
    ///     The row index of the first link row. Record slots stay below it, so the index alone says which region a row
    ///     is in, and growing the record region never renumbers a link row.
    /// </summary>
    internal const uint FirstRowIndex = 0x80000000;

    /// <summary>The planned link capacity is one row per this many slots: a measured system volume used 20 percent of its records.</summary>
    const uint SlotsPerLinkRow = 5;

    /// <summary>Target number of link rows per bucket before rounding up to a power of two; a linked file averages eleven.</summary>
    const uint LinkRowsPerBucket = 8;

    /// <summary>Floor of the bucket directory of a block that has one: a page of heads.</summary>
    const uint MinimumBucketCount = BlockLayout.PageSize / sizeof(uint);

    /// <summary>Largest link capacity: every link row index stays below <see cref="BlockLayout.DetachedParentRow" />.</summary>
    internal const uint MaximumLinkCapacity = int.MaxValue - 1;

    /// <summary>Slots and link rows together, bounded so the posting rows, one word for each, stay an int-indexed span.</summary>
    internal const uint MaximumCombinedRows = int.MaxValue;

    /// <summary>Whether <paramref name="rowIndex" /> lies in the link region's index range, whatever the block's capacity.</summary>
    // FirstRowIndex is 0x80000000, the 32-bit sign bit, so a signed test avoids a four-byte immediate at every handle site.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsLinkRowIndex(uint rowIndex) => (int)rowIndex < 0;

    /// <summary>Plans link rows for a slot capacity: one per <see cref="SlotsPerLinkRow" /> slots, rounded up.</summary>
    internal static uint ComputeLinkCapacity(uint slotCapacity)
    {
        return (uint)(((ulong)slotCapacity + SlotsPerLinkRow - 1) / SlotsPerLinkRow);
    }

    const uint MinimumWatchGrowthCapacity = 4096;

    /// <summary>Plans accepted scan links plus 4,096 free rows or 25 percent, whichever is larger.</summary>
    internal static uint PlanScanCapacity(uint used, uint slotCapacity)
    {
        if (used == 0)
        {
            return 0;
        }

        checked
        {
            var proportional = (5UL * used + 3) / 4;
            var wanted = Math.Max((ulong)used + MinimumWatchGrowthCapacity, proportional);
            return (uint)Math.Min(wanted, LargestCapacityBeside(slotCapacity));
        }
    }

    /// <summary>The most link rows a block of <paramref name="slotCapacity" /> slots can have beside its record rows.</summary>
    internal static uint LargestCapacityBeside(uint slotCapacity)
    {
        return Math.Min(MaximumLinkCapacity, MaximumCombinedRows - Math.Min(slotCapacity, MaximumCombinedRows));
    }

    /// <summary>Doubles a link capacity, or plans one for a block that has none, clamped beside the record rows.</summary>
    internal static uint GrowCapacity(uint linkCapacity, uint slotCapacity)
    {
        var wanted = linkCapacity == 0 ? MinimumWatchGrowthCapacity : linkCapacity * 2UL;
        return (uint)Math.Min(wanted, LargestCapacityBeside(slotCapacity));
    }

    /// <summary>A power of two at or above <c>max(1024, ceil(links / 8))</c>, or zero for a block with no link region.</summary>
    internal static uint ComputeBucketCount(uint linkCapacity)
    {
        return linkCapacity == 0
            ? 0
            : BitOperations.RoundUpToPowerOf2(Math.Max(MinimumBucketCount,
                (uint)(((ulong)linkCapacity + LinkRowsPerBucket - 1) / LinkRowsPerBucket)));
    }

    /// <summary>Gets the page-aligned length of the link rows.</summary>
    internal static long RowRegionBytes(uint linkCapacity) =>
        BlockLayout.AlignUp((long)linkCapacity * BlockLayout.RowBytes, BlockLayout.PageSize);

    /// <summary>Gets the page-aligned length of the link entries, one per link row.</summary>
    internal static long EntryRegionBytes(uint linkCapacity) =>
        BlockLayout.AlignUp((long)linkCapacity * LinkEntry.Bytes, BlockLayout.PageSize);

    /// <summary>Gets the page-aligned length of the link bucket heads.</summary>
    internal static long BucketRegionBytes(uint linkCapacity) =>
        BlockLayout.AlignUp((long)ComputeBucketCount(linkCapacity) * sizeof(uint), BlockLayout.PageSize);

    /// <summary>Gets the page-aligned length of the whole link region.</summary>
    internal static long TotalBytes(uint linkCapacity) =>
        RowRegionBytes(linkCapacity) + EntryRegionBytes(linkCapacity) + BucketRegionBytes(linkCapacity);

    /// <summary>
    ///     The constant-cost link checks of a header: the capacity fits beside the record rows, the used rows fit the
    ///     capacity, and the free head is empty or names a used link row.
    /// </summary>
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "BlockHeader is explicit-layout and intentionally mutable for field-by-field disk mapping; the in-parameter signature is spec-mandated.")]
    internal static bool HasConsistentCursors(in BlockHeader header)
    {
        return header.LinkCapacity <= LargestCapacityBeside(header.SlotCapacity) &&
               header.LinkRowCount <= header.LinkCapacity &&
               (header.FreeLinkRow == 0 || (IsLinkRowIndex(header.FreeLinkRow) &&
                                            header.FreeLinkRow - FirstRowIndex < header.LinkRowCount));
    }

    /// <summary>Whether every link row is used and none is free, so another link cannot be stored; never true without a link region.</summary>
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "BlockHeader is explicit-layout and intentionally mutable for field-by-field disk mapping; the in-parameter signature is spec-mandated.")]
    internal static bool IsExhausted(in BlockHeader header) =>
        header.LinkCapacity != 0 && header.LinkRowCount >= header.LinkCapacity && header.FreeLinkRow == 0;
}
