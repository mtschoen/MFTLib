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

            FileClaims.For(scan, query)?.RemoveClaimed(results, scan.CreateCheckpoint());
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
            var claims = FileClaims.For(scan, query);
            var cursor = 0u;
            var checkpoint = scan.CreateCheckpoint();
            if (scan.Candidates is { } candidates)
            {
                while (TryPullNextCandidate(scan, candidates, query, ref cursor, ref checkpoint, out var candidateRow))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (claims is null || claims.TryClaim(candidateRow))
                    {
                        yield return FileEntry.Create(root, candidateRow);
                    }
                }
            }
            else
            {
                // A loop of its own: passing this row index to the candidate call would keep it out of a register here.
                while (TryPullNextRecord(scan, query, ref cursor, ref checkpoint, out var recordRow))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (claims is null || claims.TryClaim(recordRow))
                    {
                        yield return FileEntry.Create(root, recordRow);
                    }
                }

                var linkCursor = 0u;
                while (scan.LinkRowCount != 0 &&
                       TryPullNextLink(scan, query, ref linkCursor, ref checkpoint, out var linkRow))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (claims is null || claims.TryClaim(linkRow))
                    {
                        yield return FileEntry.Create(root, linkRow);
                    }
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    static bool TryPullNextRecord(RootRowScan scan, SearchQuery query, ref uint cursor,
        ref ScanCheckpoint checkpoint, out uint rowIndex)
    {
        var rows = scan.Pinned.Block.Rows;
        var sink = new FirstEntrySink();
        bool found;
        if (RowPredicates.QueryNeedsOnlyFlags(query) && scan.Membership is null)
        {
            var filter = new VisibleRowFilter(query.IncludeDeleted, query.IsDirectory.HasValue,
                query.IsDirectory.GetValueOrDefault());
            found = RowScanCore.PullNextRecord(scan, rows, ref cursor, ref filter, ref sink, ref checkpoint);
        }
        else
        {
            var filter = new QueryRowFilter(query, scan.Names, scan.Membership);
            found = RowScanCore.PullNextRecord(scan, rows, ref cursor, ref filter, ref sink, ref checkpoint);
        }

        rowIndex = sink._rowIndex;
        return found;
    }

    static bool TryPullNextLink(RootRowScan scan, SearchQuery query, ref uint cursor,
        ref ScanCheckpoint checkpoint, out uint rowIndex)
    {
        var links = scan.Pinned.Block.LinkRows[..(int)scan.LinkRowCount];
        var sink = new FirstEntrySink();
        bool found;
        if (RowPredicates.QueryNeedsOnlyFlags(query) && scan.Membership is null)
        {
            var filter = new VisibleRowFilter(query.IncludeDeleted, query.IsDirectory.HasValue,
                query.IsDirectory.GetValueOrDefault());
            found = RowScanCore.PullNextLink(links, ref cursor, ref filter, ref sink, ref checkpoint);
        }
        else
        {
            var filter = new QueryRowFilter(query, scan.Names, scan.Membership);
            found = RowScanCore.PullNextLink(links, ref cursor, ref filter, ref sink, ref checkpoint);
        }

        rowIndex = sink._rowIndex;
        return found;
    }

    static bool TryPullNextCandidate(RootRowScan scan, PostingCandidates candidates, SearchQuery query, ref uint cursor,
        ref ScanCheckpoint checkpoint, out uint rowIndex)
    {
        var sink = new FirstEntrySink();
        var filter = new QueryRowFilter(query, scan.Names, scan.Membership);
        var found = RowScanCore.PullNextCandidate(scan, candidates, ref cursor, ref filter, ref sink, ref checkpoint);
        rowIndex = sink._rowIndex;
        return found;
    }
}
