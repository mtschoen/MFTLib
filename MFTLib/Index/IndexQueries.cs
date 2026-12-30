using System.Runtime.CompilerServices;

namespace MFTLib.Index;

/// <summary>
///     The query bodies behind <see cref="FileIndex" />'s public and internal query members, and the one place a
///     query takes its borrow of the current block. The contracts are documented on those members.
/// </summary>
/// <param name="index">The index queried, which disposal exceptions name.</param>
/// <param name="view">That index's view of its root.</param>
internal sealed class IndexQueries(FileIndex index, IndexView view)
{
    internal bool ReleaseResidentPages()
    {
        return index.CurrentBlock is { IsReleased: false } rootBlock && rootBlock.Mapped.TryReleaseResidentPages();
    }

    internal FileEntry? Find(string path, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var query = BeginQuery(cancellationToken, current => LookupEngine.SelectPathBlock(current, path));
        return LookupEngine.Find(query.Pinned, path, query.ViewRow, query.CancellationToken);
    }

    internal IReadOnlyList<FileEntry> Search(SearchQuery query, CancellationToken cancellationToken)
    {
        QueryValidation.ThrowIfInvalid(query);
        using var scope = BeginQuery(cancellationToken, current => SubtreeAnchor.SelectBlock(current, query));
        return SearchEngine.Search(scope.Pinned, query, scope.ViewRow, scope.CancellationToken);
    }

    /// <summary>
    ///     One exact-name query per requested name over one borrow of the block: result <c>i</c> belongs to
    ///     <paramref name="names" />[i] and equals <see cref="FileIndex.Search" /> for that name with
    ///     <see cref="NameMatchMode.Exact" />, same rows in ascending row order.
    /// </summary>
    /// <param name="names">The names to find. Duplicates are answered independently.</param>
    /// <param name="filter">Every predicate except the name; null means no other predicate.</param>
    /// <param name="cancellationToken">Stops the query, as described on <see cref="FileIndex.Find" />.</param>
    internal List<FileEntry>[] SearchExactNames(IReadOnlyList<string> names, SearchQuery? filter,
        CancellationToken cancellationToken)
    {
        filter ??= new SearchQuery(null);
        cancellationToken.ThrowIfCancellationRequested();
        if (names.Count == 0)
        {
            return [];
        }

        using var scope = BeginQuery(cancellationToken, current => SubtreeAnchor.SelectBlock(current, filter));
        return SearchEngine.SearchExactNames(scope.Pinned, names, filter, scope.ViewRow, scope.CancellationToken);
    }

    internal IEnumerable<FileEntry> Enumerate(SearchQuery query, CancellationToken cancellationToken)
    {
        QueryValidation.ThrowIfInvalid(query);
        index.ThrowIfDisposed();
        return EnumerateCore(query, cancellationToken);
    }

    internal IndexRowEnumerable EnumerateRows(SearchQuery query, CancellationToken cancellationToken)
    {
        QueryValidation.ThrowIfInvalid(query);
        return new IndexRowEnumerable(index, query, cancellationToken);
    }

    internal IndexRowEnumerator BeginRowEnumeration(SearchQuery query, CancellationToken cancellationToken)
    {
        return new IndexRowEnumerator(
            RowEnumerationResources.ForSingle(
                BeginQuery(cancellationToken, current => SubtreeAnchor.SelectBlock(current, query)), query),
            query);
    }

    /// <summary>
    ///     The iterator behind <see cref="Enumerate" />, split out so argument and disposal
    ///     validation throw at call time while the borrow, like the scan, waits for the first
    ///     MoveNext. The scope sits in a using inside the iterator, so the borrow and the
    ///     linked token source are returned when the enumerator completes, is disposed, or
    ///     faults.
    /// </summary>
    IEnumerable<FileEntry> EnumerateCore(SearchQuery query, CancellationToken cancellationToken)
    {
        using var scope = BeginQuery(cancellationToken, current => SubtreeAnchor.SelectBlock(current, query));
        foreach (var entry in SearchEngine.Enumerate(scope.Pinned, query, scope.ViewRow, scope.CancellationToken))
        {
            yield return entry;
        }
    }

    internal FileEntry RootEntry(CancellationToken cancellationToken)
    {
        using var query = BeginQuery(cancellationToken);
        query.CancellationToken.ThrowIfCancellationRequested();
        if (query.Pinned is not { } pinned)
        {
            index.Hooks.RootsReadBeforeLock?.Invoke();
            string message;
            lock (index.StateLock)
            {
                // A block published after the reader was refused leaves the blockless state the refusal saw.
                var described = view.Scan.DescribeLocked(view).State;
                var state = described == RootState.Ready ? view.Scan.Block.BlocklessStateLocked : described;
                message = $"Root {view.Root} has no block (state: {state}).";
            }

            throw new InvalidOperationException(message);
        }

        return LookupEngine.RootEntry(pinned, query.ViewRow, query.CancellationToken);
    }

    /// <summary>
    ///     Takes a reader's claim on the current block. Taken under <see cref="FileIndex.StateLock" />,
    ///     the same lock a block swap and index disposal publish through, so a borrow is
    ///     either counted before the block leaves the index (and waited for when it is
    ///     released) or refused because the release has already begun.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The index has been disposed.</exception>
    internal SnapshotBorrow BorrowCurrentSnapshot() => BorrowBlock(null);

    /// <summary>
    ///     The borrow behind <see cref="BorrowCurrentSnapshot" />: <paramref name="select" /> picks whether
    ///     to hold the current block under the state lock, and null holds it unconditionally.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The index has been disposed.</exception>
    SnapshotBorrow BorrowBlock(Func<RootBlock?, RootBlock?>? select)
    {
        lock (index.StateLock)
        {
            ObjectDisposedException.ThrowIf(index.IsDisposed, index);
            var current = view.OpenFailure is null ? view.Block : null;
            return new SnapshotBorrow(select is null ? current : select(current));
        }
    }

    /// <summary>
    ///     Takes the borrow for a query and, for a directory view, rechecks the view's binding while holding it, outside
    ///     the state lock: a directory the journal renamed away or deleted since the last batch reads as no block, so
    ///     the query answers empty instead of reading a stale subtree. A refusal or fault returns the borrow.
    /// </summary>
    SnapshotBorrow BorrowForQuery(Func<RootBlock?, RootBlock?>? select, CancellationToken cancellationToken)
    {
        var borrow = BorrowBlock(select);
        if (borrow.Pinned is not { RootBlock.View.IsDirectoryView: true } directoryView)
        {
            return borrow;
        }

        try
        {
            if (directoryView.RootBlock.View.TryAdmitBound(directoryView, out var admittedRow))
            {
                borrow.ViewRow = admittedRow;
                return borrow;
            }

            return AdmitViewForQuery(borrow, directoryView, cancellationToken);
        }
        catch
        {
            ReturnBorrowOnFault(borrow);
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static SnapshotBorrow AdmitViewForQuery(SnapshotBorrow borrow, PinnedRootBlock pinned,
        CancellationToken cancellationToken)
    {
        if (pinned.RootBlock.View.TryAdmit(pinned, cancellationToken, out var admittedRow))
        {
            borrow.ViewRow = admittedRow;
            return borrow;
        }

        borrow.Dispose();
        return new SnapshotBorrow(null);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ReturnBorrowOnFault(SnapshotBorrow borrow) => borrow.Dispose();

    /// <summary>
    ///     Everything a query needs and nothing it has to remember to give back by hand: the
    ///     block to read with the mapping its borrow pinned, the token to observe, and a borrow that is
    ///     returned when the query returns, whether it answered or threw.
    /// </summary>
    internal QueryScope BeginQuery(CancellationToken cancellationToken,
        Func<RootBlock?, RootBlock?>? select = null)
    {
        var scope = AdmitQuery(cancellationToken, select);
        index.Hooks.ReaderAdmitted?.Invoke();
        return scope;
    }

    /// <summary>
    ///     Builds the scope <see cref="BeginQuery" /> hands out: the caller's token is checked,
    ///     linked to disposal when it can be cancelled at all, and the borrow is taken last.
    /// </summary>
    QueryScope AdmitQuery(CancellationToken cancellationToken,
        Func<RootBlock?, RootBlock?>? select = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!cancellationToken.CanBeCanceled)
        {
            return new QueryScope(BorrowForQuery(select, index.DisposalToken), index.DisposalToken);
        }

        var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, index.DisposalToken);
        var handedOver = false;
        try
        {
            var scope = new QueryScope(BorrowForQuery(select, linkedCancellation.Token), linkedCancellation);
            handedOver = true;
            return scope;
        }
        finally
        {
            if (!handedOver)
            {
                linkedCancellation.Dispose();
            }
        }
    }
}
