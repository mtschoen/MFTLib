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
sealed class PostingCandidates : IDisposable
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
    }

    /// <summary>The row count captured with the pass; rows at or beyond it are outside the query.</summary>
    internal uint RowCount { get; }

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

        var nameIds = names.MatchedIdentifiers();
        var candidates = new PostingCandidates(block, cancellationToken
#if QUERY_TEST_INSTRUMENTATION
            , checkpointObserver
#endif
        );
        try
        {
            var checkpoint = candidates.BeginVerification();
            var baseTotal = candidates.BaseTotal(nameIds, ref checkpoint);
            if ((baseTotal + candidates._deltaCount) * SparseRowDivisor > candidates.RowCount)
            {
                candidates.Dispose();
                return null;
            }

            candidates.Collect(nameIds, baseTotal, ref checkpoint);
            return candidates;
        }
        catch
        {
            candidates.Dispose();
            throw;
        }
    }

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
        var slotCapacity = _block.SlotCapacity;
        while (!list.IsEmpty)
        {
            checkpoint.Check();
            var chunk = list[..Math.Min(list.Length, QueryCancellation.Interval)];
            var invalid = chunk.IndexOfAnyExceptInRange(0u, slotCapacity - 1);
            if (invalid >= 0)
            {
                throw Corrupt($"a posting row is {chunk[invalid]}, past the {slotCapacity} slots");
            }

            EnsureCapacity(_count + chunk.Length);
            chunk.CopyTo(_rows.AsSpan(_count));
            _count += chunk.Length;
            list = list[chunk.Length..];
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
            if (index <= _deltaCount && entry.NameId == nameId && entry.Row < RowCount)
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
        var rows = _block.Rows;
        for (var rowIndex = 0u; rowIndex < RowCount; rowIndex++)
        {
            checkpoint.Step();
            var descriptor = FileRow.ReadDescriptorWord(in rows[(int)rowIndex]);
            if (FileRow.DescriptorNameId(descriptor) == 0 && (FileRow.DescriptorFlags(descriptor) & RowFlags.InUse) != 0)
            {
                Append(rowIndex);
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

    void SortAndDeduplicate()
    {
        var span = _rows.AsSpan(0, _count);
        var wordCount = (int)(RowCount / 64) + 1;
        if ((long)_count * BitmapSortDivisor >= wordCount)
        {
            SortThroughRowBitmap(span, wordCount);
            return;
        }

        span.Sort();
        var kept = 0;
        for (var index = 0; index < span.Length; index++)
        {
            if (index == 0 || span[index] != span[index - 1])
            {
                span[kept++] = span[index];
            }
        }

        _count = kept;
    }

    /// <summary>
    ///     Sorts and de-duplicates by marking each row in a bitmap of the captured rows and reading the marks back in
    ///     order: linear in the rows and the candidates, where a comparison sort of a large candidate set is not. A row at
    ///     or beyond the captured row count is dropped here, as verification would skip it.
    /// </summary>
    void SortThroughRowBitmap(Span<uint> span, int wordCount)
    {
        var bitmap = ArrayPool<ulong>.Shared.Rent(wordCount);
        try
        {
            var words = bitmap.AsSpan(0, wordCount);
            words.Clear();
            foreach (var row in span)
            {
                if (row < RowCount)
                {
                    words[(int)(row >> 6)] |= 1UL << (int)(row & 63);
                }
            }

            var kept = 0;
            for (var wordIndex = 0; wordIndex < words.Length; wordIndex++)
            {
                var word = words[wordIndex];
                while (word != 0)
                {
                    span[kept++] = (uint)(wordIndex * 64 + BitOperations.TrailingZeroCount(word));
                    word &= word - 1;
                }
            }

            _count = kept;
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(bitmap);
        }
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
