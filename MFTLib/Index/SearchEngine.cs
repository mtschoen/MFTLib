using System.Collections;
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
        uint? admittedViewRow, CancellationToken cancellationToken) =>
        new EnumerateEnumerable(pinned, query, admittedViewRow, cancellationToken);

    static bool TryPullNextCandidate(RootRowScan scan, PostingCandidates candidates, SearchQuery query, ref uint cursor,
        ref ScanCheckpoint checkpoint, out uint rowIndex)
    {
        var sink = new FirstEntrySink();
        var filter = new QueryRowFilter(query, scan.Names, scan.Membership);
        var found = RowScanCore.PullNextCandidate(scan, candidates, ref cursor, ref filter, ref sink, ref checkpoint);
        rowIndex = sink._rowIndex;
        return found;
    }

    sealed class EnumerateEnumerable(PinnedRootBlock? pinned, SearchQuery query, uint? admittedViewRow,
        CancellationToken cancellationToken) : IEnumerable<FileEntry>
    {
        public IEnumerator<FileEntry> GetEnumerator() =>
            new EnumerateEnumerator(pinned, query, admittedViewRow, cancellationToken);

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>
    ///     Explicit enumerator for <see cref="Enumerate" />. Deciding the flags-only record pass once per scan replaces
    ///     the multi-yield state switch, per-row predicate classification, per-row claim check, and per-row link-index
    ///     test on blocks with no link rows.
    /// </summary>
    sealed class EnumerateEnumerator(PinnedRootBlock? pinned, SearchQuery query, uint? admittedViewRow,
        CancellationToken cancellationToken) : IEnumerator<FileEntry>
    {
        const int StateReady = 0;
        const int StateRunningGeneral = 1;
        const int StateDone = -1;

        int _state = StateReady;
        bool _fastRecordFlags;
        bool _flagsOnly;
        bool _inLinkRegion;
        VisibleRowFilter _visibleFilter;
        PinnedRootBlock _root;
        RootRowScan? _scan;
        FileClaims? _claims;
        ScanCheckpoint _checkpoint;
        uint _cursor;
        FileEntry _current;

        public FileEntry Current => _current;

        object IEnumerator.Current => _current;

        public bool MoveNext()
        {
            if (!_fastRecordFlags || _scan is not { } scan)
            {
                return MoveNextSlow();
            }

            try
            {
                var rows = _root.Block.Rows;
                var sink = new FirstEntrySink();
                if (RowScanCore.PullNextRecord(scan, rows, ref _cursor, ref _visibleFilter, ref sink, ref _checkpoint))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _current = FileEntry.CreateRecord(_root, sink._rowIndex);
                    return true;
                }

                _fastRecordFlags = false;
                return FinishAfterRecordPass(scan);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        bool FinishAfterRecordPass(RootRowScan scan)
        {
            try
            {
                if (scan.LinkRowCount != 0)
                {
                    _inLinkRegion = true;
                    _cursor = 0;
                    return MoveNextGeneralLoop(scan);
                }

                Dispose();
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        bool MoveNextSlow()
        {
            if (_state == StateDone)
            {
                return false;
            }

            try
            {
                if (_state == StateReady)
                {
                    _state = StateDone;
                    cancellationToken.ThrowIfCancellationRequested();
                    var subtree = SubtreeAnchor.Resolve(pinned, query);
                    if (pinned is not { } root)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return false;
                    }

                    _root = root;
                    var initializedScan = RootRowScan.ForQuery(root, query, subtree, admittedViewRow, cancellationToken);
                    _scan = initializedScan;
                    _claims = FileClaims.For(initializedScan, query);
                    _checkpoint = initializedScan.CreateCheckpoint();
                    _cursor = 0;
                    _inLinkRegion = false;
                    _flagsOnly = !initializedScan.HasCandidates && RowPredicates.QueryNeedsOnlyFlags(query) &&
                                 initializedScan.Membership is null;
                    if (_flagsOnly)
                    {
                        _visibleFilter = new VisibleRowFilter(query.IncludeDeleted, query.IsDirectory.HasValue,
                            query.IsDirectory.GetValueOrDefault());
                    }

                    _state = StateRunningGeneral;
                    if (_flagsOnly && _claims is null)
                    {
                        _fastRecordFlags = true;
                        return MoveNext();
                    }
                }

                return _scan is { } activeScan && MoveNextGeneralLoop(activeScan);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        bool MoveNextGeneralLoop(RootRowScan scan)
        {
            if (scan.Candidates is { } candidates)
            {
                while (TryPullNextCandidate(scan, candidates, query, ref _cursor, ref _checkpoint, out var candidateRow))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_claims is null || _claims.TryClaim(candidateRow))
                    {
                        _current = FileEntry.Create(_root, candidateRow);
                        return true;
                    }
                }
            }
            else
            {
                if (!_inLinkRegion)
                {
                    while (TryPullNextRecord(scan, out var recordRow))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (_claims is null || _claims.TryClaim(recordRow))
                        {
                            _current = FileEntry.CreateRecord(_root, recordRow);
                            return true;
                        }
                    }

                    if (scan.LinkRowCount != 0)
                    {
                        _inLinkRegion = true;
                        _cursor = 0;
                    }
                }

                if (_inLinkRegion)
                {
                    while (TryPullNextLink(scan, out var linkRow))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (_claims is null || _claims.TryClaim(linkRow))
                        {
                            _current = FileEntry.Create(_root, linkRow);
                            return true;
                        }
                    }
                }
            }

            Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }

        bool TryPullNextRecord(RootRowScan scan, out uint rowIndex)
        {
            var rows = scan.Pinned.Block.Rows;
            var sink = new FirstEntrySink();
            bool found;
            if (_flagsOnly)
            {
                found = RowScanCore.PullNextRecord(scan, rows, ref _cursor, ref _visibleFilter, ref sink,
                    ref _checkpoint);
            }
            else
            {
                var filter = new QueryRowFilter(query, scan.Names, scan.Membership);
                found = RowScanCore.PullNextRecord(scan, rows, ref _cursor, ref filter, ref sink, ref _checkpoint);
            }

            rowIndex = sink._rowIndex;
            return found;
        }

        bool TryPullNextLink(RootRowScan scan, out uint rowIndex)
        {
            var links = scan.Pinned.Block.LinkRows[..(int)scan.LinkRowCount];
            var sink = new FirstEntrySink();
            bool found;
            if (_flagsOnly)
            {
                found = RowScanCore.PullNextLink(links, ref _cursor, ref _visibleFilter, ref sink, ref _checkpoint);
            }
            else
            {
                var filter = new QueryRowFilter(query, scan.Names, scan.Membership);
                found = RowScanCore.PullNextLink(links, ref _cursor, ref filter, ref sink, ref _checkpoint);
            }

            rowIndex = sink._rowIndex;
            return found;
        }

        public void Reset() => throw new NotSupportedException();

        public void Dispose()
        {
            _fastRecordFlags = false;
            _state = StateDone;
            _claims = null;
            var scan = _scan;
            _scan = null;
            scan?.Dispose();
        }
    }
}
