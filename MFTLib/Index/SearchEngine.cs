using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace MFTLib.Index;

/// <summary>
///     Resolves matching name identifiers once, then either reads the candidate rows the posting regions name (an exact
///     name, see <c>SearchEngine.Exact.cs</c>) or scans row columns in parallel, and materializes the whole match set.
///     Callers page by slicing.
/// </summary>
static partial class SearchEngine
{
    internal static List<FileEntry> Search(PinnedRootBlock? pinned, SearchQuery query,
        uint? admittedViewRow, CancellationToken cancellationToken)
    {
        NameMatching.ThrowIfUndefined(query);
        cancellationToken.ThrowIfCancellationRequested();

        var subtree = SubtreeAnchor.Resolve(pinned, query);
        var results = new List<FileEntry>();
        if (pinned is { } root)
        {
            using var scan = RootRowScan.ForQuery(root, query, subtree, admittedViewRow, cancellationToken);
            if (QueryNeedsOnlyFlags(query) && scan.Membership is null)
            {
                var visibleFilter = new VisibleRowFilter(query.IncludeDeleted, query.IsDirectory.HasValue,
                    query.IsDirectory.GetValueOrDefault());
                RowScanCore.RunPush(scan, visibleFilter, results);
            }
            else
            {
                var filter = new QueryRowFilter(query, scan.Names, scan.Membership);
                RowScanCore.RunPush(scan, filter, results);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return results;
    }

    /// <summary>
    ///     The streaming half of <see cref="Search" />: the same rows in ascending row order, so the
    ///     entries produced are exactly the ones <see cref="Search" /> would return, without the list.
    ///     Single threaded where <see cref="Search" /> partitions: the caller pulls rows one at a
    ///     time, and the borrow <see cref="FileIndex.Enumerate" /> takes is what keeps the
    ///     pinned mapping mapped while it does.
    /// </summary>
    internal static IEnumerable<FileEntry> Enumerate(PinnedRootBlock? pinned, SearchQuery query,
        uint? admittedViewRow, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var subtree = SubtreeAnchor.Resolve(pinned, query);
        if (pinned is { } root)
        {
            using var scan = RootRowScan.ForQuery(root, query, subtree, admittedViewRow, cancellationToken);
            var cursor = 0u;
            var checkpoint = scan.CreateCheckpoint();
            while (TryPullNextEntry(scan, query, ref cursor, ref checkpoint, out var rowIndex))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return FileEntry.Create(root, rowIndex);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    static bool TryPullNextEntry(RootRowScan scan, SearchQuery query, ref uint cursor,
        ref ScanCheckpoint checkpoint, out uint rowIndex)
    {
        var rows = scan.Pinned.Block.Rows;
        var sink = new FirstEntrySink();
        bool found;
        if (!scan.HasCandidates && QueryNeedsOnlyFlags(query) && scan.Membership is null)
        {
            var filter = new VisibleRowFilter(query.IncludeDeleted, query.IsDirectory.HasValue,
                query.IsDirectory.GetValueOrDefault());
            found = RowScanCore.PullNext(scan, rows, ref cursor, ref filter, ref sink, ref checkpoint);
        }
        else
        {
            var filter = new QueryRowFilter(query, scan.Names, scan.Membership);
            found = RowScanCore.PullNext(scan, rows, ref cursor, ref filter, ref sink, ref checkpoint);
        }

        rowIndex = sink._rowIndex;
        return found;
    }

    /// <summary>
    ///     Applies the cheap column predicates first and the subtree walk last, because
    ///     <see cref="SubtreeMembership.Contains" /> climbs the parent column for every candidate it has not decided.
    /// </summary>
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping; the in-parameter signature is spec-mandated.")]
    internal static bool RowMatches(in FileRow row, NameQueryMatches names, SearchQuery query) =>
        RowColumnsMatch(in row, query) && names.Matches(in row);

    /// <summary>A row a query may return: in use, never delete-pending, and a tombstone only when deleted rows are included.</summary>
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool RowIsVisible(in FileRow row, bool includeDeleted) =>
        row.IsInUse && (row.Flags & RowFlags.DeletePending) == 0 && (includeDeleted || !row.IsDeleted);

    /// <summary>Whether a query has no name, size, date or subtree predicate, so the row flags decide every row.</summary>
    internal static bool QueryNeedsOnlyFlags(SearchQuery query) =>
        query.NamePattern is null && query.SizeMinimum is null && query.SizeMaximum is null &&
        query.LastWriteTimeMinimum is null && query.LastWriteTimeMaximum is null && query.Subtree is null;

    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
    internal static bool RowColumnsMatch(in FileRow row, SearchQuery query)
    {
        if (!RowIsVisible(in row, query.IncludeDeleted))
        {
            return false;
        }

        if (query.IsDirectory is { } wantDirectories && row.IsDirectory != wantDirectories)
        {
            return false;
        }

        if (query.SizeMinimum is { } minimumSize && (!row.SizeKnown || row.Size < minimumSize))
        {
            return false;
        }

        if (query.SizeMaximum is { } maximumSize && (!row.SizeKnown || row.Size > maximumSize))
        {
            return false;
        }

        return MatchesModifiedBounds(in row, query);
    }

    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping; the in-parameter signature is spec-mandated.")]
    static bool MatchesModifiedBounds(in FileRow row, SearchQuery query)
    {
        if (query.LastWriteTimeMinimum is null && query.LastWriteTimeMaximum is null)
        {
            return true;
        }

        // An unknown last-write time holds zero, which would satisfy any upper bound and fail any lower
        // bound by accident, so a bounded query excludes the row outright, as it does for an unknown size.
        if (!row.LastWriteTimeKnown)
        {
            return false;
        }

        if (query.LastWriteTimeMinimum is { } after && row.ModifiedTicks < after.Ticks)
        {
            return false;
        }

        return query.LastWriteTimeMaximum is not { } before || row.ModifiedTicks <= before.Ticks;
    }
}
