using MFTLib.Index;
#if QUERY_TEST_INSTRUMENTATION
using MFTLib.Tests.TestSupport;
#endif
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>The entry pass of a name query: when it observes cancellation, and what a concurrent rename can do to it.</summary>
[TestClass]
public sealed class NameQueryLifetimeTests
{
    const int NameCount = 10_000;
    static readonly DateTime Moment = new(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc);

    public TestContext TestContext { get; set; } = null!;

    static SyntheticBlockBuilder BuildBlock(int nameCount = NameCount)
    {
        var builder = new SyntheticBlockBuilder(slotCapacity: (uint)nameCount + 64, namePoolCapacity: 1 << 26);
        var root = builder.AddRoot();
        for (var index = 0; index < nameCount; index++)
        {
            builder.AddRow($"file-{index}.dat", root, RowFlags.InUse, 1, Moment, 0);
        }

        return builder;
    }

#if QUERY_TEST_INSTRUMENTATION
    [TestMethod]
    [TestCategory("QueryInstrumentation")]
    public void EntryPass_ObservesCancellationBeforeSetupAndEvery4096Entries()
    {
        using var builder = BuildBlock();
        var block = builder.OpenForWriting();
        var checks = 0;
        using (new NameQueryMatches(block, new SearchQuery("dat"), TestContext.CancellationToken,
                   checkpointObserver: () => checks++))
        {
        }

        // One before setup, one once the count is fixed, one at entries 4096 and 8192, and one when the pass ends.
        Assert.AreEqual(2 + (NameCount / QueryCancellation.Interval) + 1, checks);
    }

    [TestMethod]
    [TestCategory("QueryInstrumentation")]
    public void EntryPass_CancelledMidPass_StopsAtTheNextCheckpoint()
    {
        using var builder = BuildBlock();
        var block = builder.OpenForWriting();
        using var source = new CancellationTokenSource();
        var checks = 0;
        void Observe()
        {
            if (++checks == 3)
            {
                source.Cancel();
            }
        }

        Assert.ThrowsExactly<OperationCanceledException>(() =>
            new NameQueryMatches(block, new SearchQuery("dat"), source.Token, checkpointObserver: Observe));
        Assert.AreEqual(3, checks);
    }

    [TestMethod]
    [TestCategory("QueryInstrumentation")]
    public void EntryPass_AboveTheParallelThreshold_ChecksCancellationInEveryPartition()
    {
        const int nameCount = 300_000;
        using var builder = BuildBlock(nameCount);
        var block = builder.OpenForWriting();
        var checks = 0;

        using var names = new NameQueryMatches(block, new SearchQuery("dat"), TestContext.CancellationToken,
            checkpointObserver: () => Interlocked.Increment(ref checks));

        // Identifier 0 stands for an unnamed row. Two checks come before the pass and one after it.
        const int identifierCount = nameCount + 1;
        var expected = ScanPartitioning.Partition((identifierCount + 63) / 64, Environment.ProcessorCount)
            .Sum(words => (int)((Math.Min(identifierCount, words.EndRowExclusive * 64) - (words.StartRow * 64) - 1) / QueryCancellation.Interval)) + 3;
        Assert.AreEqual(expected, checks);
    }

    [TestMethod]
    [TestCategory("QueryInstrumentation")]
    public void EntryPass_AlreadyCancelled_ThrowsBeforeReadingAnyEntry()
    {
        using var builder = BuildBlock();
        var block = builder.OpenForWriting();
        using var source = new CancellationTokenSource();
        source.Cancel();
        var accessesBefore = block.NameRegionAccessCount;

        Assert.ThrowsExactly<OperationCanceledException>(() =>
            new NameQueryMatches(block, new SearchQuery("dat"), source.Token));
        Assert.AreEqual(accessesBefore, block.NameRegionAccessCount);
    }

    [TestMethod]
    [TestCategory("QueryInstrumentation")]
    [DataRow(NameMatchMode.Substring, false)]
    [DataRow(NameMatchMode.Exact, false)]
    [DataRow(NameMatchMode.Exact, true)]
    public void RenameToANewNameDuringAPass_IsNotMatchedAndDoesNotFault(NameMatchMode mode, bool caseSensitive)
    {
        using var builder = BuildBlock();
        var block = builder.OpenForWriting();
        var writer = new BlockWriter(block);
        const uint renamedRow = 3;
        var checks = 0;
        var renamed = false;
        void Observe()
        {
            // The second checkpoint is after the entry count was captured and before any chain is set up.
            if (++checks == 2)
            {
                renamed = true;
                Assert.AreEqual(WriteRefusal.None, writer.TryRenameRow(renamedRow, "zzz-interned-during-the-pass", parentRow: 0));
            }
        }

        var pattern = mode == NameMatchMode.Exact ? "zzz-interned-during-the-pass" : "zzz";
        using var names = new NameQueryMatches(block, new SearchQuery(pattern, mode) { CaseSensitive = caseSensitive },
            TestContext.CancellationToken, checkpointObserver: Observe);

        Assert.IsTrue(renamed);
        Assert.AreEqual("zzz-interned-during-the-pass",
            SyntheticNamePool.ReadRowName(block, renamedRow).ToString());
        Assert.IsFalse(names.Matches(in block.Rows[(int)renamedRow]));
        Assert.IsNull(SyntheticNamePool.CheckIntegrity(block));
    }

    [TestMethod]
    [TestCategory("QueryInstrumentation")]
    public void EntryPass_CancelledMidParallelPass_Throws()
    {
        using var builder = BuildBlock(300_000);
        var block = builder.OpenForWriting();
        using var source = new CancellationTokenSource();
        var checks = 0;
        void Observe()
        {
            if (Interlocked.Increment(ref checks) == 3)
            {
                source.Cancel();
            }
        }

        Assert.ThrowsExactly<OperationCanceledException>(() =>
            new NameQueryMatches(block, new SearchQuery("dat"), source.Token, checkpointObserver: Observe));
        Assert.IsGreaterThanOrEqualTo(3, checks);
    }
#endif

    [TestMethod]
    public void SubstringPass_AroundWordAndParallelBoundaries_MatchesTheSerialAnswer()
    {
        int[] nameCounts =
        [
            0, 63, 64, 65,
            (int)NameQueryMatches.SingleThreadedNameThreshold - 1,
            (int)NameQueryMatches.SingleThreadedNameThreshold + 1
        ];
        foreach (var nameCount in nameCounts)
        {
            using var builder = new SyntheticBlockBuilder(slotCapacity: (uint)nameCount + 64, namePoolCapacity: 1 << 22);
            var root = builder.AddRoot();
            var expected = new List<uint>();
            for (var index = 0; index < nameCount; index++)
            {
                var matches = index % 3 == 0;
                builder.AddRow(matches ? $"match-{index}" : $"other-{index}", root, RowFlags.InUse, 1, Moment, 0);
                if (matches)
                {
                    expected.Add((uint)index + 1);
                }
            }

            var block = builder.OpenForWriting();
            using var names = new NameQueryMatches(block, new SearchQuery("match"), TestContext.CancellationToken);

            Assert.AreSequenceEqual(expected, names.MatchedIdentifiers(), $"nameCount={nameCount}");
            Assert.IsFalse(names.MatchesUnnamed, $"nameCount={nameCount}");
        }
    }

    [TestMethod]
    public void EntryPass_QueryWithoutANamePattern_IsRejected()
    {
        using var builder = BuildBlock();
        var block = builder.OpenForWriting();

        Assert.ThrowsExactly<ArgumentNullException>(() =>
            new NameQueryMatches(block, new SearchQuery(null), TestContext.CancellationToken));
    }

    [TestMethod]
    public void DisposingTheDefaultEnumerator_IsHarmless()
    {
        var enumerator = default(IndexRowEnumerator);

        enumerator.Dispose();
        enumerator.Dispose();
    }

    [TestMethod]
    public void Dispose_ReturnsTheBitsOnceAndLeavesNothingMatching()
    {
        using var builder = BuildBlock();
        var block = builder.OpenForWriting();
        var names = new NameQueryMatches(block, new SearchQuery("file-7"),
            TestContext.CancellationToken);
        Assert.IsTrue(names.Matches(in block.Rows[8]));

        names.Dispose();
        names.Dispose();

        Assert.IsFalse(names.Matches(in block.Rows[8]));
    }

    [TestMethod]
    public void ExactIgnoreCase_CollectsEveryCasingAndRemembersTheOrdinalSpelling()
    {
        using var builder = new SyntheticBlockBuilder();
        var root = builder.AddRoot();
        var upper = builder.AddRow("README.md", root, RowFlags.InUse, 1, Moment, 0);
        var lower = builder.AddRow("readme.md", root, RowFlags.InUse, 1, Moment, 0);
        var other = builder.AddRow("notes.md", root, RowFlags.InUse, 1, Moment, 0);
        var block = builder.OpenForWriting();

        using var names = new NameQueryMatches(block, new SearchQuery("readme.md", NameMatchMode.Exact),
            TestContext.CancellationToken);

        Assert.IsTrue(names.Matches(in block.Rows[(int)upper]));
        Assert.IsTrue(names.Matches(in block.Rows[(int)lower]));
        Assert.IsFalse(names.Matches(in block.Rows[(int)other]));
        Assert.IsTrue(names.HasOrdinalMatch);
        Assert.IsTrue(names.IsOrdinalMatch(in block.Rows[(int)lower]));
        Assert.IsFalse(names.IsOrdinalMatch(in block.Rows[(int)upper]));
    }

    [TestMethod]
    [DataRow(NameMatchMode.Substring)]
    [DataRow(NameMatchMode.Exact)]
    public void RenameToANewNameAfterAPass_IsOutsideCapturedEntryCountAndDoesNotMatch(NameMatchMode mode)
    {
        using var builder = new SyntheticBlockBuilder();
        var root = builder.AddRoot();
        var renamedRow = builder.AddRow("before.dat", root, RowFlags.InUse, 1, Moment, 0);
        var block = builder.OpenForWriting();
        var writer = new BlockWriter(block);
        var pattern = mode == NameMatchMode.Exact ? "zzz-after-pass.dat" : "dat";
        using var names = new NameQueryMatches(block, new SearchQuery(pattern, mode), TestContext.CancellationToken);

        Assert.AreEqual(WriteRefusal.None, writer.TryRenameRow(renamedRow, "zzz-after-pass.dat", parentRow: root));
        Assert.IsGreaterThan(names.EntryCount, block.Rows[(int)renamedRow].NameId);
        Assert.IsFalse(names.Matches(in block.Rows[(int)renamedRow]));
    }

    [TestMethod]
    public void SubstringPass_WithACorruptEntry_RethrowsAfterReturningRentedBitset()
    {
        using var builder = new SyntheticBlockBuilder();
        var root = builder.AddRoot();
        var row = builder.AddRow("corrupt.dat", root, RowFlags.InUse, 1, Moment, 0);
        var block = builder.OpenForWriting();
        var nameId = block.Rows[(int)row].NameId;
        block.NameEntries[(int)nameId].LengthAndEncoding = 0;

        Assert.ThrowsExactly<InvalidDataException>(() =>
            new NameQueryMatches(block, new SearchQuery("dat"), TestContext.CancellationToken));
    }
}
