using System.Runtime.CompilerServices;

namespace MFTLib.Index;

public sealed partial class FileIndex
{
    /// <summary>
    ///     Asks the operating system to drop this index's mapped block pages from the process working set, for a
    ///     consumer that knows its index is idle and wants the memory back (clearing the cache). MFTLib never does
    ///     this on its own. The call is advisory: the mapping stays valid, every page faults back from the page
    ///     cache on its next read, results never change, and queries, a running watch and rescans are unaffected,
    ///     so it is safe beside concurrent readers. The next query over the trimmed pages pays soft faults again,
    ///     so call it when the index will sit unused, not between queries. It trims the block of the current
    ///     snapshot, which every view of the same scan shares.
    ///     Windows uses <c>VirtualUnlock</c> and other platforms <c>madvise(MADV_DONTNEED)</c>.
    /// </summary>
    /// <returns>
    ///     True when the operating system trimmed the block; false when the index has no available block, the
    ///     block is being released, or the operating system refused.
    /// </returns>
    /// <exception cref="ObjectDisposedException">The index has been disposed.</exception>
    public bool ReleaseResidentPages()
    {
        return CurrentBlock is { IsReleased: false } rootBlock && rootBlock.Mapped.TryReleaseResidentPages();
    }

    /// <summary>
    ///     Resolves a native filesystem path to its entry. When the indexed root directory is a
    ///     prefix of the path, the remaining segments are walked down from the block's root row,
    ///     one name per level. This is the inverse of <see cref="FileEntry.Path" /> for live entries:
    ///     deleted entries are skipped, so their paths do not resolve.
    /// </summary>
    /// <param name="path">The path to resolve, in the form <see cref="FileEntry.Path" /> emits.</param>
    /// <param name="cancellationToken">
    ///     Stops the walk. Observed before the first row is read and at least every 4096 rows
    ///     thereafter, so a cancelled query leaves the mapping promptly.
    /// </param>
    /// <returns>The entry matching the path, or null when no entry matches.</returns>
    /// <exception cref="InvalidDataException">
    ///     The block is corrupt where the lookup (or directory-view admission) reads it (a name entry or posting
    ///     data). <see cref="RescanAsync" /> rebuilds the block.
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="path" /> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The index has been disposed.</exception>
    public FileEntry? Find(string path, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var query = BeginQuery(cancellationToken, current => LookupEngine.SelectPathBlock(current, path));
        return LookupEngine.Find(query.Pinned, path, query.ViewRow, query.CancellationToken);
    }

    /// <summary>
    ///     The whole match set, materialized. Callers page by slicing the returned list, which is
    ///     why the count is available up front and there is no cursor.
    /// </summary>
    /// <param name="query">The predicates a row has to satisfy.</param>
    /// <param name="cancellationToken">Stops the scan, as described on <see cref="Find" />.</param>
    /// <exception cref="InvalidDataException">
    ///     The block is corrupt where this query reads it (a name entry or posting data; a cached block can
    ///     open <see cref="RootState.Ready" /> with such damage), or a candidate's parent chain does not resolve
    ///     within 16383 parent hops while applying the subtree restriction (<see cref="SearchQuery.Subtree" />).
    ///     <see cref="RescanAsync" /> rebuilds the block.
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="query" /> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="query" /> has an undefined <see cref="SearchQuery.MatchMode" />.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was cancelled.</exception>
    /// <exception cref="ArgumentException">
    ///     <see cref="SearchQuery.Subtree" /> is the default <see cref="FileEntry" />, belongs to another
    ///     <see cref="FileIndex" /> or to a root block a rescan replaced, or has been superseded by a newer
    ///     file reusing its row slot. The default value is rejected before the index is touched; the others are
    ///     judged against the block this query borrowed.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The index has been disposed, or the subtree anchor's own index has.</exception>
    /// <seealso cref="Enumerate" />
    public IReadOnlyList<FileEntry> Search(SearchQuery query, CancellationToken cancellationToken = default)
    {
        QueryValidation.ThrowIfInvalid(query);
        using var scope = BeginQuery(cancellationToken, current => SubtreeAnchor.SelectBlock(current, query));
        return SearchEngine.Search(scope.Pinned, query, scope.ViewRow, scope.CancellationToken);
    }

    /// <summary>
    ///     The streaming form of <see cref="Search" />: the same matches in the same order,
    ///     yielded one at a time instead of materialized into a list, for a consumer that
    ///     filters most rows away and should not pay memory for the whole match set. This is
    ///     the consumer escape hatch over the mapped rows; the row scanner itself stays internal.
    /// </summary>
    /// <param name="query">The predicates a row has to satisfy.</param>
    /// <param name="cancellationToken">Stops the scan, as described on <see cref="Find" />.</param>
    /// <returns>
    ///     A cold enumerable: the call itself reads nothing and takes no borrow. Each
    ///     enumeration borrows the block it reads from the first row until the enumerator
    ///     completes or is disposed, which a <c>foreach</c> does even on an early
    ///     <c>break</c>. An enumerator abandoned without disposal holds its borrow until it
    ///     is collected, and <see cref="DisposeAsync" /> waits for it like any other borrow.
    ///     Entries stay readable after the enumeration ends, exactly as entries from
    ///     <see cref="Search" /> do.
    /// </returns>
    /// <exception cref="InvalidDataException">
    ///     The block is corrupt where this query reads it (a name entry or posting data; a cached block can
    ///     open <see cref="RootState.Ready" /> with such damage), or a candidate's parent chain does not resolve
    ///     within 16383 parent hops while applying the subtree restriction (<see cref="SearchQuery.Subtree" />).
    ///     Where <see cref="Search" /> throws it before returning, the streaming form throws it from the MoveNext
    ///     that reaches the damage. <see cref="RescanAsync" /> rebuilds the block.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="query" /> has an undefined <see cref="SearchQuery.MatchMode" />.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The index has been disposed, or, from the first MoveNext, the subtree anchor's own index has.</exception>
    /// <exception cref="ArgumentNullException">At call time: <paramref name="query" /> is null.</exception>
    /// <exception cref="ArgumentException">
    ///     At call time: <see cref="SearchQuery.Subtree" /> is the default <see cref="FileEntry" />. From the
    ///     first MoveNext, which takes the borrow the anchor is validated against: the anchor belongs to another
    ///     <see cref="FileIndex" /> or to a root block a rescan replaced, or has been superseded by a newer file
    ///     reusing its row slot.
    /// </exception>
    /// <seealso cref="Search" />
    public IEnumerable<FileEntry> Enumerate(SearchQuery query, CancellationToken cancellationToken = default)
    {
        QueryValidation.ThrowIfInvalid(query);
        ThrowIfDisposed();
        return EnumerateCore(query, cancellationToken);
    }

    /// <summary>
    ///     Enumerates the rows matching <paramref name="query" /> as non-allocating <see cref="IndexRow" /> views:
    ///     the name is a span over mapped text or the enumerator's reusable buffer, and no <see cref="FileEntry" />, name string or path
    ///     is built unless the caller asks a row for one. Consume the result with <c>foreach</c>.
    /// </summary>
    /// <remarks>
    ///     Each GetEnumerator takes its own block borrow; <c>foreach</c> releases it on every exit.
    ///     The borrow keeps that mapping owned and mapped, not its row contents frozen. Journal
    ///     updates write rows in place during a live watch, so predicates and subsequent property reads can
    ///     observe different updates. Name text is append-only; a captured name span keeps its text, but other
    ///     row fields are live reads and do not form an atomic record with it. Separate enumerations can also
    ///     see different mappings. The result, enumerator and rows are ref structs: they cannot be held across
    ///     an <c>await</c>, captured by a lambda or stored in a class or ordinary struct field.
    ///     Dispose a manually obtained enumerator even when scanning throws. Enumerator copies share one
    ///     borrow: disposing any copy invalidates Current and MoveNext on all copies, which then throw
    ///     <see cref="ObjectDisposedException" /> naming IndexRowEnumerator. Repeated disposal is harmless.
    ///     A reachable undisposed enumerator can keep DisposeAsync waiting indefinitely; an unreachable
    ///     borrow can eventually be returned by its internal finalizer, with no timing guarantee.
    /// </remarks>
    /// <param name="query">The predicates a row has to satisfy.</param>
    /// <param name="cancellationToken">Observed before the first row and then at least every 4096 rows.</param>
    /// <exception cref="ArgumentNullException">At call time: <paramref name="query" /> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">At call time: <paramref name="query" /> has an undefined <see cref="SearchQuery.MatchMode" />.</exception>
    /// <exception cref="ArgumentException">
    ///     At call time: <see cref="SearchQuery.Subtree" /> is the default <see cref="FileEntry" />. At
    ///     GetEnumerator, which takes the borrow the anchor is validated against: the anchor belongs to another
    ///     <see cref="FileIndex" /> or to a root block a rescan replaced, or has been superseded by a newer file
    ///     reusing its row slot. The borrow is returned when GetEnumerator throws.
    /// </exception>
    /// <exception cref="ObjectDisposedException">At GetEnumerator: the index has been disposed, or the subtree anchor's own index has. At Current or MoveNext: this enumeration's shared borrow has been returned.</exception>
    /// <exception cref="OperationCanceledException">At GetEnumerator or MoveNext: caller cancellation or index disposal cancels the enumeration.</exception>
    /// <exception cref="InvalidDataException">
    ///     At GetEnumerator (when re-resolving a directory root) or MoveNext: the block is corrupt where this query
    ///     reads it (a name entry or posting data), or a candidate's parent chain does not resolve within 16383
    ///     parent hops while applying <see cref="SearchQuery.Subtree" />. <see cref="RescanAsync" /> rebuilds the block.
    /// </exception>
    public IndexRowEnumerable EnumerateRows(SearchQuery query, CancellationToken cancellationToken = default)
    {
        QueryValidation.ThrowIfInvalid(query);
        return new IndexRowEnumerable(this, query, cancellationToken);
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

    /// <summary>
    ///     The entry for the index's root: the volume root for a volume root, the walked directory for a walk, and the row
    ///     the view's directory resolves to for a directory root on an NTFS volume.
    /// </summary>
    /// <param name="cancellationToken">Stops the lookup before it resolves the root row.</param>
    /// <exception cref="InvalidOperationException">
    ///     The root is offline or failed without a block.
    /// </exception>
    /// <exception cref="InvalidDataException">
    ///     For a directory root on an NTFS volume, directory-view admission re-descended through a corrupt name
    ///     entry or corrupt posting data. <see cref="RescanAsync" /> rebuilds the block.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The index has been disposed.</exception>
    public FileEntry RootEntry(CancellationToken cancellationToken = default)
    {
        using var query = BeginQuery(cancellationToken);
        query.CancellationToken.ThrowIfCancellationRequested();
        if (query.Pinned is not { } pinned)
        {
            Hooks.RootsReadBeforeLock?.Invoke();
            string message;
            lock (StateLock)
            {
                // A block published after the reader was refused leaves the blockless state the refusal saw.
                var described = _view.Scan.DescribeLocked(_view).State;
                var state = described == RootState.Ready ? _view.Scan.BlocklessState : described;
                message = $"Root {_view.Root} has no block (state: {state}).";
            }

            throw new InvalidOperationException(message);
        }

        return LookupEngine.RootEntry(pinned, query.ViewRow, query.CancellationToken);
    }

    /// <summary>
    ///     Takes a reader's claim on the current block. Taken under <see cref="StateLock" />,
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
        lock (StateLock)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            var current = _view.OpenFailure is null ? _view.Block : null;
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
        Hooks.ReaderAdmitted?.Invoke();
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
            return new QueryScope(BorrowForQuery(select, DisposalToken), DisposalToken);
        }

        var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, DisposalToken);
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

    /// <summary>One query's hold on the index: the borrowed block and the token that stops it.</summary>
    internal readonly struct QueryScope : IDisposable
    {
        readonly SnapshotBorrow _borrow;
        readonly CancellationTokenSource? _linkedCancellation;

        /// <summary>For a query that observes a token it does not own, and so has none to dispose.</summary>
        internal QueryScope(SnapshotBorrow borrow, CancellationToken cancellationToken)
        {
            _borrow = borrow;
            _linkedCancellation = null;
            CancellationToken = cancellationToken;
        }

        /// <summary>For a query that owns the linked source its token comes from.</summary>
        internal QueryScope(SnapshotBorrow borrow, CancellationTokenSource linkedCancellation)
            : this(borrow, linkedCancellation.Token)
        {
            _linkedCancellation = linkedCancellation;
        }

        /// <summary>The borrowed root block with its pinned mapping, which the query reads through to the end.</summary>
        internal PinnedRootBlock? Pinned => _borrow.Pinned;

        /// <summary>The row an admitted directory view was bound to; null when the root is not a view.</summary>
        internal uint? ViewRow => _borrow.ViewRow;

        /// <summary>
        ///     The token the engines observe: cancelled by the caller's own token or by the
        ///     index's disposal, whichever comes first.
        /// </summary>
        internal CancellationToken CancellationToken { get; }

        public void Dispose()
        {
            // The borrow goes back last. Its return is what lets a waiting disposal unmap, so
            // nothing this query still owns may outlive it.
            _linkedCancellation?.Dispose();
            _borrow.Dispose();
        }
    }
}
