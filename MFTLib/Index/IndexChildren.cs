using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace MFTLib.Index;

static class IndexChildren
{
    /// <summary>
    ///     Direct live children only. A tombstoned row is excluded here even though
    ///     the parent and path walks still pass through it. A row that is not a parent
    ///     has none: a child naming it is detached.
    /// </summary>
    internal static List<FileEntry> Get(PinnedRootBlock pinned, uint rowIndex, CancellationToken cancellationToken)
    {
        var children = new List<FileEntry>();
        if (rowIndex >= pinned.Block.Header.RowCount || !IndexNavigation.IsParentRow(in pinned.Block.Rows[(int)rowIndex]))
        {
            return children;
        }

        using var scan = RootRowScan.ForChildren(pinned, cancellationToken);
        RowScanCore.RunPush(scan, new ChildRowFilter(rowIndex), children);
        return children;
    }

    /// <summary>Direct live child filter (excluding self).</summary>
    readonly struct ChildRowFilter(uint parentRow) : IRowFilter<EmptyMatch>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [SuppressMessage("Roslynator", "RCS1242",
            Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
        public bool TryMatch(in FileRow row, uint rowIndex, out EmptyMatch match)
        {
            match = default;
            return row.IsLive && row.ParentRow == parentRow && rowIndex != parentRow;
        }
    }
}
