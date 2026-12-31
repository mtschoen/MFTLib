using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace MFTLib.Index;

/// <summary>
///     The single internal row-scan core shared by <c>Search</c>, <c>SearchExactNames</c>, <c>Children</c>,
///     <c>Enumerate</c>, and <c>EnumerateRows</c>. Struct-constrained filter and sink type arguments let Tier 1
///     RyuJIT specialize each loop with zero interface dispatch, boxing, or per-row delegates.
/// </summary>
static class RowScanCore
{
    /// <summary>
    ///     Scans table rows in <c>[start, min(end, rows.Length))</c>, stepping <paramref name="checkpoint" />
    ///     on every examined row (including rejects and empty ranges).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint RunTable<TFilter, TSink, TMatch>(ReadOnlySpan<FileRow> rows, uint start, uint end,
        ref TFilter filter, ref TSink sink, ref ScanCheckpoint checkpoint)
        where TFilter : struct, IRowFilter<TMatch>
        where TSink : struct, IRowSink<TMatch>
    {
        var clampedEnd = (int)Math.Min(end, (uint)rows.Length);
        if (start >= (uint)clampedEnd)
        {
            checkpoint.Step();
            return (uint)clampedEnd;
        }

        for (var rowIndex = (int)start; rowIndex < clampedEnd; rowIndex++)
        {
            checkpoint.Step();
            ref readonly var row = ref rows[rowIndex];
            if (filter.TryMatch(in row, (uint)rowIndex, out var match) &&
                !sink.Accept(in row, (uint)rowIndex, in match))
            {
                return (uint)(rowIndex + 1);
            }
        }

        return (uint)clampedEnd;
    }

    /// <summary>
    ///     Scans <paramref name="candidates" /> against the captured <paramref name="rows" /> of both regions, stepping
    ///     <paramref name="checkpoint" /> on every examined candidate (including out-of-range, rejects, and empty slices),
    ///     and returns how many candidates were consumed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int RunCandidates<TFilter, TSink, TMatch>(CapturedRows rows,
        ReadOnlySpan<uint> candidates, ref TFilter filter, ref TSink sink, ref ScanCheckpoint checkpoint)
        where TFilter : struct, IRowFilter<TMatch>
        where TSink : struct, IRowSink<TMatch>
    {
        if (candidates.IsEmpty)
        {
            checkpoint.Step();
            return 0;
        }

        for (var index = 0; index < candidates.Length; index++)
        {
            checkpoint.Step();
            var rowIndex = candidates[index];
            if (!rows.Contains(rowIndex))
            {
                continue;
            }

            ref readonly var row = ref rows[rowIndex];
            if (filter.TryMatch(in row, rowIndex, out var match) &&
                !sink.Accept(in row, rowIndex, in match))
            {
                return index + 1;
            }
        }

        return candidates.Length;
    }

    /// <summary>
    ///     Pulls the next matching record row from <paramref name="cursor" />, for a scan without candidates. Kept apart
    ///     from <see cref="PullNextCandidate" />, because code for both would hold the sink in memory instead of a register.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool PullNextRecord<TFilter, TSink>(RootRowScan scan, ReadOnlySpan<FileRow> records, ref uint cursor,
        ref TFilter filter, ref TSink sink, ref ScanCheckpoint checkpoint)
        where TFilter : struct, IRowFilter<EmptyMatch>
        where TSink : struct, IRowPullSink
    {
        var boundedRecords = records[..(int)Math.Min(scan.RowCount, (uint)records.Length)];
        cursor = RunTable<TFilter, TSink, EmptyMatch>(
            boundedRecords, cursor, scan.RowCount, ref filter, ref sink, ref checkpoint);
        return sink.Found;
    }

    /// <summary>Pulls the next matching row of either region from the candidates, where <paramref name="cursor" /> counts candidates.</summary>
    internal static bool PullNextCandidate<TFilter, TSink>(RootRowScan scan, PostingCandidates candidates,
        ref uint cursor, ref TFilter filter, ref TSink sink, ref ScanCheckpoint checkpoint)
        where TFilter : struct, IRowFilter<EmptyMatch>
        where TSink : struct, IRowPullSink
    {
        var start = (int)Math.Min(cursor, (uint)candidates.Count);
        var consumed = RunCandidates<TFilter, TSink, EmptyMatch>(
            scan.CaptureRows(), candidates.Rows.AsSpan(start), ref filter, ref sink, ref checkpoint);
        cursor = (uint)(start + consumed);
        return sink.Found;
    }

    /// <summary>
    ///     Push driver for materialized <see cref="FileEntry" /> lists (<c>Search</c> and <c>Children</c>),
    ///     preserving the table (&lt; 32,768 serial) and candidate (&lt;= 65,536 serial) partitioning thresholds.
    /// </summary>
    internal static void RunPush<TFilter>(RootRowScan scan, TFilter filter, List<FileEntry> destination)
        where TFilter : struct, IRowFilter<EmptyMatch>
    {
        if (scan.Candidates is { } candidates)
        {
            RunPushCandidates(scan, candidates, filter, destination);
            return;
        }

        RunPushTable(scan, filter, destination);
    }

    /// <summary>
    ///     Push driver for multi-name <c>SearchExactNames</c>, preserving the &lt;= 65,536 serial / &gt; 65,536
    ///     parallel candidate policy and ascending row order per requested name.
    /// </summary>
    internal static void RunPushExactNames(RootRowScan scan, ExactNamesRowFilter filter, List<FileEntry>[] destinations)
    {
        var candidates = scan.Candidates ??
            throw new InvalidOperationException("Exact-name scan requires gathered posting candidates.");
        if (candidates.Count <= PostingCandidates.ParallelVerificationThreshold)
        {
            var rows = scan.CaptureRows();
            var checkpoint = scan.CreateCheckpoint();
            var sink = new ExactNamesSink(scan.Pinned, destinations);
            RunCandidates<ExactNamesRowFilter, ExactNamesSink, ExactNameMatches>(
                rows, candidates.Rows, ref filter, ref sink, ref checkpoint);
            return;
        }

        var partitions = ScanPartitioning.Partition((uint)candidates.Count, Environment.ProcessorCount);
        var perPartition = new List<FileEntry>[partitions.Count][];
        RunParallel(partitions.Count, index =>
        {
            var (start, end) = partitions[index];
            var local = Array.ConvertAll(destinations, static _ => new List<FileEntry>());
            var rows = scan.CaptureRows();
            var localFilter = filter;
            var sink = new ExactNamesSink(scan.Pinned, local);
            var checkpoint = scan.CreateCheckpoint();
            RunCandidates<ExactNamesRowFilter, ExactNamesSink, ExactNameMatches>(
                rows, candidates.Rows.AsSpan((int)start, (int)(end - start)),
                ref localFilter, ref sink, ref checkpoint);
            perPartition[index] = local;
        }, scan.CancellationToken);

        foreach (var local in perPartition)
        {
            foreach (var (merged, partitionEntries) in destinations.Zip(local))
            {
                merged.AddRange(partitionEntries);
            }
        }
    }

    static void RunPushTable<TFilter>(RootRowScan scan, TFilter filter, List<FileEntry> destination)
        where TFilter : struct, IRowFilter<EmptyMatch>
    {
        var partitionCount = ScanPartitioning.DefaultPartitionCount(scan.RowCount);
        if (partitionCount == 1)
        {
            var rows = scan.CaptureRows().Records;
            var checkpoint = scan.CreateCheckpoint();
            var sink = new EntryListSink(scan.Pinned, destination);
            RunTable<TFilter, EntryListSink, EmptyMatch>(rows, 0, scan.RowCount, ref filter, ref sink, ref checkpoint);
            return;
        }

        var partitions = ScanPartitioning.Partition(scan.RowCount, partitionCount);
        var perPartition = new List<FileEntry>[partitions.Count];
        RunParallel(partitions.Count, index =>
        {
            var (start, end) = partitions[index];
            var local = new List<FileEntry>();
            var rows = scan.CaptureRows().Records;
            var localFilter = filter;
            var sink = new EntryListSink(scan.Pinned, local);
            var checkpoint = scan.CreateCheckpoint();
            RunTable<TFilter, EntryListSink, EmptyMatch>(rows, start, end, ref localFilter, ref sink, ref checkpoint);
            perPartition[index] = local;
        }, scan.CancellationToken);

        foreach (var local in perPartition)
        {
            destination.AddRange(local);
        }
    }

    static void RunPushCandidates<TFilter>(RootRowScan scan, PostingCandidates candidates, TFilter filter,
        List<FileEntry> destination)
        where TFilter : struct, IRowFilter<EmptyMatch>
    {
        if (candidates.Count <= PostingCandidates.ParallelVerificationThreshold)
        {
            var rows = scan.CaptureRows();
            var checkpoint = scan.CreateCheckpoint();
            var sink = new EntryListSink(scan.Pinned, destination);
            RunCandidates<TFilter, EntryListSink, EmptyMatch>(
                rows, candidates.Rows, ref filter, ref sink, ref checkpoint);
            return;
        }

        var partitions = ScanPartitioning.Partition((uint)candidates.Count, Environment.ProcessorCount);
        var perPartition = new List<FileEntry>[partitions.Count];
        RunParallel(partitions.Count, index =>
        {
            var (start, end) = partitions[index];
            var local = new List<FileEntry>();
            var rows = scan.CaptureRows();
            var localFilter = filter;
            var sink = new EntryListSink(scan.Pinned, local);
            var checkpoint = scan.CreateCheckpoint();
            RunCandidates<TFilter, EntryListSink, EmptyMatch>(
                rows, candidates.Rows.AsSpan((int)start, (int)(end - start)),
                ref localFilter, ref sink, ref checkpoint);
            perPartition[index] = local;
        }, scan.CancellationToken);

        foreach (var local in perPartition)
        {
            destination.AddRange(local);
        }
    }

    static void RunParallel(int partitionCount, Action<int> runPartition, CancellationToken cancellationToken)
    {
        // Pass the token on ParallelOptions so cancellation propagates as one OperationCanceledException,
        // and unwrap non-cancellation worker faults from AggregateException so parallel and serial paths throw identically.
        var options = new ParallelOptions { CancellationToken = cancellationToken };
        try
        {
            Parallel.For(0, partitionCount, options, runPartition);
        }
        catch (AggregateException aggregate)
        {
            Exception? firstNonCancellation = null;
            OperationCanceledException? firstCancellation = null;
            foreach (var inner in aggregate.Flatten().InnerExceptions)
            {
                if (inner is OperationCanceledException canceled)
                {
                    firstCancellation ??= canceled;
                }
                else
                {
                    firstNonCancellation ??= inner;
                }
            }

            if (firstNonCancellation is not null)
            {
                ExceptionDispatchInfo.Capture(firstNonCancellation).Throw();
            }

            if (firstCancellation is not null)
            {
                ExceptionDispatchInfo.Capture(firstCancellation).Throw();
            }

            throw;
        }

        cancellationToken.ThrowIfCancellationRequested();
    }
}
