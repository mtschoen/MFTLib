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
    public bool ReleaseResidentPages() => _queries.ReleaseResidentPages();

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
    public FileEntry? Find(string path, CancellationToken cancellationToken = default) =>
        _queries.Find(path, cancellationToken);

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
    public IReadOnlyList<FileEntry> Search(SearchQuery query, CancellationToken cancellationToken = default) =>
        _queries.Search(query, cancellationToken);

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
    public IEnumerable<FileEntry> Enumerate(SearchQuery query, CancellationToken cancellationToken = default) =>
        _queries.Enumerate(query, cancellationToken);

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
    public IndexRowEnumerable EnumerateRows(SearchQuery query, CancellationToken cancellationToken = default) =>
        _queries.EnumerateRows(query, cancellationToken);

    /// <inheritdoc cref="IndexQueries.BeginRowEnumeration" />
    internal IndexRowEnumerator BeginRowEnumeration(SearchQuery query, CancellationToken cancellationToken) =>
        _queries.BeginRowEnumeration(query, cancellationToken);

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
    public FileEntry RootEntry(CancellationToken cancellationToken = default) =>
        _queries.RootEntry(cancellationToken);

    /// <inheritdoc cref="IndexQueries.SearchExactNames" />
    internal List<FileEntry>[] SearchExactNames(IReadOnlyList<string> names, SearchQuery? filter,
        CancellationToken cancellationToken) =>
        _queries.SearchExactNames(names, filter, cancellationToken);

    /// <inheritdoc cref="IndexQueries.BorrowCurrentSnapshot" />
    internal SnapshotBorrow BorrowCurrentSnapshot() => _queries.BorrowCurrentSnapshot();

    /// <inheritdoc cref="IndexQueries.BeginQuery" />
    internal QueryScope BeginQuery(CancellationToken cancellationToken,
        Func<RootBlock?, RootBlock?>? select = null) =>
        _queries.BeginQuery(cancellationToken, select);
}
