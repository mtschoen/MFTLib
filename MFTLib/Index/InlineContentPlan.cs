namespace MFTLib.Index;

/// <summary>
///     What a call of <see cref="FileIndex.ReadInlineContentAsync" /> has to do once its entries are mapped against
///     the block it borrowed: the entries decided without I/O, and the entries that need a record read. Built under the
///     borrow and used after it is returned, so it holds no mapped memory; the reads are sorted after the borrow is
///     returned, by <see cref="SortReads" />. Only the plan knows the caller's positions: a reader answers with the
///     index of a request within the request memory it was handed.
/// </summary>
sealed class InlineContentPlan
{
    /// <summary>The entries walked between two observations of the caller's token.</summary>
    internal const int CancellationCheckInterval = 4096;

    // The entries that need a record read, in input order until SortReads orders them; owned by this plan alone.
    readonly List<(long RecordNumber, ushort SequenceNumber, int Position)> _reads;

    InlineContentPlan(List<(long RecordNumber, ushort SequenceNumber, int Position)> reads,
        (int Position, InlineContentOutcome Outcome)[] decided)
    {
        _reads = reads;
        Decided = decided;
    }

    /// <summary>The entries whose answer the index already knew, with that answer.</summary>
    internal (int Position, InlineContentOutcome Outcome)[] Decided { get; }

    /// <summary>
    ///     Maps each entry to a record read, or decides it from the borrowed block: a deleted or superseded entry is
    ///     <see cref="InlineContentOutcome.Superseded" />, a directory <see cref="InlineContentOutcome.NotInline" />.
    ///     A row index is the MFT record number of an MFT block, including in a directory view of the volume's block.
    /// </summary>
    /// <exception cref="ArgumentException">An entry does not belong to <paramref name="pinned" />'s root block.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled; observed every <see cref="CancellationCheckInterval" /> entries.</exception>
    internal static InlineContentPlan Create(PinnedRootBlock pinned, IReadOnlyList<FileEntry> entries,
        CancellationToken cancellationToken)
    {
        var reads = new List<(long RecordNumber, ushort SequenceNumber, int Position)>(entries.Count);
        var decided = new List<(int Position, InlineContentOutcome Outcome)>();
        for (var position = 0; position < entries.Count; position++)
        {
            ObserveCancellation(position, cancellationToken);
            var entry = RequireOwnedEntry(pinned, entries, position);
            if (entry.IsSupersededIn(pinned) || pinned.Block.Rows[(int)entry.RowIndex].IsDeleted)
            {
                decided.Add((position, InlineContentOutcome.Superseded));
            }
            else if (pinned.Block.Rows[(int)entry.RowIndex].IsDirectory)
            {
                decided.Add((position, InlineContentOutcome.NotInline));
            }
            else
            {
                reads.Add((entry.RowIndex, entry.SequenceNumber, position));
            }
        }

        return new InlineContentPlan(reads, decided.ToArray());
    }

    /// <summary>
    ///     Puts the reads in ascending record order, the order the readers require, and splits them in one pass into
    ///     the requests a reader is handed and the caller's position of each request. Positions are unique, so the
    ///     record-then-position order is total: equal records keep input order although the sort is not stable.
    /// </summary>
    internal InlineContentReads SortReads()
    {
        _reads.Sort(static (left, right) => left.RecordNumber != right.RecordNumber
            ? left.RecordNumber.CompareTo(right.RecordNumber)
            : left.Position.CompareTo(right.Position));
        var requests = new MftRecordReadRequest[_reads.Count];
        var positions = new int[_reads.Count];
        var filled = 0;
        foreach (var (recordNumber, sequenceNumber, position) in _reads)
        {
            requests[filled] = new MftRecordReadRequest(recordNumber, sequenceNumber);
            positions[filled++] = position;
        }

        return new InlineContentReads(requests, positions);
    }

    internal static void ValidateOwnership(PinnedRootBlock pinned, IReadOnlyList<FileEntry> entries,
        CancellationToken cancellationToken)
    {
        for (var position = 0; position < entries.Count; position++)
        {
            ObserveCancellation(position, cancellationToken);
            RequireOwnedEntry(pinned, entries, position);
        }
    }

    /// <summary>Observes the token at the first position and then every <see cref="CancellationCheckInterval" /> positions.</summary>
    internal static void ObserveCancellation(int position, CancellationToken cancellationToken)
    {
        if (position % CancellationCheckInterval == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    static FileEntry RequireOwnedEntry(PinnedRootBlock pinned, IReadOnlyList<FileEntry> entries, int position)
    {
        var entry = entries[position];
        return ReferenceEquals(entry.NamedRootBlock, pinned.RootBlock)
            ? entry
            : throw ForeignEntry(position, pinned.RootBlock, nameof(entries));
    }

    // A block that is not the read index's current block is foreign whether or not its own index is still alive:
    // ObjectDisposedException is reserved for disposal of the index being read.
    static ArgumentException ForeignEntry(int position, RootBlock current, string parameterName)
    {
        return new ArgumentException(
            $"entries[{position}] does not belong to the read index's current block for root {current.Root}: it came " +
            "from another index, another view of the same volume, or a block a rescan replaced. Take new entries " +
            "from the index being read.", parameterName);
    }
}

/// <summary>The sorted record reads of one call: what a reader is handed, and the caller's position of each request.</summary>
/// <param name="Requests">The requests, ascending by record number, equal records in input order.</param>
/// <param name="Positions">The caller's input position of each request, aligned with <paramref name="Requests" />.</param>
readonly record struct InlineContentReads(MftRecordReadRequest[] Requests, int[] Positions);
