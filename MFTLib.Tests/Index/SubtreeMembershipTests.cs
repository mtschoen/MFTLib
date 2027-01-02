using MFTLib.Index;
#if QUERY_TEST_INSTRUMENTATION
using MFTLibTestExtensions;
#endif
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public class SubtreeMembershipTests
{
    static readonly DateTime Moment = new(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc);
    const RowFlags Directory = RowFlags.InUse | RowFlags.Directory;

    // Past the one-byte cached distance (255) and past a climb's 128-row stack storage.
    const int DeeperThanTheCachedDistance = 300;

    static BlockFile Open(SyntheticBlockBuilder builder)
    {
        builder.Complete(Moment);
        return builder.OpenForReading(out _)!;
    }

    // The oracle is a climb written independently of the production one: it follows parents with a visited set,
    // and reports the three outcomes the cache must preserve (inside, outside, and a chain still going after the cap,
    // which includes a tail that enters a cycle only beyond the cap). A parent that is not an in-use directory is a
    // broken link, so every third row below, a file with children, ends its children's chains (issue 980).
    static bool? Oracle(BlockFile block, uint row, uint anchor)
    {
        var visited = new HashSet<uint>();
        var current = row;
        for (var hops = 0; hops <= BlockLayout.MaximumPathDepth; hops++)
        {
            if (current == anchor)
            {
                return true;
            }

            if (!visited.Add(current))
            {
                return false;
            }

            var parent = block.Rows[(int)current].ParentRow;
            if (parent == current || parent >= block.Header.RowCount ||
                (block.Rows[(int)parent].Flags & Directory) != Directory)
            {
                return false;
            }

            current = parent;
        }

        return null;
    }

    [TestMethod]
    public void Contains_AfterDispose_ThrowsObjectDisposedAndDisposeMayRepeat()
    {
        using var builder = new SyntheticBlockBuilder('Z', slotCapacity: 64, namePoolCapacity: 4096);
        builder.AddRoot();
        var documents = builder.AddRow("documents", 0, Directory, 0, Moment, 0);
        var notes = builder.AddRow("notes.txt", documents, RowFlags.InUse, 1, Moment, 0);
        using var block = Open(builder);
        var membership = new SubtreeMembership(block, documents);
        Assert.IsTrue(membership.Contains(notes));

        membership.Dispose();
        membership.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => membership.Contains(notes));
        Assert.ThrowsExactly<ObjectDisposedException>(() => membership.Contains(documents));
    }

    [TestMethod]
    public void Contains_AgreesWithTheParentChainOnEveryRow()
    {
        using var builder = new SyntheticBlockBuilder('Z', slotCapacity: 4096, namePoolCapacity: 65536);
        var root = builder.AddRoot();
        var rows = new List<uint> { root };
        for (var index = 1; index < 2000; index++)
        {
            rows.Add(builder.AddRow($"r{index}", rows[(index - 1) / 2], index % 3 == 0 ? RowFlags.InUse : Directory, 1,
                Moment, sequenceNumber: 0));
        }

        builder.AddRow("root.txt", root, RowFlags.InUse, 1, Moment, sequenceNumber: 0);
        var detached = builder.AddRow("detached", (uint)rows.Count + 900, RowFlags.InUse, 1, Moment, sequenceNumber: 0);
        var cycleFirst = builder.AddRow("cycleA", detached + 2, Directory, 0, Moment, sequenceNumber: 0);
        var cycleSecond = builder.AddRow("cycleB", cycleFirst, Directory, 0, Moment, sequenceNumber: 0);
        // A two-row cycle entered by a short tail (the cycle is found within the climb's stack storage) and by a long
        // tail (found only past it), plus a chain below the root deeper than a cached distance can count.
        var shortTail = new List<uint>();
        var longTail = new List<uint>();
        var shortParent = cycleSecond;
        var longParent = cycleSecond;
        for (var depth = 0; depth < DeeperThanTheCachedDistance; depth++)
        {
            longParent = builder.AddRow($"lt{depth}", longParent, Directory, 0, Moment, sequenceNumber: 0);
            longTail.Add(longParent);
            if (depth < 100)
            {
                shortParent = builder.AddRow($"st{depth}", shortParent, Directory, 0, Moment, sequenceNumber: 0);
                shortTail.Add(shortParent);
            }
        }

        var chain = new List<uint>();
        var parent = root;
        for (var depth = 0; depth < DeeperThanTheCachedDistance; depth++)
        {
            parent = builder.AddRow($"c{depth}", parent, Directory, 0, Moment, sequenceNumber: 0);
            chain.Add(parent);
        }

        using var block = Open(builder);
        var rowCount = block.Header.RowCount;
        uint[] anchors = [root, rows[3], rows[100], cycleFirst, chain[10], chain[270], shortTail[5]];
        var ascending = Enumerable.Range(0, (int)rowCount).Select(row => (uint)row).ToArray();
        var descending = ascending.Reverse().ToArray();
        var shuffled = ascending.OrderBy(row => (row * 2654435761u) % 4093).ToArray();
        foreach (var order in new[] { ascending, descending, shuffled })
        {
            foreach (var anchor in anchors)
            {
                using var membership = new SubtreeMembership(block, anchor);
                foreach (var row in order)
                {
                    var expected = Oracle(block, row, anchor);
                    if (expected is { } verdict)
                    {
                        Assert.AreEqual(verdict, membership.Contains(row), $"row {row} under anchor {anchor}");
                    }
                    else
                    {
                        Assert.ThrowsExactly<InvalidDataException>(() => membership.Contains(row),
                            $"row {row} under anchor {anchor} is deeper than the cap");
                    }
                }
            }
        }

        Assert.IsTrue(cycleSecond > cycleFirst);
        Assert.IsNotEmpty(longTail);
    }

    // The chain ends exactly at the cap one row in, and runs past it below that; the cache must give the same answer
    // whether the shallow rows were decided first or the deep ones were.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Contains_PastTheDepthCap_ThrowsWhicheverRowIsAskedFirst(bool shallowFirst)
    {
        using var builder = SyntheticBlockBuilder.ForDeepChains('Z');
        var root = builder.AddRoot();
        var chain = new List<uint>();
        var parent = root;
        for (var depth = 0; depth < BlockLayout.MaximumPathDepth + 2; depth++)
        {
            parent = builder.AddRow($"c{depth}", parent, Directory, 0, Moment, sequenceNumber: 0);
            chain.Add(parent);
        }

        using var block = Open(builder);
        using var membership = new SubtreeMembership(block, root);
        uint[] withinTheCap = [chain[10], chain[DeeperThanTheCachedDistance], chain[BlockLayout.MaximumPathDepth - 1]];
        uint[] pastTheCap = [chain[BlockLayout.MaximumPathDepth], chain[BlockLayout.MaximumPathDepth + 1]];
        uint[] order = shallowFirst ? [.. withinTheCap, .. pastTheCap] : [.. pastTheCap, .. withinTheCap];
        foreach (var row in order)
        {
            if (withinTheCap.Contains(row))
            {
                Assert.IsTrue(membership.Contains(row), $"row {row} is within the cap");
            }
            else
            {
                Assert.ThrowsExactly<InvalidDataException>(() => membership.Contains(row),
                    $"row {row} is deeper than the cap");
            }
        }
    }

#if QUERY_TEST_INSTRUMENTATION
    [TestMethod]
    [TestCategory("QueryInstrumentation")]
    public async Task Contains_ConcurrentReaderDoesNotMissAnInsideRowDuringPublication()
    {
        using var builder = new SyntheticBlockBuilder('Z', slotCapacity: 64, namePoolCapacity: 4096);
        var root = builder.AddRoot();
        var child = builder.AddRow("child", root, Directory, 0, Moment, 0);
        using var block = Open(builder);
        using var membership = new SubtreeMembership(block, root);
        var checkpoint = new TestGate();
        var writerHeld = 0;
        var token = TestContext.CancellationToken;
        membership.BeforeKnownPublication = row =>
        {
            // The reader may climb and record the same verdict while the first writer is paused.
            if (row == child && Interlocked.Exchange(ref writerHeld, 1) == 0)
            {
                checkpoint.MarkEntered();
                checkpoint.WaitForRelease(token);
            }
        };

        var writer = Task.Run(() => membership.Contains(child), token);
        bool readerVerdict;
        bool writerVerdict;
        try
        {
            await checkpoint.Entered.WaitAsync(token);
            var readsBeforeReader = membership.ParentReads;
            readerVerdict = membership.Contains(child);
            Assert.AreEqual(readsBeforeReader + 1, membership.ParentReads,
                "The row's known bit was visible before the writer finished publishing its verdict.");
        }
        finally
        {
            checkpoint.Release();
            writerVerdict = await writer;
        }

        Assert.IsTrue(writerVerdict);
        Assert.IsTrue(readerVerdict, "An inside row must not read as known outside.");
    }

    [TestMethod]
    [TestCategory("QueryInstrumentation")]
    public void Contains_ClimbsEachDirectoryOncePerQuery()
    {
        using var builder = new SyntheticBlockBuilder('Z', slotCapacity: 4096, namePoolCapacity: 65536);
        var root = builder.AddRoot();
        var directory = root;
        for (var depth = 0; depth < 100; depth++)
        {
            directory = builder.AddRow($"d{depth}", directory, Directory, 0, Moment, sequenceNumber: 0);
        }

        for (var file = 0; file < 1000; file++)
        {
            builder.AddRow($"f{file}", directory, RowFlags.InUse, 1, Moment, sequenceNumber: 0);
        }

        var directChild = builder.AddRow("root.txt", root, RowFlags.InUse, 1, Moment, sequenceNumber: 0);
        using var block = Open(builder);
        using var membership = new SubtreeMembership(block, root);
        var rowCount = block.Header.RowCount;
        for (uint row = 0; row < rowCount; row++)
        {
            Assert.AreEqual(Oracle(block, row, root) == true, membership.Contains(row));
        }

        Assert.IsLessThanOrEqualTo(rowCount + 100, membership.ParentReads);

        var readsBefore = membership.ParentReads;
        Assert.IsTrue(membership.Contains(directChild));
        Assert.AreEqual(readsBefore + 1, membership.ParentReads,
            "File rows must read their parent on each visit because only directories are cached.");
    }
#endif

    [TestMethod]
    public void Contains_ConcurrentPartitionsAgreeWithASequentialPass()
    {
        using var builder = new SyntheticBlockBuilder('Z', slotCapacity: 4096, namePoolCapacity: 65536);
        var root = builder.AddRoot();
        var rows = new List<uint> { root };
        for (var index = 1; index < 3000; index++)
        {
            rows.Add(builder.AddRow($"r{index}", rows[(index - 1) / 2], Directory, 0, Moment, sequenceNumber: 0));
        }

        using var block = Open(builder);
        var anchor = rows[10];
        var rowCount = (int)block.Header.RowCount;
        var expected = new bool[rowCount];
        for (var row = 0; row < rowCount; row++)
        {
            using var fresh = new SubtreeMembership(block, anchor);
            expected[row] = fresh.Contains((uint)row);
        }

        var actual = new bool[rowCount];
        using (var shared = new SubtreeMembership(block, anchor))
        {
            ContainsInParallel(shared, actual, TestContext.CancellationToken);
        }

        CollectionAssert.AreEqual(expected, actual);
    }

    static void ContainsInParallel(SubtreeMembership membership, bool[] verdicts, CancellationToken cancellationToken) =>
        Parallel.For(0, verdicts.Length, new ParallelOptions { CancellationToken = cancellationToken },
            row => verdicts[row] = membership.Contains((uint)row));

#if QUERY_TEST_INSTRUMENTATION
    [TestMethod]
    [TestCategory("QueryInstrumentation")]
    public void Contains_RowPastTheCapturedCount_IsAnsweredWithoutCaching()
    {
        using var builder = new SyntheticBlockBuilder('Z', slotCapacity: 512, namePoolCapacity: 4096);
        var root = builder.AddRoot();
        builder.AddRow("a", root, Directory, 0, Moment, sequenceNumber: 0);

        using var block = Open(builder);
        using var membership = new SubtreeMembership(block, root);
        var pastTheEnd = block.Header.RowCount + 5;

        var first = membership.Contains(pastTheEnd);
        var readsAfterFirst = membership.ParentReads;
        var second = membership.Contains(pastTheEnd);

        Assert.AreEqual(first, second);
        Assert.IsGreaterThan(readsAfterFirst, membership.ParentReads);
    }
#endif

    [TestMethod]
    public void Contains_DescendantAppendedAfterCapture_ReturnsTrueOnRepeatedQueries()
    {
        using var builder = new SyntheticBlockBuilder('Z', slotCapacity: 64, namePoolCapacity: 4096);
        var root = builder.AddRoot();
        var directory = builder.AddRow("dir", root, Directory, 0, Moment, sequenceNumber: 0);
        var block = builder.OpenForWriting();
        using var membership = new SubtreeMembership(block, root);
        var descendant = builder.AddRow("child.txt", directory, RowFlags.InUse, 1, Moment, sequenceNumber: 0);
        var outside = builder.AddRow("detached.txt", 50, RowFlags.InUse, 1, Moment, sequenceNumber: 0);

        Assert.IsTrue(membership.Contains(descendant));
        Assert.IsTrue(membership.Contains(descendant));
        Assert.IsFalse(membership.Contains(outside));
        Assert.IsFalse(membership.Contains(outside));
    }

    public TestContext TestContext { get; set; } = null!;
}
