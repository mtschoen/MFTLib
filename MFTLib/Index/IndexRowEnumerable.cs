using System.Runtime.CompilerServices;

namespace MFTLib.Index;

/// <summary>
///     The result of <see cref="FileIndex.EnumerateRows" /> or <see cref="FileIndexSet.EnumerateRows" />,
///     consumed with <c>foreach</c>. The block borrow is taken by <see cref="GetEnumerator" /> and released
///     by the enumerator's <c>Dispose</c>, which <c>foreach</c> calls on normal completion, on <c>break</c>
///     and on an exception.
///     Each GetEnumerator takes a separate borrow, including on copies of this enumerable. It preserves
///     mapping ownership, not frozen row contents: a live watch can update rows during the pass.
///     Copies share one borrow and resource owner. Advancing a copy invalidates all older copies;
///     dispose through any copy to return the borrow and resources, invalidating all copies.
///     Their Current and MoveNext then throw ObjectDisposedException; repeated Dispose is harmless.
///     A reachable undisposed enumerator can delay index disposal indefinitely. Its internal borrow has
///     a finalizer that can return an unreachable borrow, but collection timing is not guaranteed.
/// </summary>
public readonly ref struct IndexRowEnumerable
{
    readonly object _source;
    readonly SearchQuery _query;
    readonly CancellationToken _cancellationToken;

    internal IndexRowEnumerable(FileIndex index, SearchQuery query, CancellationToken cancellationToken)
    {
        _source = index;
        _query = query;
        _cancellationToken = cancellationToken;
    }

    internal IndexRowEnumerable(FileIndexSet indexSet, SearchQuery query, CancellationToken cancellationToken)
    {
        _source = indexSet;
        _query = query;
        _cancellationToken = cancellationToken;
    }

    /// <summary>Takes the block borrow and returns the enumerator.</summary>
    /// <exception cref="ObjectDisposedException">The owning <see cref="FileIndex" /> (or a member of <see cref="FileIndexSet" />) has been disposed.</exception>
    /// <exception cref="InvalidDataException">
    ///     Directory-view admission encountered a corrupt name entry or corrupt posting data while re-resolving a
    ///     directory root. <see cref="FileIndex.RescanAsync" /> rebuilds the block.
    /// </exception>
    /// <exception cref="OperationCanceledException">The token was already cancelled.</exception>
    public IndexRowEnumerator GetEnumerator() =>
        _source is FileIndexSet indexSet
            ? indexSet.BeginRowEnumeration(_query, _cancellationToken)
            : ((FileIndex)_source).BeginRowEnumeration(_query, _cancellationToken);
}

/// <summary>
///     Enumerates the rows matching a query. It holds a block borrow until <see cref="Dispose" />; a
///     <c>foreach</c> disposes it, and a caller that obtains one by hand must dispose it even after an exception
///     or a false MoveNext. Copies share one borrow and resource owner. Advancing through a copy invalidates
///     older copies: their Current and MoveNext throw InvalidOperationException. Dispose once through any copy.
///     Current and MoveNext on every copy then throw ObjectDisposedException naming IndexRowEnumerator;
///     repeated Dispose is harmless. A reachable undisposed enumerator can delay index disposal indefinitely.
///     The internal borrow has a finalizer that can return it once unreachable; collection timing is not guaranteed.
///     The borrow preserves mapping ownership, not row contents. A live watch mutates rows in place; captured
///     names are captured until the next advance, but other fields are live reads, with no atomic whole-row view.
///     Index disposal cancels an active borrowed scan at its cancellation checkpoint without returning its borrow.
/// </summary>
public ref struct IndexRowEnumerator
{
    readonly RowEnumerationResources _resources;
    readonly SearchQuery _query;
    VisibleRowFilter _visibleFilter;
    RootRowScan? _activeScan;
    PinnedRootBlock _pinned;
    ReadOnlySpan<FileRow> _rows;
    ReadOnlySpan<FileRow> _linkRows;
    ScanCheckpoint _checkpoint;
    FileClaims? _claims;
    uint _cursor;
    uint _currentRowIndex;
    uint _currentNameId;
    uint _tableFirstRow;
    int _advanceVersion;
    bool _recordFlagsOnly;
    bool _flagsPredicate;
    bool _hasCurrent;

    internal IndexRowEnumerator(RowEnumerationResources resources, SearchQuery query)
    {
        _resources = resources;
        _query = query;
        _visibleFilter = new VisibleRowFilter(query.IncludeDeleted, query.IsDirectory.HasValue,
            query.IsDirectory.GetValueOrDefault());
        _activeScan = null;
        _pinned = default;
        _rows = default;
        _linkRows = default;
        _checkpoint = default;
        _claims = null;
        _cursor = 0;
        _currentRowIndex = 0;
        _currentNameId = 0;
        _tableFirstRow = 0;
        _advanceVersion = 0;
        _recordFlagsOnly = false;
        _flagsPredicate = false;
        _hasCurrent = false;
    }

    /// <summary>The current row, valid until the next <see cref="MoveNext" /> or <see cref="Dispose" />.</summary>
    /// <exception cref="ObjectDisposedException">This enumerator or a copy has returned the shared borrow.</exception>
    /// <exception cref="InvalidOperationException">There is no current row, or another copy has advanced.</exception>
    public readonly IndexRow Current
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ThrowIfDisposed();
            _resources.ValidateVersion(_advanceVersion);
            if (!_hasCurrent)
            {
                throw new InvalidOperationException("The enumerator has no current row.");
            }

            return new IndexRow(_pinned, _currentRowIndex, in CurrentRow,
                _currentNameId, _resources, _advanceVersion);
        }
    }

    readonly ref readonly FileRow CurrentRow
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            // Local copies let both Tier1 and Tier1-OSR fold this comparison with the span's own bounds check.
            var rows = _rows;
            var rowIndex = _currentRowIndex;
            if (rowIndex < (uint)rows.Length)
            {
                return ref rows[(int)rowIndex];
            }

            return ref _linkRows[unchecked((int)(rowIndex - LinkLayout.FirstRowIndex))];
        }
    }

    /// <summary>Advances to the next matching row, moving across root blocks as each is exhausted.</summary>
    /// <exception cref="OperationCanceledException">The token was cancelled; observed before the first row and every 4096 rows.</exception>
    /// <exception cref="ObjectDisposedException">This enumerator or a copy has returned the shared borrow.</exception>
    /// <exception cref="InvalidDataException">
    ///     The block is corrupt where the query reads it (a name entry or posting data), or a candidate's parent chain
    ///     exceeds 16383 hops while applying a subtree restriction. <see cref="FileIndex.RescanAsync" /> rebuilds the block.
    /// </exception>
    /// <exception cref="InvalidOperationException">Another copy of this enumerator has advanced.</exception>
    public bool MoveNext()
    {
        ThrowIfDisposed();
        _advanceVersion = _resources.Advance(_advanceVersion);
        // Decided once per root in AdvanceRoot: true only on the record pass with no candidates, subtree or claims, so
        // the hot loop carries no scan reload, region offset or claim check, and keeps the row cursor in a register.
        if (_recordFlagsOnly)
        {
            if (MoveNextRecordFlags())
            {
                _hasCurrent = true;
                return true;
            }

            _recordFlagsOnly = false;
            return MoveNextAfterRecordPass();
        }

        return MoveNextSlow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    bool MoveNextAfterRecordPass()
    {
        if (_activeScan is { } scan)
        {
            if (TryStartLinkPass(scan))
            {
                return MoveNextSlow();
            }

            EndCurrentRoot();
        }

        return AdvanceRoot() && MoveNextSlow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    bool MoveNextSlow()
    {
        while (true)
        {
            if (_activeScan is { } scan)
            {
                // The scan reads the mapping the resources' borrow holds; ending the root below keeps them alive through it.
                if (_recordFlagsOnly ? MoveNextRecordFlags() : MoveNextQueryOrLinks(scan))
                {
                    if (_claims is { } claims && !claims.TryClaim(_currentRowIndex))
                    {
                        continue;
                    }

                    _hasCurrent = true;
                    return true;
                }

                _recordFlagsOnly = false;
                if (TryStartLinkPass(scan))
                {
                    continue;
                }

                EndCurrentRoot();
            }

            if (!AdvanceRoot())
            {
                return false;
            }
        }
    }

    void EndCurrentRoot()
    {
        _resources.EndRoot();
        _activeScan = null;
        _pinned = default;
        _rows = default;
        _linkRows = default;
        _claims = null;
        _recordFlagsOnly = false;
        _flagsPredicate = false;
        _hasCurrent = false;
    }

    // After the record rows, a scan without candidates passes the link rows; candidates hold link rows themselves. The
    // checkpoint carries over, so the cancellation cadence does not restart at the boundary.
    bool TryStartLinkPass(RootRowScan scan)
    {
        if (scan.Candidates is not null || _tableFirstRow != 0 || _linkRows.IsEmpty)
        {
            return false;
        }

        _tableFirstRow = LinkLayout.FirstRowIndex;
        _cursor = 0;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    bool MoveNextRecordFlags()
    {
        var sink = new FirstRowSink();
        _cursor = RowScanCore.RunTable<VisibleRowFilter, FirstRowSink, EmptyMatch>(
            _rows, 0, (_cursor, (uint)_rows.Length), ref _visibleFilter, ref sink, ref _checkpoint);
        if (!sink.Found)
        {
            return false;
        }

        _currentRowIndex = sink._rowIndex;
        _currentNameId = sink._nameId;
        return true;
    }

    bool MoveNextQueryOrLinks(RootRowScan scan)
    {
        var table = _tableFirstRow == 0 ? _rows : _linkRows;
        var sink = new FirstRowSink();
        if (_flagsPredicate)
        {
            _cursor = RowScanCore.RunTable<VisibleRowFilter, FirstRowSink, EmptyMatch>(
                table, 0, (_cursor, (uint)table.Length), ref _visibleFilter, ref sink, ref _checkpoint);
            if (!sink.Found)
            {
                return false;
            }

            _currentRowIndex = _tableFirstRow + sink._rowIndex;
            _currentNameId = sink._nameId;
            return true;
        }

        var filter = new QueryRowFilter(_query, scan.Names, scan.Membership);
        if (scan.Candidates is { } candidates)
        {
            RowScanCore.PullNextCandidate(scan, candidates, ref _cursor, ref filter, ref sink, ref _checkpoint);
        }
        else
        {
            _cursor = RowScanCore.RunTable<QueryRowFilter, FirstRowSink, EmptyMatch>(
                table, _tableFirstRow, (_cursor, (uint)table.Length), ref filter, ref sink, ref _checkpoint);
        }

        if (!sink.Found)
        {
            return false;
        }

        _currentRowIndex = sink._rowIndex;
        _currentNameId = sink._nameId;
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    bool AdvanceRoot()
    {
        if (_resources.TryMoveNextRoot(_query, out var scan) && scan is not null)
        {
            _activeScan = scan;
            _pinned = scan.Pinned;
            var captured = scan.CaptureRows();
            _rows = captured.Records;
            _linkRows = captured.Links;
            _tableFirstRow = 0;
            _checkpoint = scan.CreateCheckpoint();
            _claims = FileClaims.For(scan, _query);
            _cursor = 0;
            _flagsPredicate = !scan.HasCandidates && RowPredicates.QueryNeedsOnlyFlags(_query) && scan.Membership is null;
            _recordFlagsOnly = _flagsPredicate && _claims is null;
            return true;
        }

        _activeScan = null;
        _pinned = default;
        _rows = default;
        _linkRows = default;
        _claims = null;
        _recordFlagsOnly = false;
        _flagsPredicate = false;
        _hasCurrent = false;
        return false;
    }

    /// <summary>Returns the shared borrow once, invalidating access through all copies. Safe to call more than once.</summary>
    public void Dispose()
    {
        if (_resources is null)
        {
            // default(IndexRowEnumerator) owns nothing.
            return;
        }

        _resources.Dispose();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    readonly void ThrowIfDisposed()
    {
        if (_resources is null || _resources.IsDisposed)
        {
            throw new ObjectDisposedException(nameof(IndexRowEnumerator));
        }
    }
}
