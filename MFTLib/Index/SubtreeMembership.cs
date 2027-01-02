using System.Buffers;
using System.Runtime.CompilerServices;

namespace MFTLib.Index;

/// <summary>
///     Answers "is this row inside the subtree rooted at the anchor row?" for every row of one query over one root
///     block, climbing each directory's ancestry once instead of once per file. Two bit sets cache the verdicts: a
///     row's bit in <c>known</c> says its verdict was decided, its bit in <c>inside</c> says what it was.
/// </summary>
/// <remarks>
///     <para>
///         The cache is shared by a query's parallel partitions. A writer publishes a row's <c>inside</c> bit with
///         <see cref="Interlocked.Or(ref ulong, ulong)" /> before it publishes the row's <c>known</c> bit, and a reader
///         reads <c>known</c> with <see cref="Volatile.Read(ref readonly ulong)" /> before it reads <c>inside</c>, so a reader that sees
///         <c>known</c> also sees the final <c>inside</c>. Verdicts are deterministic for a fixed block, so two
///         writers racing on one row publish the same bits.
///     </para>
///     <para>
///         The row count is captured at construction: a live watch can append rows while the query runs, and a
///         row at or past the captured count is answered by climbing without caching.
///     </para>
/// </remarks>
sealed class SubtreeMembership : IDisposable
{
    // A cached distance this large means "at least this far": a byte per row keeps the cache small, and only chains
    // deeper than this, which are rare, climb uncached past it.
    const byte SaturatedDistance = byte.MaxValue;

    readonly BlockFile _block;
    readonly uint _anchorRow;
    readonly uint _rowCount;
    readonly SubtreeMembership? _outer;
    ulong[]? _known;
    ulong[]? _inside;
    byte[]? _depth;
#if QUERY_TEST_INSTRUMENTATION
    long _parentReads;
#endif

    /// <summary>Tests membership in the subtree of one row of <paramref name="block" />.</summary>
    /// <param name="block">The block whose parent column is climbed.</param>
    /// <param name="anchorRow">The row whose subtree is tested.</param>
    /// <param name="outer">A restriction every member must also satisfy (a directory view); owned and disposed with this one.</param>
    internal SubtreeMembership(BlockFile block, uint anchorRow, SubtreeMembership? outer = null)
    {
        _block = block;
        _anchorRow = anchorRow;
        _outer = outer;
        _rowCount = block.Header.RowCount;
        var wordCount = (int)(((long)_rowCount + 63) / 64);
        _known = Rent(wordCount);
        _inside = Rent(wordCount);
        _depth = ArrayPool<byte>.Shared.Rent(Math.Max((int)_rowCount, 1));
    }

#if QUERY_TEST_INSTRUMENTATION
    /// <summary>
    ///     Parent-column reads made while climbing. Exact only when one thread calls <see cref="Contains" />; the
    ///     parallel partitions race on it, and no decision reads it.
    /// </summary>
    internal long ParentReads => _parentReads;

    /// <summary>Observes a row after its inside verdict is stored and before its known bit is published.</summary>
    internal Action<uint>? BeforeKnownPublication { get; set; }
#endif

    static ulong[] Rent(int wordCount)
    {
        var words = ArrayPool<ulong>.Shared.Rent(Math.Max(wordCount, 1));
        Array.Clear(words, 0, wordCount);
        return words;
    }

    /// <summary>
    ///     Whether <paramref name="row" /> is the anchor or lies below it in the block's parent chain, and below the
    ///     outer restriction when there is one.
    /// </summary>
    /// <exception cref="InvalidDataException">
    ///     The parent chain from <paramref name="row" /> does not end within
    ///     <see cref="BlockLayout.MaximumPathDepth" /> hops and is not a cycle. The verdict cache stores each row's
    ///     distance to its chain's end (saturating, so a deeper row climbs uncached), so this does not depend on the
    ///     order rows are asked in.
    /// </exception>
    internal bool Contains(uint row) => (_outer is null || _outer.Contains(row)) && ContainsBelowAnchor(row);

    bool ContainsBelowAnchor(uint row)
    {
        if (TryReadVerdict(row, out var verdict, out var distance))
        {
            return distance == SaturatedDistance ? ClimbWithoutCache(row) : verdict;
        }

        var isDirectory = row < _rowCount && IndexNavigation.IsParentRow(in _block.RowAt(row));
        if (!TryReadParent(row, out var parent))
        {
            if (isDirectory)
            {
                Record(row, verdict: false, distance: 0);
            }

            return false;
        }

        if (!TryReadVerdict(parent, out verdict, out distance))
        {
            return ClimbAndRecord(row, parent, isDirectory);
        }

        if (distance == SaturatedDistance)
        {
            return ClimbWithoutCache(row);
        }

        if (isDirectory)
        {
            Record(row, verdict, distance + 1);
        }

        return verdict;
    }

    [SkipLocalsInit]
    unsafe bool ClimbAndRecord(uint row, uint parent, bool isDirectory)
    {
        var visited = new ParentChainBuffer(stackalloc uint[ParentChainBuffer.StackCapacity]);
        if (isDirectory)
        {
            visited.Add(row);
        }

        if (!TryClimbToVerdict(parent, ref visited, out var verdict, out var endDistance) ||
            endDistance > BlockLayout.MaximumPathDepth)
        {
            // A climb that ran out of hops, met a cycle, reached a row whose cached distance saturated, or whose
            // cached tail makes the chain longer than the cap is answered by one uncached climb, so the answer (a
            // cycle is outside, a chain deeper than the cap throws) never depends on which rows were asked first,
            // and nothing is recorded from it.
            return ClimbWithoutCache(row);
        }

        // The first recorded directory is one hop in when the starting row was not recorded.
        var distance = isDirectory ? endDistance : endDistance - 1;
        foreach (var directory in visited.Values)
        {
            if (directory < _rowCount)
            {
                Record(directory, verdict, distance);
            }

            distance--;
        }

        return verdict;
    }

    bool TryReadVerdict(uint row, out bool verdict, out int distance)
    {
        var known = _known ?? throw new ObjectDisposedException(nameof(SubtreeMembership));
        distance = 0;
        if (row == _anchorRow)
        {
            verdict = true;
            return true;
        }

        if (row < _rowCount)
        {
            var bit = 1UL << (int)(row & 63);
            var word = (int)(row >> 6);
            if ((Volatile.Read(ref known[word]) & bit) != 0)
            {
                var inside = _inside ?? throw new ObjectDisposedException(nameof(SubtreeMembership));
                var depth = _depth ?? throw new ObjectDisposedException(nameof(SubtreeMembership));
                verdict = (Volatile.Read(ref inside[word]) & bit) != 0;
                distance = depth[row];
                return true;
            }
        }

        verdict = false;
        return false;
    }

    bool TryReadParent(uint row, out uint parent)
    {
#if QUERY_TEST_INSTRUMENTATION
        _parentReads++;
#endif
        return IndexNavigation.TryGetParentRow(_block, row, out parent);
    }

    // Starts one hop in, at the first parent. endDistance includes that hop and any cached tail.
    bool TryClimbToVerdict(uint current, ref ParentChainBuffer visited, out bool verdict, out int endDistance)
    {
        endDistance = 0;
        for (var hops = 1; hops <= BlockLayout.MaximumPathDepth; hops++)
        {
            if (TryReadVerdict(current, out verdict, out var distance))
            {
                endDistance = hops + distance;
                return distance != SaturatedDistance;
            }

            // Past the stack storage a repeat is a cycle; a shorter cycle is caught once the climb reaches that length.
            if (hops == BlockLayout.MaximumPathDepth ||
                (visited.Count >= ParentChainBuffer.StackCapacity && visited.Contains(current)))
            {
                return false;
            }

            visited.Add(current);
            if (!TryReadParent(current, out current))
            {
                endDistance = hops;
                return true;
            }
        }

        verdict = false;
        return false;
    }

    // The uncached climb: the anchor within the cap is inside, a top is outside, a row repeating within the cap is a
    // cycle and outside, and a chain still made of new rows after the cap throws.
    [SkipLocalsInit]
    unsafe bool ClimbWithoutCache(uint row)
    {
        var seen = new ParentChainBuffer(stackalloc uint[ParentChainBuffer.StackCapacity]);
        var current = row;
        for (var hops = 0; hops <= BlockLayout.MaximumPathDepth; hops++)
        {
            if (current == _anchorRow)
            {
                return true;
            }

            if (seen.Contains(current))
            {
                return false;
            }

            seen.Add(current);
            if (hops == BlockLayout.MaximumPathDepth)
            {
                break;
            }

            if (!IndexNavigation.TryGetParentRow(_block, current, out current))
            {
                return false;
            }
        }

        if (!IndexNavigation.TryGetParentRow(_block, current, out _))
        {
            return false;
        }

        throw new InvalidDataException(
            $"Parent chain for row {row} exceeds the supported depth of {BlockLayout.MaximumPathDepth} hops.");
    }

    void Record(uint row, bool verdict, int distance)
    {
        var known = _known ?? throw new ObjectDisposedException(nameof(SubtreeMembership));
        var inside = _inside ?? throw new ObjectDisposedException(nameof(SubtreeMembership));
        var depth = _depth ?? throw new ObjectDisposedException(nameof(SubtreeMembership));
        depth[row] = (byte)Math.Min(distance, SaturatedDistance);
        var bit = 1UL << (int)(row & 63);
        var word = (int)(row >> 6);
        if (verdict)
        {
            Interlocked.Or(ref inside[word], bit);
        }

#if QUERY_TEST_INSTRUMENTATION
        BeforeKnownPublication?.Invoke(row);
#endif
        // The depth byte is written before `known` is published, and read only after `known` is seen.
        Interlocked.Or(ref known[word], bit);
    }

    public void Dispose()
    {
        var known = Interlocked.Exchange(ref _known, null);
        var inside = Interlocked.Exchange(ref _inside, null);
        var depth = Interlocked.Exchange(ref _depth, null);
        _outer?.Dispose();
        if (known is not null)
        {
            ArrayPool<ulong>.Shared.Return(known);
        }

        if (inside is not null)
        {
            ArrayPool<ulong>.Shared.Return(inside);
        }

        if (depth is not null)
        {
            ArrayPool<byte>.Shared.Return(depth);
        }
    }
}
