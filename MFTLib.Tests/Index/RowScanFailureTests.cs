using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Failure paths of the row-scan core: how a parallel scan reports a cancelled or faulted worker, which
///     candidate rows are skipped, and that a scan that fails while it is being built returns what it had rented.
/// </summary>
[TestClass]
[DoNotParallelize]
public class RowScanFailureTests
{
    static readonly DateTime Moment = new(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc);

    public TestContext TestContext { get; set; } = null!;

    /// <summary>
    ///     Throws from the two chosen rows, each only once every participant of the barrier has reached its row, so the
    ///     workers that fail are decided by the test and not by scheduling. Every other row is rejected.
    /// </summary>
    struct ThrowingFilter(uint cancelledRow, uint faultedRow, Barrier arrivals, CancellationToken cancellationToken)
        : IRowFilter<EmptyMatch>
    {
        [SuppressMessage("Roslynator", "RCS1242",
            Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
        public readonly bool TryMatch(in FileRow row, uint rowIndex, out EmptyMatch match)
        {
            match = default;
            if (rowIndex != cancelledRow && rowIndex != faultedRow)
            {
                return false;
            }

            arrivals.SignalAndWait(cancellationToken);
            throw rowIndex == cancelledRow
                ? new OperationCanceledException("a worker was cancelled")
                : new InvalidDataException("a worker faulted");
        }
    }

    struct CollectRowIndexSink(List<uint> rowIndexes) : IRowSink<EmptyMatch>
    {
        [SuppressMessage("Roslynator", "RCS1242",
            Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
        public readonly bool Accept(in FileRow row, uint rowIndex, in EmptyMatch match)
        {
            rowIndexes.Add(rowIndex);
            return true;
        }
    }

    struct AcceptAllFilter : IRowFilter<EmptyMatch>
    {
        [SuppressMessage("Roslynator", "RCS1242",
            Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
        public readonly bool TryMatch(in FileRow row, uint rowIndex, out EmptyMatch match)
        {
            match = default;
            return true;
        }
    }

    static RootBlock Build(SyntheticBlockBuilder builder, int rowCount, string? rowName = null)
    {
        var root = builder.AddRoot();
        for (var row = 0; row < rowCount; row++)
        {
            builder.AddRow(rowName ?? "pad.txt", root, RowFlags.InUse, 1, Moment, sequenceNumber: 0);
        }

        builder.Complete(Moment);
        return new RootBlock(new VolumeKey('T'), builder.OpenForReading(out _)!,
            rootDirectoryPath: TestRootDirectory.For('T'));
    }

    static (uint First, uint Last) FirstAndLastPartitionStart(uint rowCount)
    {
        var partitions = ScanPartitioning.Partition(rowCount, Environment.ProcessorCount);
        return (partitions[0].StartRow, partitions[^1].StartRow);
    }

    [TestMethod]
    public async Task ParallelScan_WorkerCancelledMidFlight_SurfacesOperationCanceled()
    {
        if (Environment.ProcessorCount < 2)
        {
            Assert.Inconclusive("A parallel scan needs at least two processors.");
        }

        const int rowCount = (int)ScanPartitioning.SingleThreadedRowThreshold + 256;
        using var builder = new SyntheticBlockBuilder(slotCapacity: rowCount + 16, namePoolCapacity: rowCount * 16);
        var rootBlock = Build(builder, rowCount);
        try
        {
            var pinned = PinnedRootBlock.Current(rootBlock);
            using var scan = RootRowScan.ForQuery(pinned, new SearchQuery(null), null, null,
                TestContext.CancellationToken);
            var (first, _) = FirstAndLastPartitionStart(scan.RowCount);
            using var barrier = new Barrier(1);
            var filter = new ThrowingFilter(first, uint.MaxValue, barrier, TestContext.CancellationToken);

            Assert.ThrowsExactly<OperationCanceledException>(() =>
                RowScanCore.RunPush(scan, filter, []));
        }
        finally
        {
            await new[] { rootBlock }.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task ParallelScan_OneWorkerFaultedAndOneCancelled_SurfacesTheFault()
    {
        if (Environment.ProcessorCount < 2)
        {
            Assert.Inconclusive("A parallel scan needs at least two processors.");
        }

        const int rowCount = (int)ScanPartitioning.SingleThreadedRowThreshold + 256;
        using var builder = new SyntheticBlockBuilder(slotCapacity: rowCount + 16, namePoolCapacity: rowCount * 16);
        var rootBlock = Build(builder, rowCount);
        try
        {
            var pinned = PinnedRootBlock.Current(rootBlock);
            using var scan = RootRowScan.ForQuery(pinned, new SearchQuery(null), null, null,
                TestContext.CancellationToken);
            var (first, last) = FirstAndLastPartitionStart(scan.RowCount);
            using var barrier = new Barrier(2);
            var filter = new ThrowingFilter(first, last, barrier, TestContext.CancellationToken);

            Assert.ThrowsExactly<InvalidDataException>(() =>
                RowScanCore.RunPush(scan, filter, []));
        }
        finally
        {
            await new[] { rootBlock }.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task RunCandidates_RowAtOrPastTheScannedRowCount_IsSkipped()
    {
        using var builder = new SyntheticBlockBuilder();
        var rootBlock = Build(builder, rowCount: 3);
        try
        {
            var block = rootBlock.Block;
            var visited = new List<uint>();
            var filter = new AcceptAllFilter();
            var sink = new CollectRowIndexSink(visited);
            var checkpoint = new ScanCheckpoint(TestContext.CancellationToken);
            var rows = block.Rows[..(int)block.Header.RowCount];

            // The row count is 4 (root plus three): index 4 is the first one outside it.
            var consumed = RowScanCore.RunCandidates<AcceptAllFilter, CollectRowIndexSink, EmptyMatch>(
                rows, [1u, 4u, uint.MaxValue, 3u], ref filter, ref sink, ref checkpoint);

            Assert.AreSequenceEqual([1u, 3u], visited);
            Assert.AreEqual(4, consumed);
        }
        finally
        {
            await new[] { rootBlock }.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task ForQuery_LaterStepThrows_ReturnsTheRentedPostingCandidates()
    {
        using var builder = new SyntheticBlockBuilder();
        var rootBlock = Build(builder, rowCount: 3, rowName: "needle.txt");
        var directoryView = ViewRoot.ForDirectory(TestRootDirectory.For('T'), RootKind.LiveVolume,
            TestRootDirectory.For('T'));
        var viewBlock = new RootBlock(new VolumeKey('T'), rootBlock.Block,
            rootDirectoryPath: TestRootDirectory.For('T'), view: directoryView);
        try
        {
            var query = new SearchQuery("needle.txt", NameMatchMode.Exact);
            var rented = RentedRowsOf(rootBlock, query);

            // A directory view with no admitted row fails after the candidates were gathered.
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                RootRowScan.ForQuery(PinnedRootBlock.Current(viewBlock), query, null, null,
                    TestContext.CancellationToken));

            var reRented = ArrayPool<uint>.Shared.Rent(rented.Length);
            try
            {
                Assert.AreSame(rented, reRented,
                    "The failed scan returned its candidates to the pool.");
            }
            finally
            {
                ArrayPool<uint>.Shared.Return(reRented);
            }
        }
        finally
        {
            await new[] { rootBlock }.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task ForExactNames_LaterStepThrows_ReturnsTheRentedPostingCandidates()
    {
        using var builder = new SyntheticBlockBuilder();
        var rootBlock = Build(builder, rowCount: 3, rowName: "needle.txt");
        var directoryView = ViewRoot.ForDirectory(TestRootDirectory.For('T'), RootKind.LiveVolume,
            TestRootDirectory.For('T'));
        var viewBlock = new RootBlock(new VolumeKey('T'), rootBlock.Block,
            rootDirectoryPath: TestRootDirectory.For('T'), view: directoryView);
        try
        {
            string[] requested = ["needle.txt"];
            var filter = new SearchQuery(null);
            using var poolEvents = new CandidatePoolListener();

            Assert.ThrowsExactly<InvalidOperationException>(() =>
                RootRowScan.ForExactNames(PinnedRootBlock.Current(viewBlock), requested, filter, null, null,
                    TestContext.CancellationToken));

            Assert.HasCount(1, poolEvents.Rented, "The scan rented one posting candidate buffer before failing.");
            Assert.AreSequenceEqual(poolEvents.Rented, poolEvents.Returned,
                "The failed scan returned its candidates to the pool.");
        }
        finally
        {
            await new[] { rootBlock }.ReleaseNowAsync();
        }
    }

    sealed class CandidatePoolListener : EventListener
    {
        readonly int _threadId = Environment.CurrentManagedThreadId;
        readonly int _poolId = ArrayPool<uint>.Shared.GetHashCode();

        internal List<(int Identifier, int Length)> Rented { get; } = [];
        internal List<(int Identifier, int Length)> Returned { get; } = [];

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "System.Buffers.ArrayPoolEventSource")
            {
                EnableEvents(eventSource, EventLevel.Verbose);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (Environment.CurrentManagedThreadId != _threadId ||
                eventData.Payload is not [int identifier, int length, int poolId, ..] || poolId != _poolId)
            {
                return;
            }

            // SharedArrayPool reports both operations synchronously, even when it drops a returned buffer.
            switch (eventData.EventName)
            {
                case "BufferRented":
                    Rented.Add((identifier, length));
                    break;
                case "BufferReturned":
                    Returned.Add((identifier, length));
                    break;
            }
        }
    }

    static uint[] RentedRowsOf(RootBlock rootBlock, SearchQuery query)
    {
        using var scan = RootRowScan.ForQuery(PinnedRootBlock.Current(rootBlock), query, null, null,
            CancellationToken.None);
        return scan.Candidates!.Rows.Array!;
    }

    [TestMethod]
    public async Task EnumerateRows_CurrentBeforeMoveNext_ThrowsInvalidOperation()
    {
        using var fixture = new TwoRootQueryFixture();
        await using var index = await fixture.OpenAsync();

        using var enumerator = index.EnumerateRows(new SearchQuery(null), TestContext.CancellationToken)
            .GetEnumerator();
        try
        {
            _ = enumerator.Current;
            Assert.Fail("Expected InvalidOperationException from Current before MoveNext.");
        }
        catch (InvalidOperationException)
        {
        }
    }
}
