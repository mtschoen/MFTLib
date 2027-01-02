using System.Buffers;
using System.Numerics;

namespace MFTLib.Index;

/// <summary>
///     The candidate rows of an exact name query, or of a substring or glob query whose matches are sparse, gathered
///     from the posting regions instead of a row pass: the base list of each matching name identifier plus the journal's
///     delta entries for it, sorted ascending and de-duplicated.
///     A posting is a hint. The caller reads each candidate row's descriptor once and accepts it only if it still names
///     one of the identifiers, so postings left behind by a rename, delete or slot reuse are skipped and a row that
///     stayed unchanged during the query is never missed. See <c>docs/index-format.md</c>.
/// </summary>
/// <remarks>
///     The pass captures the delta count, base counts and row count once, under the caller's borrow, and ignores delta
///     entries and rows beyond them, as a name query ignores identifiers beyond its captured entry count. The
///     identifier zero, the empty name, has no postings (the build skips unnamed rows), so a query for it reads the
///     descriptors once instead; that is the only row pass an exact query makes.
/// </remarks>
sealed partial class PostingCandidates : IDisposable
{
    /// <summary>Candidate rows above which a materialized search verifies them on several threads.</summary>
    internal const int ParallelVerificationThreshold = 64 * 1024;

    /// <summary>
    ///     A substring or glob pass reads its candidates from the postings only when they are at most one in this many of
    ///     the captured rows; denser matches verify so many scattered rows that one sequential row pass is faster.
    /// </summary>
    const int SparseRowDivisor = 16;

    /// <summary>
    ///     Candidates that need sorting go through a bitmap of the captured rows once they number at least one per this
    ///     many bitmap words; fewer are sorted by comparison, which then costs less than clearing and reading the bitmap.
    /// </summary>
    internal const int BitmapSortDivisor = 8;

    readonly BlockFile _block;
    readonly CancellationToken _cancellationToken;
#if QUERY_TEST_INSTRUMENTATION
    readonly Action? _checkpointObserver;
#endif
    readonly uint _deltaCount;
    readonly uint _baseNameCount;
    readonly uint _baseRowCount;
    uint[] _rows = [];
    int _count;

    PostingCandidates(BlockFile block, CancellationToken cancellationToken
#if QUERY_TEST_INSTRUMENTATION
        , Action? checkpointObserver = null
#endif
    )
    {
        _block = block;
        _cancellationToken = cancellationToken;
#if QUERY_TEST_INSTRUMENTATION
        _checkpointObserver = checkpointObserver;
#endif

        // The delta count first: a journal append publishes its count before its head, so every entry up to this count
        // is reachable from a head read afterwards, or its row has not been stored yet and is changing under the query.
        _deltaCount = block.DeltaEntryCount;
        _baseNameCount = block.PostingBaseNameCount;
        _baseRowCount = block.PostingBaseRowCount;
        RowCount = block.RowCount;
        LinkRowCount = block.LinkRowCount;
    }

    /// <summary>The row count captured with the pass; rows at or beyond it are outside the query.</summary>
    internal uint RowCount { get; }

    /// <summary>The used link row count captured with the pass; link rows at or beyond it are outside the query.</summary>
    internal uint LinkRowCount { get; }

    /// <summary>Candidate rows, ascending and unique.</summary>
    internal int Count => _count;

    /// <summary>The candidate rows, ascending and unique; valid until the pass is disposed.</summary>
    internal ArraySegment<uint> Rows => new(_rows, 0, _count);

    /// <summary>A cadence for the caller's verification loop, observing the token this pass was built with.</summary>
    internal ScanCheckpoint BeginVerification() => new(_cancellationToken
#if QUERY_TEST_INSTRUMENTATION
        , _checkpointObserver
#endif
    );

    /// <summary>
    ///     Gathers the candidate rows of <paramref name="nameIds" />: identifiers a name pass matched, already bounded by
    ///     its captured entry count.
    /// </summary>
    /// <exception cref="InvalidOperationException">The block holds rows but its postings were never built.</exception>
    /// <exception cref="InvalidDataException">A posting offset or base row lies outside its region.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    internal static PostingCandidates Gather(BlockFile block, ReadOnlySpan<uint> nameIds,
        CancellationToken cancellationToken
#if QUERY_TEST_INSTRUMENTATION
        , Action? checkpointObserver = null
#endif
    )
    {
        ArgumentNullException.ThrowIfNull(block);
        // A block that holds no rows has nothing to post, so it needs no base; one with rows and no base would answer
        // empty and wrong, which is a caller bug worth failing loudly.
        if (!block.PostingsBuilt && block.RowCount > 0)
        {
            throw new InvalidOperationException(
                $"Block file '{block.Path}' has no posting base; an exact name query needs a completed block.");
        }

        var candidates = new PostingCandidates(block, cancellationToken
#if QUERY_TEST_INSTRUMENTATION
            , checkpointObserver
#endif
        );
        try
        {
            var checkpoint = candidates.BeginVerification();
            candidates.Collect(nameIds, candidates.BaseTotal(nameIds, ref checkpoint), ref checkpoint);
            return candidates;
        }
        catch
        {
            candidates.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     Gathers the candidate rows of a substring or glob pass when its postings are sparse: at most one in
    ///     <see cref="SparseRowDivisor" /> of the captured rows, counting every delta entry as a possible candidate.
    ///     Returns null when the rows are cheaper to scan: the postings are dense, the block's postings were never built,
    ///     or the pass matched the unnamed rows, which only a row pass finds.
    /// </summary>
    /// <exception cref="InvalidDataException">A posting offset or base row lies outside its region.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    internal static PostingCandidates? GatherIfSparse(BlockFile block, NameQueryMatches names,
        CancellationToken cancellationToken
#if QUERY_TEST_INSTRUMENTATION
        , Action? checkpointObserver = null
#endif
    )
    {
        ArgumentNullException.ThrowIfNull(block);
        ArgumentNullException.ThrowIfNull(names);
        if (!block.PostingsBuilt || names.MatchesUnnamed)
        {
            return null;
        }

        var candidates = new PostingCandidates(block, cancellationToken
#if QUERY_TEST_INSTRUMENTATION
            , checkpointObserver
#endif
        );
        try
        {
            var checkpoint = candidates.BeginVerification();
            var rowTotal = (long)candidates.RowCount + candidates.LinkRowCount;
            var baseTotal = candidates.BaseTotal(names, rowTotal, ref checkpoint);
            if ((baseTotal + candidates._deltaCount) * SparseRowDivisor > rowTotal)
            {
                candidates.Dispose();
                return null;
            }

            candidates.Collect(names.MatchedIdentifiers(), baseTotal, ref checkpoint);
            return candidates;
        }
        catch
        {
            candidates.Dispose();
            throw;
        }
    }

    /// <summary>Whether a row was published when the pass began.</summary>
    internal bool Covers(uint row) =>
        row < RowCount || (LinkLayout.IsLinkRowIndex(row) && row - LinkLayout.FirstRowIndex < LinkRowCount);

    /// <summary>The identifiers an exact name pass matched, for <see cref="Gather" />.</summary>
    internal static uint[] IdentifiersOf(NameQueryMatches names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var identifiers = new uint[names.CandidateCount];
        for (var index = 0; index < identifiers.Length; index++)
        {
            identifiers[index] = names.CandidateAt(index);
        }

        return identifiers;
    }

    /// <summary>How many base rows the identifiers' lists hold, validating each list's offsets; observes the token first.</summary>
    long BaseTotal(ReadOnlySpan<uint> nameIds, ref ScanCheckpoint checkpoint)
    {
        checkpoint.Check();
        var offsets = _block.PostingOffsets;
        var baseTotal = 0L;
        foreach (var nameId in nameIds)
        {
            if (nameId != 0 && nameId <= _baseNameCount)
            {
                var (start, end) = BaseRange(offsets, nameId);
                baseTotal += end - start;
            }
        }

        return baseTotal;
    }

    /// <summary>Totals matched base postings directly from the bitset, returning early once they are dense.</summary>
    long BaseTotal(NameQueryMatches names, long rowTotal, ref ScanCheckpoint checkpoint)
    {
        checkpoint.Check();
        var offsets = _block.PostingOffsets;
        var baseTotal = 0L;
        var words = names.MatchingWords;
        for (var wordIndex = 0; wordIndex < words.Length; wordIndex++)
        {
            var remaining = words[wordIndex];
            while (remaining != 0)
            {
                var nameId = (uint)(wordIndex * 64 + BitOperations.TrailingZeroCount(remaining));
                if (nameId != 0 && nameId <= _baseNameCount)
                {
                    var (start, end) = BaseRange(offsets, nameId);
                    baseTotal += end - start;
                    if ((baseTotal + _deltaCount) * SparseRowDivisor > rowTotal)
                    {
                        return baseTotal;
                    }
                }

                remaining &= remaining - 1;
            }
        }

        return baseTotal;
    }

    void Collect(ReadOnlySpan<uint> nameIds, long baseTotal, ref ScanCheckpoint checkpoint)
    {
        var offsets = _block.PostingOffsets;
        _rows = ArrayPool<uint>.Shared.Rent((int)Math.Min(Math.Max(baseTotal, 16), Array.MaxLength));
        var addedDelta = false;
        foreach (var nameId in nameIds)
        {
            if (nameId == 0)
            {
                AddUnnamedRows(ref checkpoint);
                continue;
            }

            if (nameId <= _baseNameCount)
            {
                var (start, end) = BaseRange(offsets, nameId);
                AddBaseRows(_block.PostingRows.Slice((int)start, (int)(end - start)), ref checkpoint);
            }

            addedDelta |= AddDeltaRows(nameId, ref checkpoint);
        }

        if (nameIds.Length > 1 || addedDelta)
        {
            SortAndDeduplicate();
        }
    }

    (uint Start, uint End) BaseRange(ReadOnlySpan<uint> offsets, uint nameId)
    {
        var start = offsets[(int)nameId];
        var end = offsets[(int)nameId + 1];
        if (start > end || end > _baseRowCount)
        {
            throw Corrupt($"posting offsets for name {nameId} are [{start}, {end}) against a base of {_baseRowCount} rows");
        }

        return (start, end);
    }

    void AddBaseRows(ReadOnlySpan<uint> list, ref ScanCheckpoint checkpoint)
    {
        while (!list.IsEmpty)
        {
            checkpoint.Check();
            var chunk = list[..Math.Min(list.Length, QueryCancellation.Interval)];
            RequireRowsInRegions(chunk);
            EnsureCapacity(_count + chunk.Length);
            chunk.CopyTo(_rows.AsSpan(_count));
            _count += chunk.Length;
            list = list[chunk.Length..];
        }
    }

    // A list ascends, so everything after its last record slot has to be a link row.
    void RequireRowsInRegions(ReadOnlySpan<uint> list)
    {
        var pastSlots = list.IndexOfAnyExceptInRange(0u, _block.SlotCapacity - 1);
        if (pastSlots < 0)
        {
            return;
        }

        var links = list[pastSlots..];
        var invalid = _block.LinkCapacity == 0
            ? 0
            : links.IndexOfAnyExceptInRange(LinkLayout.FirstRowIndex, LinkLayout.FirstRowIndex + _block.LinkCapacity - 1);
        if (invalid >= 0)
        {
            throw Corrupt($"a posting row is {links[invalid]}, past the {_block.SlotCapacity} slots and outside the {_block.LinkCapacity} link rows");
        }
    }

    bool AddDeltaRows(uint nameId, ref ScanCheckpoint checkpoint)
    {
        var heads = _block.DeltaHeads;
        var entries = _block.DeltaEntries;
        var index = Volatile.Read(ref heads[(int)(nameId & (_block.BucketCount - 1))]);
        var added = false;
        while (index != 0)
        {
            checkpoint.Step();

            // An index past the published count is unreachable storage or damage: the walk ends as not found, like a
            // damaged name chain.
            if (index > _block.DeltaEntryCount || index >= entries.Length)
            {
                break;
            }

            var entry = entries[(int)index];
            if (index <= _deltaCount && entry.NameId == nameId && Covers(entry.Row))
            {
                Append(entry.Row);
                added = true;
            }

            if (entry.Next >= index)
            {
                break;
            }

            index = entry.Next;
        }

        return added;
    }

    void AddUnnamedRows(ref ScanCheckpoint checkpoint)
    {
        AddUnnamedRows(_block.Rows[..(int)RowCount], 0, ref checkpoint);
        AddUnnamedRows(_block.LinkRows[..(int)LinkRowCount], LinkLayout.FirstRowIndex, ref checkpoint);
    }

    void AddUnnamedRows(ReadOnlySpan<FileRow> rows, uint firstRowIndex, ref ScanCheckpoint checkpoint)
    {
        for (var rowIndex = 0; rowIndex < rows.Length; rowIndex++)
        {
            checkpoint.Step();
            var descriptor = FileRow.ReadDescriptorWord(in rows[rowIndex]);
            if (FileRow.DescriptorNameId(descriptor) == 0 && (FileRow.DescriptorFlags(descriptor) & RowFlags.InUse) != 0)
            {
                Append(firstRowIndex + (uint)rowIndex);
            }
        }
    }

    void Append(uint row)
    {
        EnsureCapacity(_count + 1);
        _rows[_count++] = row;
    }

    /// <summary>Grows the rented buffer, at least doubling, so the base lists and the deltas of several names fit.</summary>
    void EnsureCapacity(int needed)
    {
        if (needed <= _rows.Length)
        {
            return;
        }

        var grown = ArrayPool<uint>.Shared.Rent(Math.Max(needed, (int)Math.Min((long)_rows.Length * 2, Array.MaxLength)));
        _rows.AsSpan(0, _count).CopyTo(grown);
        ArrayPool<uint>.Shared.Return(_rows);
        _rows = grown;
    }

    InvalidDataException Corrupt(string failure)
    {
        var message = $"Block file '{_block.Path}' has a corrupt posting region: {failure}.";
        DiagnosticsReport.Send(_block.Diagnostics, message);
        return new InvalidDataException(message);
    }

    public void Dispose()
    {
        var rows = Interlocked.Exchange(ref _rows, []);
        if (rows.Length > 0)
        {
            ArrayPool<uint>.Shared.Return(rows);
        }

        _count = 0;
    }
}
