using System.Diagnostics.CodeAnalysis;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
[SuppressMessage("Design", "CA1001",
    Justification = "Cleanup is [TestCleanup], the MSTest-idiomatic disposal path this test project uses " +
                     "throughout rather than IDisposable on the test class itself.")]
public class RowScanCoreTests
{
    static readonly DateTime Moment = new(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc);

    public TestContext TestContext { get; set; } = null!;

    SyntheticBlockBuilder _builder = null!;
    RootBlock[] _snapshot = null!;

    [TestInitialize]
    public void Initialize()
    {
        _builder = new SyntheticBlockBuilder();
        var root = _builder.AddRoot();
        _builder.AddRow("alpha.txt", root, RowFlags.InUse, 1, Moment, sequenceNumber: 0);
        _builder.AddRow("beta.txt", root, RowFlags.InUse, 2, Moment, sequenceNumber: 0);
        _builder.AddRow("gamma.txt", root, RowFlags.InUse, 3, Moment, sequenceNumber: 0);
        _builder.Complete(Moment);

        var block = _builder.OpenForReading(out _)!;
        _snapshot = [new RootBlock(new VolumeKey('T'), block)];
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _snapshot.ReleaseNowAsync();
        _builder.Dispose();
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

    struct RejectAllFilter : IRowFilter<EmptyMatch>
    {
        [SuppressMessage("Roslynator", "RCS1242",
            Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
        public readonly bool TryMatch(in FileRow row, uint rowIndex, out EmptyMatch match)
        {
            match = default;
            return false;
        }
    }

    readonly struct CollectNamesSink(BlockFile block, List<string> names) : IRowSink<EmptyMatch>
    {
        [SuppressMessage("Roslynator", "RCS1242",
            Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
        public bool Accept(in FileRow row, uint rowIndex, in EmptyMatch match)
        {
            var nameId = FileRow.DescriptorNameId(FileRow.ReadDescriptorWord(in row));
            names.Add(NamePool.Read(block, nameId).ToString());
            return true;
        }
    }

    struct CountSink : IRowSink<EmptyMatch>
    {
        internal int _count;

        [SuppressMessage("Roslynator", "RCS1242",
            Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
        public bool Accept(in FileRow row, uint rowIndex, in EmptyMatch match)
        {
            _count++;
            return true;
        }
    }

    struct CaptureRowSizeSink(uint targetRow) : IRowSink<EmptyMatch>
    {
        internal long _capturedSize;
        internal bool _captured;

        [SuppressMessage("Roslynator", "RCS1242",
            Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
        public bool Accept(in FileRow row, uint rowIndex, in EmptyMatch match)
        {
            if (rowIndex == targetRow)
            {
                _capturedSize = row.Size;
                _captured = true;
                return false;
            }

            return true;
        }
    }

    [TestMethod]
    public void RunTable_VisitsEveryUsedRowInOrder()
    {
        var block = _snapshot[0].Block;
        var names = new List<string>();
        var filter = new AcceptAllFilter();
        var sink = new CollectNamesSink(block, names);
        var checkpoint = new ScanCheckpoint(TestContext.CancellationToken);

        RowScanCore.RunTable<AcceptAllFilter, CollectNamesSink, EmptyMatch>(
            block.Rows[..(int)block.Header.RowCount], 0, (0, block.Header.RowCount), ref filter, ref sink, ref checkpoint);

        Assert.AreSequenceEqual(["", "alpha.txt", "beta.txt", "gamma.txt"], names);
    }

    [TestMethod]
    public void RunTable_StopsAtCapturedRowCountNotSlotCapacity()
    {
        var block = _snapshot[0].Block;
        var filter = new AcceptAllFilter();
        var sink = new CountSink();
        var checkpoint = new ScanCheckpoint(TestContext.CancellationToken);

        RowScanCore.RunTable<AcceptAllFilter, CountSink, EmptyMatch>(
            block.Rows[..(int)block.Header.RowCount], 0, (0, block.Header.RowCount), ref filter, ref sink, ref checkpoint);

        Assert.AreEqual(4, sink._count);
        Assert.IsGreaterThan(4u, block.SlotCapacity);
    }

    [TestMethod]
    public void RunTable_ExposesTheRowByReferenceAndStopsOnSinkFalse()
    {
        var block = _snapshot[0].Block;
        var filter = new AcceptAllFilter();
        var sink = new CaptureRowSizeSink(targetRow: 1);
        var checkpoint = new ScanCheckpoint(TestContext.CancellationToken);

        var next = RowScanCore.RunTable<AcceptAllFilter, CaptureRowSizeSink, EmptyMatch>(
            block.Rows[..(int)block.Header.RowCount], 0, (0, block.Header.RowCount), ref filter, ref sink, ref checkpoint);

        Assert.IsTrue(sink._captured);
        Assert.AreEqual(1L, sink._capturedSize);
        Assert.AreEqual(2u, next);
    }

    [TestMethod]
    public void RunTable_VisitsOnlyItsPartition()
    {
        var block = _snapshot[0].Block;
        var names = new List<string>();
        var filter = new AcceptAllFilter();
        var sink = new CollectNamesSink(block, names);
        var checkpoint = new ScanCheckpoint(TestContext.CancellationToken);

        RowScanCore.RunTable<AcceptAllFilter, CollectNamesSink, EmptyMatch>(
            block.Rows[..(int)block.Header.RowCount], 0, (2, 4), ref filter, ref sink, ref checkpoint);

        Assert.AreSequenceEqual(["beta.txt", "gamma.txt"], names);
    }

    [TestMethod]
    public void RunTable_ClampsAnEndPastRowCount()
    {
        var block = _snapshot[0].Block;
        var filter = new AcceptAllFilter();
        var sink = new CountSink();
        var checkpoint = new ScanCheckpoint(TestContext.CancellationToken);

        var next = RowScanCore.RunTable<AcceptAllFilter, CountSink, EmptyMatch>(
            block.Rows[..(int)block.Header.RowCount], 0, (3, 9999), ref filter, ref sink, ref checkpoint);

        Assert.AreEqual(1, sink._count);
        Assert.AreEqual(4u, next);
    }

    [TestMethod]
    public void RunTable_WithAnEmptyRangeAndACancelledToken_StillObservesTheToken()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var token = cancellation.Token;
        var block = _snapshot[0].Block;

        Assert.ThrowsExactly<OperationCanceledException>(() =>
        {
            var filter = new AcceptAllFilter();
            var sink = new CountSink();
            var checkpoint = new ScanCheckpoint(token);
            RowScanCore.RunTable<AcceptAllFilter, CountSink, EmptyMatch>(
                block.Rows, 0, (0, 0), ref filter, ref sink, ref checkpoint);
        });
    }

    [TestMethod]
    public void RunCandidates_WithAnEmptyRangeAndACancelledToken_StillObservesTheToken()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var token = cancellation.Token;
        var block = _snapshot[0].Block;

        Assert.ThrowsExactly<OperationCanceledException>(() =>
        {
            var filter = new AcceptAllFilter();
            var sink = new CountSink();
            var checkpoint = new ScanCheckpoint(token);
            RowScanCore.RunCandidates<AcceptAllFilter, CountSink, EmptyMatch>(
                new CapturedRows(block.Rows[..(int)block.Header.RowCount], default), ReadOnlySpan<uint>.Empty,
                ref filter, ref sink, ref checkpoint);
        });
    }

    [TestMethod]
    public void ScanCheckpoint_ChecksOnFirstStepAndEveryIntervalStepsIncludingRejects()
    {
        using var cancellation = new CancellationTokenSource();
        var checkpoint = new ScanCheckpoint(cancellation.Token);

        // Step 1 checks immediately and resets to QueryCancellation.Interval (4096).
        checkpoint.Step();
        cancellation.Cancel();

        // Steps 2..4096 do not check yet (4095 remaining decrements before reaching 0).
        for (var step = 1; step < QueryCancellation.Interval; step++)
        {
            checkpoint.Step();
        }

        // Step 4097 (1 + Interval) hits zero and observes cancellation.
        Assert.ThrowsExactly<OperationCanceledException>(() => checkpoint.Step());
    }

    [TestMethod]
    public void RunTable_CountsRejectedRowsTowardCancellationCadence()
    {
        const uint rowCount = (uint)QueryCancellation.Interval + 2;
        using var builder = new SyntheticBlockBuilder(slotCapacity: rowCount + 4, namePoolCapacity: rowCount * 16);
        var root = builder.AddRoot();
        for (var i = 1u; i < rowCount; i++)
        {
            builder.AddRow("r.txt", root, RowFlags.InUse, 1, Moment, sequenceNumber: 0);
        }

        builder.Complete(Moment);
        using var block = builder.OpenForReading(out _)!;
        using var cancellation = new CancellationTokenSource();
        var checkpoint = new ScanCheckpoint(cancellation.Token);
        var filter = new RejectAllFilter();
        var sink = new CountSink();

        // Advance 1 step so the first checkpoint fires while uncancelled, then cancel.
        RowScanCore.RunTable<RejectAllFilter, CountSink, EmptyMatch>(
            block.Rows[..(int)rowCount], 0, (0, 1), ref filter, ref sink, ref checkpoint);
        cancellation.Cancel();

        Assert.ThrowsExactly<OperationCanceledException>(() =>
        {
            var localFilter = new RejectAllFilter();
            var localSink = new CountSink();
            var localCheckpoint = checkpoint;
            RowScanCore.RunTable<RejectAllFilter, CountSink, EmptyMatch>(
                block.Rows[..(int)rowCount], 0, (1, rowCount), ref localFilter, ref localSink, ref localCheckpoint);
        });
        Assert.AreEqual(0, sink._count);
    }

    [TestMethod]
    public async Task ParallelSearch_UnwrapsWorkerFaultFromAggregateException()
    {
        const int totalRows = (int)ScanPartitioning.SingleThreadedRowThreshold + 256;
        const int chainDepth = BlockLayout.MaximumPathDepth + 5;
        using var builder = new SyntheticBlockBuilder(slotCapacity: (uint)totalRows + 16,
            namePoolCapacity: (uint)totalRows * 16);
        var root = builder.AddRoot();
        var anchor = builder.AddRow("anchor", root, RowFlags.InUse | RowFlags.Directory, 0, Moment, sequenceNumber: 0);

        // Build a parent chain deeper than MaximumPathDepth (16,383 hops) inside the parallel table range.
        var parent = root;
        for (var hop = 0; hop < chainDepth; hop++)
        {
            parent = builder.AddRow("d", parent, RowFlags.InUse | RowFlags.Directory, 0, Moment, sequenceNumber: 0);
        }

        builder.AddRow("deep-needle.txt", parent, RowFlags.InUse, 10, Moment, sequenceNumber: 0);
        for (var remaining = totalRows - chainDepth - 3; remaining > 0; remaining--)
        {
            builder.AddRow("pad.txt", root, RowFlags.InUse, 1, Moment, sequenceNumber: 0);
        }

        builder.Complete(Moment);
        var block = builder.OpenForReading(out _)!;
        var rootBlock = new RootBlock(new VolumeKey('T'), block, rootDirectoryPath: TestRootDirectory.For('T'));
        try
        {
            var pinned = PinnedRootBlock.Current(rootBlock);
            var subtreeEntry = FileEntry.Create(pinned, anchor);
            var query = new SearchQuery("deep-needle") { Subtree = subtreeEntry };

            // Must throw InvalidDataException directly (unwrapped from Parallel.For's AggregateException).
            Assert.ThrowsExactly<InvalidDataException>(() =>
                SearchEngine.Search(pinned, query, admittedViewRow: null, TestContext.CancellationToken));
        }
        finally
        {
            await new[] { rootBlock }.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task ParallelSearchExactNames_MatchesSingleNameSearchInAscendingOrderAndObservesCancellation()
    {
        const int targetMatches = PostingCandidates.ParallelVerificationThreshold + 512;
        using var builder = new SyntheticBlockBuilder(slotCapacity: (uint)targetMatches + 64,
            namePoolCapacity: (uint)targetMatches * 16);
        var root = builder.AddRoot();
        for (var i = 0; i < targetMatches; i++)
        {
            var name = (i & 1) == 0 ? "target-a.txt" : "target-b.txt";
            builder.AddRow(name, root, RowFlags.InUse, i, Moment, sequenceNumber: 0);
        }

        builder.Complete(Moment);
        var block = builder.OpenForReading(out _)!;
        var rootBlock = new RootBlock(new VolumeKey('T'), block, rootDirectoryPath: TestRootDirectory.For('T'));
        try
        {
            var pinned = PinnedRootBlock.Current(rootBlock);
            var filter = new SearchQuery(null);
            var requested = new[] { "target-a.txt", "target-b.txt", "target-a.txt" };

            var multi = SearchEngine.SearchExactNames(pinned, requested, filter, admittedViewRow: null,
                TestContext.CancellationToken);
            var singleA = SearchEngine.Search(pinned, new SearchQuery("target-a.txt", NameMatchMode.Exact),
                admittedViewRow: null, TestContext.CancellationToken);
            var singleB = SearchEngine.Search(pinned, new SearchQuery("target-b.txt", NameMatchMode.Exact),
                admittedViewRow: null, TestContext.CancellationToken);

            Assert.AreSequenceEqual(singleA.Select(e => e.RowIndex), multi[0].Select(e => e.RowIndex));
            Assert.AreSequenceEqual(singleB.Select(e => e.RowIndex), multi[1].Select(e => e.RowIndex));
            Assert.AreSequenceEqual(singleA.Select(e => e.RowIndex), multi[2].Select(e => e.RowIndex));

            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            Assert.ThrowsExactly<OperationCanceledException>(() =>
                SearchEngine.SearchExactNames(pinned, requested, filter, admittedViewRow: null, cancelled.Token));
        }
        finally
        {
            await new[] { rootBlock }.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task ParallelChildren_PreservesOrderExcludesSelfListsTombstonedParentChildrenAndRespectsCancellation()
    {
        const int totalRows = (int)ScanPartitioning.SingleThreadedRowThreshold + 256;
        using var builder = new SyntheticBlockBuilder(slotCapacity: (uint)totalRows + 16,
            namePoolCapacity: (uint)totalRows * 16);
        var root = builder.AddRoot();
        var tombstonedDir = builder.AddRow("gone", root, RowFlags.InUse | RowFlags.Directory | RowFlags.Tombstone,
            0, Moment, sequenceNumber: 0);
        var liveChildOfTombstoned = builder.AddRow("orphan-live.txt", tombstonedDir, RowFlags.InUse, 42, Moment,
            sequenceNumber: 0);
        var deadChildOfTombstoned = builder.AddRow("orphan-dead.txt", tombstonedDir,
            RowFlags.InUse | RowFlags.Tombstone, 43, Moment, sequenceNumber: 0);

        var expectedRootChildren = new List<uint>();
        for (var i = 0; i < totalRows - 4; i++)
        {
            var row = builder.AddRow("item.txt", root, RowFlags.InUse, i, Moment, sequenceNumber: 0);
            expectedRootChildren.Add(row);
        }

        builder.Complete(Moment);
        var block = builder.OpenForReading(out _)!;
        var rootBlock = new RootBlock(new VolumeKey('T'), block, rootDirectoryPath: TestRootDirectory.For('T'));
        try
        {
            var pinned = PinnedRootBlock.Current(rootBlock);

            // Root children: ascending order, excludes self (root) and tombstonedDir.
            var rootChildren = IndexChildren.Get(pinned, root, TestContext.CancellationToken);
            Assert.AreSequenceEqual(expectedRootChildren, rootChildren.Select(c => c.RowIndex));

            // Tombstoned parent still lists its live children, excluding deleted children.
            var tombstonedChildren = IndexChildren.Get(pinned, tombstonedDir, TestContext.CancellationToken);
            Assert.AreSequenceEqual([liveChildOfTombstoned], tombstonedChildren.Select(c => c.RowIndex));
            Assert.IsFalse(tombstonedChildren.Any(c => c.RowIndex == deadChildOfTombstoned));

            // Cancelled token stops parallel Children.
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            Assert.ThrowsExactly<OperationCanceledException>(() =>
                IndexChildren.Get(pinned, root, cancelled.Token));
        }
        finally
        {
            await new[] { rootBlock }.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task IndexRowEnumerator_SetStaleCopyAfterExhaustionThrowsInvalidOperationAndAfterDisposeThrowsObjectDisposed()
    {
        using var fixture = new TwoRootQueryFixture();
        await using var first = await fixture.OpenAsync();
        await using var second = await fixture.OpenSecondAsync();

        var set = new FileIndexSet([first, second]);
        var staleCopy = set.EnumerateRows(new SearchQuery(null), TestContext.CancellationToken).GetEnumerator();
        try
        {
            using (var enumerator = staleCopy)
            {
                // Advance through all rows across both members until exhausted.
                var count = 0;
                while (enumerator.MoveNext())
                {
                    count++;
                }

                Assert.IsGreaterThan(0, count);

                // Stale copy after exhaustion (before Dispose) must throw InvalidOperationException, not ObjectDisposedException.
                try
                {
                    _ = staleCopy.MoveNext();
                    Assert.Fail("Expected InvalidOperationException from stale copy MoveNext after exhaustion.");
                }
                catch (InvalidOperationException)
                {
                }

                try
                {
                    _ = staleCopy.Current;
                    Assert.Fail("Expected InvalidOperationException from stale copy Current after exhaustion.");
                }
                catch (InvalidOperationException)
                {
                }
            }

            // After Dispose, every copy throws ObjectDisposedException.
            try
            {
                _ = staleCopy.MoveNext();
                Assert.Fail("Expected ObjectDisposedException from stale copy MoveNext after Dispose.");
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                _ = staleCopy.Current;
                Assert.Fail("Expected ObjectDisposedException from stale copy Current after Dispose.");
            }
            catch (ObjectDisposedException)
            {
            }
        }
        finally
        {
            staleCopy.Dispose();
        }
    }

    [TestMethod]
    public async Task MergePartitions_ReservesExactCapacityOnceForUnequalPartitionsAndPreservesOrder()
    {
        const int totalEntries = 301;
        using var builder = new SyntheticBlockBuilder(slotCapacity: totalEntries + 16, namePoolCapacity: totalEntries * 16);
        var root = builder.AddRoot();
        for (var i = 0; i < totalEntries; i++)
        {
            builder.AddRow("e.txt", root, RowFlags.InUse, i, Moment, sequenceNumber: 0);
        }

        await WithRootBlockAsync(builder, pinned =>
        {
            var nextRow = 1u;
            var perPartition = new[] { 1, 100, 100, 100 }
                .Select(size => Enumerable.Range(0, size).Select(_ => FileEntry.CreateRecord(pinned, nextRow++)).ToList())
                .ToArray();
            var destination = new List<FileEntry>();
            RowScanCore.MergePartitions(perPartition, destination);

            Assert.AreEqual(totalEntries, destination.Count);
            Assert.AreEqual(destination.Count, destination.Capacity);
            Assert.AreSequenceEqual(Enumerable.Range(1, totalEntries).Select(i => (uint)i),
                destination.Select(e => e.RowIndex));
        });
    }

    [TestMethod]
    public void MergePartitions_WithAllEmptyPartitions_LeavesDestinationEmptyWithZeroCapacity()
    {
        var destination = new List<FileEntry>();
        RowScanCore.MergePartitions([[], [], []], destination);
        Assert.AreEqual(0, destination.Count);
        Assert.AreEqual(0, destination.Capacity);
    }

    [TestMethod]
    public void MergePartitions_WithPrePopulatedDestination_PreservesPrefixAndOnlyGrowsWhenNeeded()
    {
        var pinned = PinnedRootBlock.Current(_snapshot[0]);
        var (e1, e2, e3) = (FileEntry.CreateRecord(pinned, 1), FileEntry.CreateRecord(pinned, 2), FileEntry.CreateRecord(pinned, 3));
        List<FileEntry>[] perPartition = [[e3], [e1, e2, e3, e1, e2, e3, e1, e2, e3, e1]];
        uint[] expected = [1, 2, 3, 1, 2, 3, 1, 2, 3, 1, 2, 3, 1];

        var growing = new List<FileEntry>(4) { e1, e2 };
        RowScanCore.MergePartitions(perPartition, growing);
        Assert.AreEqual(13, growing.Capacity);
        Assert.AreSequenceEqual(expected, growing.Select(e => e.RowIndex));

        var preSized = new List<FileEntry>(64) { e1, e2 };
        RowScanCore.MergePartitions(perPartition, preSized);
        Assert.AreEqual(64, preSized.Capacity);
        Assert.AreSequenceEqual(expected, preSized.Select(e => e.RowIndex));
    }

    [TestMethod]
    public async Task ParallelSearch_TablePath_ReservesExactCapacityForNonUniformPartitions()
    {
        const int totalRows = (int)ScanPartitioning.SingleThreadedRowThreshold + 512;
        const int matchStart = totalRows / 2;
        using var builder = new SyntheticBlockBuilder(slotCapacity: (uint)totalRows + 16, namePoolCapacity: (uint)totalRows * 16);
        var root = builder.AddRoot();
        var expected = new List<uint> { builder.AddRow("match.txt", root, RowFlags.InUse, 1, Moment, sequenceNumber: 0) };
        for (var i = 2; i < totalRows; i++)
        {
            var isMatch = i >= matchStart && i < matchStart + 5000;
            var row = builder.AddRow(isMatch ? "match.txt" : "miss.txt", root, RowFlags.InUse, i, Moment, sequenceNumber: 0);
            if (isMatch) expected.Add(row);
        }

        await WithRootBlockAsync(builder, pinned =>
        {
            var results = SearchEngine.Search(pinned, new SearchQuery("match"), admittedViewRow: null, TestContext.CancellationToken);
            Assert.AreSequenceEqual(expected, results.Select(e => e.RowIndex));
            if (Environment.ProcessorCount > 1) Assert.AreEqual(results.Count, results.Capacity);
        });
    }

    [TestMethod]
    public async Task ParallelSearch_CandidatePath_ReservesExactCapacityForNonUniformPartitions()
    {
        const int totalCandidates = PostingCandidates.ParallelVerificationThreshold + 512;
        const int matchStart = totalCandidates / 2;
        using var builder = new SyntheticBlockBuilder(slotCapacity: (uint)totalCandidates + 16, namePoolCapacity: (uint)totalCandidates * 16);
        var root = builder.AddRoot();
        var expected = new List<uint> { builder.AddRow("target.txt", root, RowFlags.InUse | RowFlags.Directory, 0, Moment, sequenceNumber: 0) };
        for (var i = 1; i < totalCandidates; i++)
        {
            var isMatch = i >= matchStart && i < matchStart + 5000;
            var row = builder.AddRow("target.txt", root, isMatch ? RowFlags.InUse | RowFlags.Directory : RowFlags.InUse, i, Moment, sequenceNumber: 0);
            if (isMatch) expected.Add(row);
        }

        await WithRootBlockAsync(builder, pinned =>
        {
            var results = SearchEngine.Search(pinned, new SearchQuery("target.txt", NameMatchMode.Exact) { IsDirectory = true },
                admittedViewRow: null, TestContext.CancellationToken);
            Assert.AreSequenceEqual(expected, results.Select(e => e.RowIndex));
            if (Environment.ProcessorCount > 1) Assert.AreEqual(results.Count, results.Capacity);
        });
    }

    [TestMethod]
    public async Task ParallelSearchExactNames_ReservesExactCapacityForNonUniformPartitions()
    {
        const int totalCandidates = PostingCandidates.ParallelVerificationThreshold + 512;
        const int matchStart = totalCandidates / 2;
        using var builder = new SyntheticBlockBuilder(slotCapacity: (uint)totalCandidates + 64, namePoolCapacity: (uint)totalCandidates * 16);
        var root = builder.AddRoot();
        builder.AddRow("target-a.txt", root, RowFlags.InUse | RowFlags.Directory, 0, Moment, sequenceNumber: 0);
        builder.AddRow("target-b.txt", root, RowFlags.InUse | RowFlags.Directory, 0, Moment, sequenceNumber: 0);
        for (var i = 2; i < totalCandidates; i++)
        {
            var isMatch = i >= matchStart && i < matchStart + 6000;
            builder.AddRow((i & 1) == 0 ? "target-a.txt" : "target-b.txt", root,
                isMatch ? RowFlags.InUse | RowFlags.Directory : RowFlags.InUse, i, Moment, sequenceNumber: 0);
        }

        await WithRootBlockAsync(builder, pinned =>
        {
            var requested = new[] { "target-a.txt", "target-b.txt", "target-a.txt" };
            var multi = SearchEngine.SearchExactNames(pinned, requested, new SearchQuery(null) { IsDirectory = true },
                admittedViewRow: null, TestContext.CancellationToken);
            var singleA = SearchEngine.Search(pinned, new SearchQuery("target-a.txt", NameMatchMode.Exact) { IsDirectory = true },
                admittedViewRow: null, TestContext.CancellationToken);
            var singleB = SearchEngine.Search(pinned, new SearchQuery("target-b.txt", NameMatchMode.Exact) { IsDirectory = true },
                admittedViewRow: null, TestContext.CancellationToken);

            Assert.AreSequenceEqual(singleA.Select(e => e.RowIndex), multi[0].Select(e => e.RowIndex));
            Assert.AreSequenceEqual(singleB.Select(e => e.RowIndex), multi[1].Select(e => e.RowIndex));
            Assert.AreSequenceEqual(singleA.Select(e => e.RowIndex), multi[2].Select(e => e.RowIndex));
            if (Environment.ProcessorCount > 1)
            {
                foreach (var result in multi) Assert.AreEqual(result.Count, result.Capacity);
            }
        });
    }

    static async Task WithRootBlockAsync(SyntheticBlockBuilder builder, Action<PinnedRootBlock> action)
    {
        builder.Complete(Moment);
        var block = builder.OpenForReading(out _)!;
        var rootBlock = new RootBlock(new VolumeKey('T'), block, rootDirectoryPath: TestRootDirectory.For('T'));
        try { action(PinnedRootBlock.Current(rootBlock)); }
        finally { await new[] { rootBlock }.ReleaseNowAsync(); }
    }
}
