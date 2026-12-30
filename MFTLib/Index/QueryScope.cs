namespace MFTLib.Index;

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
