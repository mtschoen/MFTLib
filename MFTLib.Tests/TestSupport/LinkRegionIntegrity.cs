using MFTLib.Index;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     The full integrity pass over a block's link region. Only tests call it: open is constant-cost, and the writer
///     checks each chain it walks.
/// </summary>
static class LinkRegionIntegrity
{
    /// <summary>Returns null when every link invariant holds, otherwise the first failure.</summary>
    internal static string? Check(BlockFile block)
    {
        ArgumentNullException.ThrowIfNull(block);
        try
        {
            var linked = new HashSet<uint>();
            var files = new HashSet<uint>();
            for (var bucket = 0u; bucket < block.LinkBucketCount; bucket++)
            {
                var walk = new LinkBucketWalk(block, bucket);
                while (walk.MoveNext())
                {
                    linked.Add(walk.Row);
                    files.Add(walk.Entry.FileRecordNumber);
                }
            }

            return CheckFlags(block, files) ?? CheckRows(block, linked);
        }
        catch (InvalidDataException exception)
        {
            return exception.Message;
        }
    }

    static string? CheckFlags(BlockFile block, HashSet<uint> files)
    {
        for (var record = 0u; record < block.RowCount; record++)
        {
            var isFlagged = (block.RowAt(record).Flags & RowFlags.HasOtherLinks) != 0;
            if (isFlagged != files.Contains(record))
            {
                return isFlagged
                    ? $"record {record} is flagged as linked but has no link row"
                    : $"record {record} has link rows but is not flagged as linked";
            }
        }

        return files.Any(record => record >= block.RowCount) ? "a link row names a record past the row count" : null;
    }

    static string? CheckRows(BlockFile block, HashSet<uint> linked)
    {
        var free = new HashSet<uint>();
        for (var row = block.FreeLinkRow; row != 0; row = block.LinkEntries[(int)(row - LinkLayout.FirstRowIndex)].Next)
        {
            if (!block.IsUsedLinkRow(row) || !free.Add(row))
            {
                return $"the free chain leads to row {row}, unused or for the second time";
            }
        }

        for (var ordinal = 0u; ordinal < block.LinkRowCount; ordinal++)
        {
            var row = LinkLayout.FirstRowIndex + ordinal;
            var flags = block.RowAt(row).Flags;
            var isRemoved = (flags & RowFlags.Tombstone) != 0;
            if ((flags & RowFlags.HasOtherLinks) == 0)
            {
                return $"link row {row} lacks the linked flag";
            }

            if (isRemoved != free.Contains(row) || isRemoved == linked.Contains(row))
            {
                return $"link row {row} is on the wrong chain (removed: {isRemoved})";
            }
        }

        return null;
    }
}
