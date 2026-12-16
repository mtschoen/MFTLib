using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NamePool = MFTLib.Tests.TestSupport.SyntheticNamePool;

namespace MFTLib.Tests.Index;

/// <summary>
///     Exact-name candidate gathering over a block whose posting regions are damaged or still unbuilt: the base lists
///     fail loudly and say so on the diagnostics channel, and a damaged delta chain ends as not found.
/// </summary>
[TestClass]
public sealed class PostingCandidatesCorruptionTests
{
    const string Shared = "shared.txt";
    static readonly DateTime Moment = new(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc);

    public TestContext TestContext { get; set; } = null!;

    static SyntheticBlockBuilder BuildCompletedBlock(bool complete = true)
    {
        var builder = new SyntheticBlockBuilder();
        builder.AddRoot();
        builder.AddRow(Shared, 0, RowFlags.InUse, 1, Moment, 0);
        builder.AddRow(Shared, 0, RowFlags.InUse, 1, Moment, 0);
        builder.AddRow("other.txt", 0, RowFlags.InUse, 1, Moment, 0);
        if (complete)
        {
            builder.Complete(Moment);
        }

        return builder;
    }

    static uint IdOf(BlockFile block, string name)
    {
        Assert.IsTrue(NamePool.TryFindOrdinal(block, name, out var nameId));
        return nameId;
    }

    [TestMethod]
    public void Gather_OverRowsWhoseBaseWasNeverBuilt_RefusesAndNamesTheBlock()
    {
        using var builder = BuildCompletedBlock(complete: false);
        var block = builder.OpenForWriting();
        Assert.IsFalse(block.PostingsBuilt);

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() =>
            PostingCandidates.Gather(block, [IdOf(block, Shared)], TestContext.CancellationToken));

        StringAssert.Contains(failure.Message, block.Path);
    }

    [TestMethod]
    public void Gather_OverAnEmptyBlockWithNoBase_ReturnsNoRows()
    {
        using var builder = new SyntheticBlockBuilder();
        var block = builder.OpenForWriting();

        using var candidates = PostingCandidates.Gather(block, [1u], TestContext.CancellationToken);

        Assert.AreEqual(0, candidates.Count);
    }

    [TestMethod]
    public void Gather_WithABaseListPastTheBaseRows_ThrowsAndReportsTheOffsets()
    {
        using var builder = BuildCompletedBlock();
        var block = builder.OpenForWriting();
        var nameId = IdOf(block, Shared);
        var diagnostics = new List<string>();
        block.Diagnostics = diagnostics.Add;
        block.PostingOffsets[(int)nameId + 1] = block.PostingBaseRowCount + 1;

        var failure = Assert.ThrowsExactly<InvalidDataException>(() =>
            PostingCandidates.Gather(block, [nameId], TestContext.CancellationToken));

        StringAssert.Contains(failure.Message, $"posting offsets for name {nameId}");
        Assert.HasCount(1, diagnostics);
        Assert.AreEqual(failure.Message, diagnostics[0]);
    }

    [TestMethod]
    public void Gather_WithABaseListWhoseStartIsPastItsEnd_Throws()
    {
        using var builder = BuildCompletedBlock();
        var block = builder.OpenForWriting();
        var nameId = IdOf(block, Shared);
        block.PostingOffsets[(int)nameId] = block.PostingOffsets[(int)nameId + 1] + 1;

        Assert.ThrowsExactly<InvalidDataException>(() =>
            PostingCandidates.Gather(block, [nameId], TestContext.CancellationToken));
    }

    [TestMethod]
    public void Gather_WithABasePostingRowPastTheSlots_ThrowsAndReportsTheRow()
    {
        using var builder = BuildCompletedBlock();
        var block = builder.OpenForWriting();
        var nameId = IdOf(block, Shared);
        var first = (int)block.PostingOffsets[(int)nameId];
        block.PostingRows[first] = block.SlotCapacity;

        var failure = Assert.ThrowsExactly<InvalidDataException>(() =>
            PostingCandidates.Gather(block, [nameId], TestContext.CancellationToken));

        StringAssert.Contains(failure.Message, $"a posting row is {block.SlotCapacity}");
    }

    [TestMethod]
    [DataRow("HeadPastCount")]
    [DataRow("NextNotSmaller")]
    public void Gather_WithADamagedDeltaChain_EndsTheWalkAndKeepsTheBaseRows(string damage)
    {
        using var builder = BuildCompletedBlock();
        var block = builder.OpenForWriting();
        var nameId = IdOf(block, Shared);
        var head = (int)(nameId & (block.BucketCount - 1));
        PostingQueryTestSupport.AppendDelta(block, 3, nameId);
        switch (damage)
        {
            case "HeadPastCount": block.DeltaHeads[head] = block.DeltaEntryCount + 1; break;
            default: block.DeltaEntries[1].Next = 1; break;
        }

        using var candidates = PostingCandidates.Gather(block, [nameId], TestContext.CancellationToken);

        var expected = damage == "NextNotSmaller" ? new uint[] { 1, 2, 3 } : [1u, 2u];
        CollectionAssert.AreEqual(expected, candidates.Rows.ToArray());
    }

    [TestMethod]
    public void Gather_SkipsDeltaEntriesOfAnotherNameOrBeyondTheRowCount()
    {
        using var builder = BuildCompletedBlock();
        var block = builder.OpenForWriting();
        var nameId = IdOf(block, Shared);
        var otherId = IdOf(block, "other.txt");
        var head = (int)(nameId & (block.BucketCount - 1));
        // Newest first: a row past the captured row count, then another name sharing the head slot, then a valid row.
        PostingQueryTestSupport.AppendDelta(block, 3, nameId);
        block.DeltaEntries[2] = new DeltaEntry { Row = 0, NameId = otherId, Next = 1 };
        block.DeltaEntries[3] = new DeltaEntry { Row = block.RowCount + 10, NameId = nameId, Next = 2 };
        block.PublishDeltaEntryCount(3);
        block.DeltaHeads[head] = 3;

        using var candidates = PostingCandidates.Gather(block, [nameId], TestContext.CancellationToken);

        CollectionAssert.AreEqual(new uint[] { 1, 2, 3 }, candidates.Rows.ToArray());
    }
}
