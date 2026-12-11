namespace MFTLib.Index;

/// <summary>
///     Per-root scan ownership built on the borrowing thread and read-only while scanning: the pinned mapping,
///     captured row bound, optional name pass, optional exact-name candidate list, optional subtree membership,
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
        _names = names;
        _candidates = candidates;
        _membership = membership;
        CancellationToken = cancellationToken;
    }

    internal PinnedRootBlock Pinned { get; }

    /// <summary>The row count captured once for this scan; rows at or beyond it are outside the scan.</summary>
    internal uint RowCount { get; }

    internal NameQueryMatches? Names => _names;

    internal PostingCandidates? Candidates => _candidates;

    internal SubtreeMembership? Membership => _membership;

    internal CancellationToken CancellationToken { get; }

    internal uint UnitCount => _candidates is { } candidates ? (uint)candidates.Count : RowCount;

    internal bool HasCandidates => _candidates is not null;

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
                if (names.IsExactCandidates)
                {
                    candidates = PostingCandidates.Gather(pinned.Block, PostingCandidates.IdentifiersOf(names),
                        cancellationToken);
                }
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
        var passes = new List<NameQueryMatches>(requested.Count);
        PostingCandidates? candidates = null;
        SubtreeMembership? membership = null;
        try
        {
            // An identifier two requests resolve to (HEAD and head under ignore case) is gathered once and answers both.
            var map = new Dictionary<uint, List<int>>();
            for (var index = 0; index < requested.Count; index++)
            {
                var pass = new NameQueryMatches(block,
                    filter with { NamePattern = requested[index], MatchMode = NameMatchMode.Exact },
                    cancellationToken);
                passes.Add(pass);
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
        finally
        {
            foreach (var pass in passes)
            {
                pass.Dispose();
            }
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
