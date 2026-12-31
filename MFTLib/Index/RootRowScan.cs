namespace MFTLib.Index;

/// <summary>
///     Per-root scan ownership built on the borrowing thread and read-only while scanning: the pinned mapping,
///     captured row bound, optional name pass, optional posting candidate list, optional subtree membership,
///     and cancellation token.
/// </summary>
sealed class RootRowScan : IDisposable
{
    NameQueryMatches? _names;
    PostingCandidates? _candidates;
    SubtreeMembership? _membership;

    RootRowScan(PinnedRootBlock pinned, NameQueryMatches? names, PostingCandidates? candidates,
        SubtreeMembership? membership, CancellationToken cancellationToken)
    {
        Pinned = pinned;
        RowCount = candidates?.RowCount ?? pinned.Block.Header.RowCount;
        LinkRowCount = candidates?.LinkRowCount ?? 0;
        _names = names;
        _candidates = candidates;
        _membership = membership;
        CancellationToken = cancellationToken;
    }

    internal PinnedRootBlock Pinned { get; }

    /// <summary>The row count captured once for this scan; rows at or beyond it are outside the scan.</summary>
    internal uint RowCount { get; }

    /// <summary>
    ///     The used link rows a candidate scan captured; link rows at or beyond it are outside the scan. Zero for a scan
    ///     without candidates, which passes over the record rows only.
    /// </summary>
    uint LinkRowCount { get; }

    internal NameQueryMatches? Names => _names;

    internal PostingCandidates? Candidates => _candidates;

    internal SubtreeMembership? Membership => _membership;

    internal CancellationToken CancellationToken { get; }

    internal bool HasCandidates => _candidates is not null;

    /// <summary>The rows this scan reads, bounded by its captured counts.</summary>
    internal CapturedRows CaptureRows()
    {
        var records = Pinned.Block.Rows;
        return new CapturedRows(records[..(int)Math.Min(RowCount, (uint)records.Length)],
            LinkRowCount == 0 ? default : Pinned.Block.LinkRows[..(int)LinkRowCount]);
    }

    internal ScanCheckpoint CreateCheckpoint() =>
        _candidates is { } candidates ? candidates.BeginVerification() : new ScanCheckpoint(CancellationToken);

    internal static RootRowScan ForQuery(PinnedRootBlock pinned, SearchQuery query,
        ResolvedSubtree? explicitAnchor, uint? admittedViewRow, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        NameQueryMatches? names = null;
        PostingCandidates? candidates = null;
        SubtreeMembership? membership = null;
        try
        {
            if (query.NamePattern is not null)
            {
                names = new NameQueryMatches(pinned.Block, query, cancellationToken);
                candidates = names.IsExactCandidates
                    ? PostingCandidates.Gather(pinned.Block, PostingCandidates.IdentifiersOf(names), cancellationToken)
                    : PostingCandidates.GatherIfSparse(pinned.Block, names, cancellationToken);
            }

            membership = SubtreeAnchor.CreateMembership(pinned, explicitAnchor, admittedViewRow);
            return new RootRowScan(pinned, names, candidates, membership, cancellationToken);
        }
        catch
        {
            membership?.Dispose();
            candidates?.Dispose();
            names?.Dispose();
            throw;
        }
    }

    internal static (RootRowScan Scan, Dictionary<uint, List<int>> RequestsByIdentifier) ForExactNames(
        PinnedRootBlock pinned, IReadOnlyList<string> requested, SearchQuery filter,
        ResolvedSubtree? explicitAnchor, uint? admittedViewRow, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var block = pinned.Block;
        PostingCandidates? candidates = null;
        SubtreeMembership? membership = null;
        try
        {
            // An identifier two requests resolve to (HEAD and head under ignore case) is gathered once and answers both.
            var map = new Dictionary<uint, List<int>>();
            for (var index = 0; index < requested.Count; index++)
            {
                using var pass = new NameQueryMatches(block,
                    filter with { NamePattern = requested[index], MatchMode = NameMatchMode.Exact },
                    cancellationToken);
                for (var candidate = 0; candidate < pass.CandidateCount; candidate++)
                {
                    var identifier = pass.CandidateAt(candidate);
                    if (!map.TryGetValue(identifier, out var indices))
                    {
                        map[identifier] = indices = [];
                    }

                    indices.Add(index);
                }
            }

            var identifiers = new uint[map.Count];
            map.Keys.CopyTo(identifiers, 0);
            candidates = PostingCandidates.Gather(block, identifiers, cancellationToken);
            membership = SubtreeAnchor.CreateMembership(pinned, explicitAnchor, admittedViewRow);
            return (new RootRowScan(pinned, names: null, candidates, membership, cancellationToken), map);
        }
        catch
        {
            membership?.Dispose();
            candidates?.Dispose();
            throw;
        }
    }

    internal static RootRowScan ForChildren(PinnedRootBlock pinned, CancellationToken cancellationToken) =>
        new(pinned, names: null, candidates: null, membership: null, cancellationToken);

    public void Dispose()
    {
        Interlocked.Exchange(ref _candidates, null)?.Dispose();
        Interlocked.Exchange(ref _names, null)?.Dispose();
        Interlocked.Exchange(ref _membership, null)?.Dispose();
    }
}
