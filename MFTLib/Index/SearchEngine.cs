using System.Diagnostics.CodeAnalysis;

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
            if (RowPredicates.QueryNeedsOnlyFlags(query) && scan.Membership is null)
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
        if (!scan.HasCandidates && RowPredicates.QueryNeedsOnlyFlags(query) && scan.Membership is null)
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
        RowPredicates.RowColumnsMatch(in row, query) && names.Matches(in row);

}
