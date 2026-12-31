using System.Runtime.InteropServices;

namespace MFTLib.Index;

/// <summary>
///     The files one query over one root has already returned a row of, for <see cref="SearchQuery.OneRowPerFile" />.
///     A scan visits rows in ascending row order, so a file's record row claims the file before any of its link rows,
///     and a file whose first name was removed or does not match is claimed by one of its matching links.
///     It reads only the row index and the link entry, so it walks no chain and needs nothing from the writer beyond
///     the file record number every link entry holds. Used by one thread.
/// </summary>
sealed class FileClaims
{
    const int PageShift = 15;
    const uint PageMask = (1u << PageShift) - 1;

    readonly BlockFile _block;

    // One bit per record number, in pages allocated on first use: a query with few matches touches few pages.
    readonly ulong[]?[] _pages;

    FileClaims(BlockFile block)
    {
        _block = block;
        _pages = new ulong[]?[(int)(((ulong)block.SlotCapacity + PageMask) >> PageShift)];
    }

    /// <summary>
    ///     The claims a query's scan needs, or null when every row it returns is already a different file: the query
    ///     asks for every row, or the scan captured no link row, which holds for every walk block.
    /// </summary>
    internal static FileClaims? For(RootRowScan scan, SearchQuery query) =>
        query.OneRowPerFile && scan.LinkRowCount != 0 ? new FileClaims(scan.Pinned.Block) : null;

    /// <summary>Claims the file a row names; false when an earlier row already claimed it.</summary>
    internal bool TryClaim(uint rowIndex)
    {
        var recordNumber = LinkLayout.IsLinkRowIndex(rowIndex)
            ? _block.LinkEntries[(int)(rowIndex - LinkLayout.FirstRowIndex)].FileRecordNumber
            : rowIndex;
        var page = _pages[recordNumber >> PageShift] ??= new ulong[(1 << PageShift) / 64];
        ref var word = ref page[(recordNumber & PageMask) >> 6];
        var bit = 1UL << (int)(recordNumber & 63);
        if ((word & bit) != 0)
        {
            return false;
        }

        word |= bit;
        return true;
    }

    /// <summary>Removes, in place and keeping order, every entry whose file an earlier entry claimed.</summary>
    internal void RemoveClaimed(List<FileEntry> entries, ScanCheckpoint checkpoint)
    {
        var kept = 0;
        var span = CollectionsMarshal.AsSpan(entries);
        foreach (var entry in span)
        {
            checkpoint.Step();
            if (TryClaim(entry.RowIndex))
            {
                span[kept++] = entry;
            }
        }

        entries.RemoveRange(kept, entries.Count - kept);
    }
}
