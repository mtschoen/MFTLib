namespace MFTLib.Index;

/// <summary>
///     One resource owner shared by every struct copy of a row enumerator: the unified single-root or
///     multi-index borrow source, the active <see cref="RootRowScan" />, copy-invalidation version, disposal
///     state, and the reusable ASCII capture buffer. Advancing any copy bumps the version and invalidates older
///     copies, which keeps a row and its captured name from mismatching.
/// </summary>
sealed class RowEnumerationResources : IDisposable
{
    char[] _nameCharacters = [];
    int _capturedAsciiLength = -1;
    int _version;
    int _disposed;
    readonly IReadOnlyList<FileIndex>? _indices;
    readonly CancellationToken _callerCancellationToken;
    readonly ResolvedSubtree? _explicitSubtree;
    FileIndex.QueryScope _activeScope;
    bool _hasActiveScope;
    bool _initialConsumed;
    int _nextIndex;
    RootRowScan? _activeScan;

    RowEnumerationResources(FileIndex.QueryScope scope, ResolvedSubtree? explicitSubtree)
    {
        _explicitSubtree = explicitSubtree;
        _activeScope = scope;
        _hasActiveScope = true;
    }

    RowEnumerationResources(IReadOnlyList<FileIndex> indices, CancellationToken callerCancellationToken)
    {
        _indices = indices;
        _callerCancellationToken = callerCancellationToken;
        if (indices.Count > 0)
        {
            _activeScope = indices[0].BeginQuery(callerCancellationToken);
            _hasActiveScope = true;
            _nextIndex = 1;
        }
    }

    /// <summary>
    ///     Takes ownership of <paramref name="scope" />: it is returned if the query's subtree anchor is refused,
    ///     so a failed <c>GetEnumerator</c> leaves no borrow behind.
    /// </summary>
    internal static RowEnumerationResources ForSingle(FileIndex.QueryScope scope, SearchQuery query)
    {
        ResolvedSubtree? subtree;
        try
        {
            subtree = SubtreeAnchor.Resolve(scope.Pinned, query);
        }
        catch
        {
            scope.Dispose();
            throw;
        }

        return new RowEnumerationResources(scope, subtree);
    }

    /// <summary>
    ///     Creates a multi-index source over <paramref name="indices" />, borrowing at most one member at a time
    ///     and releasing each member's borrow before borrowing the next.
    /// </summary>
    internal static RowEnumerationResources ForSet(IReadOnlyList<FileIndex> indices,
        CancellationToken callerCancellationToken) =>
        new(indices, callerCancellationToken);

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal void ValidateVersion(int version)
    {
        if (version != _version)
        {
            throw new InvalidOperationException("Another copy of this row enumerator has advanced.");
        }
    }

    internal int Advance(int version)
    {
        ValidateVersion(version);
        _capturedAsciiLength = -1;
        return ++_version;
    }

    internal bool TryMoveNextRoot(SearchQuery query, out RootRowScan? scan)
    {
        EndRoot();
        if (_indices is { } indices)
        {
            return TryMoveNextSetRoot(indices, query, out scan);
        }

        return TryMoveNextSingleRoot(query, out scan);
    }

    bool TryMoveNextSingleRoot(SearchQuery query, out RootRowScan? scan)
    {
        if (!_initialConsumed)
        {
            _initialConsumed = true;
            _activeScope.CancellationToken.ThrowIfCancellationRequested();
            if (_activeScope.Pinned is { } rootBlock)
            {
                _activeScan = RootRowScan.ForQuery(rootBlock, query, _explicitSubtree, _activeScope.ViewRow,
                    _activeScope.CancellationToken);
                scan = _activeScan;
                return true;
            }
        }

        _activeScope.CancellationToken.ThrowIfCancellationRequested();
        scan = null;
        return false;
    }

    bool TryMoveNextSetRoot(IReadOnlyList<FileIndex> indices, SearchQuery query, out RootRowScan? scan)
    {
        while (true)
        {
            if (!_initialConsumed)
            {
                _initialConsumed = true;
                if (!_hasActiveScope)
                {
                    _callerCancellationToken.ThrowIfCancellationRequested();
                    scan = null;
                    return false;
                }
            }
            else
            {
                var wasCancelled = _hasActiveScope && _activeScope.CancellationToken.IsCancellationRequested;
                var cancelledToken = wasCancelled ? _activeScope.CancellationToken : default;
                ReleaseActiveScope();
                if (wasCancelled)
                {
                    throw new OperationCanceledException(cancelledToken);
                }

                if (_nextIndex >= indices.Count)
                {
                    _callerCancellationToken.ThrowIfCancellationRequested();
                    scan = null;
                    return false;
                }

                _callerCancellationToken.ThrowIfCancellationRequested();
                _activeScope = indices[_nextIndex++].BeginQuery(_callerCancellationToken);
                _hasActiveScope = true;
            }

            _activeScope.CancellationToken.ThrowIfCancellationRequested();
            if (_activeScope.Pinned is { } block)
            {
                _activeScan = RootRowScan.ForQuery(block, query, explicitAnchor: null, _activeScope.ViewRow,
                    _activeScope.CancellationToken);
                scan = _activeScan;
                return true;
            }
        }
    }

    internal void EndRoot()
    {
        _activeScan?.Dispose();
        _activeScan = null;
    }

    /// <summary>Exposes a name as characters: mapped UTF-16 text directly, ASCII through the shared buffer.</summary>
    internal ReadOnlySpan<char> Capture(BlockFile block, uint nameId)
    {
        if (_capturedAsciiLength >= 0)
        {
            return _nameCharacters.AsSpan(0, _capturedAsciiLength);
        }

        var name = NamePool.Read(block, nameId);
        if (name.IsUtf16)
        {
            return name.Utf16Characters;
        }

        if (_nameCharacters.Length < name.Length)
        {
            _nameCharacters = new char[name.Length];
        }

        name.CopyTo(_nameCharacters);
        _capturedAsciiLength = name.Length;
        return _nameCharacters.AsSpan(0, name.Length);
    }

    void ReleaseActiveScope()
    {
        if (_hasActiveScope)
        {
            _hasActiveScope = false;
            _activeScope.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            ++_version;
            EndRoot();
            ReleaseActiveScope();
        }
    }
}
