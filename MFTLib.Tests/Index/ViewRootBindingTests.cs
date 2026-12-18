using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using DirectoryView = MFTLib.Tests.Index.ViewRootLineageTests.DirectoryView;

namespace MFTLib.Tests.Index;

/// <summary>
///     How a directory view's binding is kept, rechecked and given up: a block root is always bound, a path outside
///     the volume never resolves, an absent view resolves again only for a batch that can change its walk, and an
///     admitted row that no longer matches (replaced sequence, freed, past the row count, or at the end of an
///     unrenderable parent chain) is looked up again instead of trusted.
/// </summary>
[TestClass]
public sealed class ViewRootBindingTests
{
    const uint RootRow = ViewRootLineageTests.RootRow;
    const uint TargetRow = ViewRootLineageTests.TargetRow;
    static readonly DateTime Moment = new(2026, 11, 15, 0, 0, 0, DateTimeKind.Utc);
    static readonly RowColumns RootColumns = new(RootRow, RowFlags.InUse | RowFlags.Directory, 0, 0, 0, 1);

    public TestContext TestContext { get; set; } = null!;

    static RowColumns DirectoryColumns(uint parent, ushort sequence) =>
        new(parent, RowFlags.InUse | RowFlags.Directory, 0x10, 0, 0, sequence);

    static BlockFile SeedOnlyTheRoot()
    {
        var block = TestBlocks.Create(producer: ProducerKind.Mft, rootRow: RootRow);
        var writer = new BlockWriter(block);
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(RootRow, ".", RootColumns));
        writer.Complete(Moment, null);
        return block;
    }

    /// <summary>Row 10 is "target" with the original sequence number, but its parent chain never ends within the depth cap.</summary>
    static BlockFile SeedTargetBelowAnEndlessChain()
    {
        const uint chainStart = 11;
        var chainRows = (uint)BlockLayout.MaximumPathDepth + 8;
        var block = TestBlocks.Create(producer: ProducerKind.Mft, slotCapacity: chainStart + chainRows + 8,
            namePoolCapacity: 1 << 19, rootRow: RootRow);
        var writer = new BlockWriter(block);
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(RootRow, ".", RootColumns));
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(TargetRow, "target", DirectoryColumns(chainStart, 2)));
        for (var row = chainStart; row < chainStart + chainRows; row++)
        {
            Assert.AreEqual(WriteRefusal.None,
                writer.TryWriteRow(row, $"d{row}", DirectoryColumns(row + 1 < chainStart + chainRows ? row + 1 : RootRow, 1)));
        }

        writer.Complete(Moment, null);
        return block;
    }

    static RootBlock ViewOver(DirectoryView fixture, ViewRoot view) =>
        new(new VolumeKey('T'), fixture.Mapped, new ViewBorrows(), fixture.VolumePath, null, view);

    [TestMethod]
    public void BlockRootView_IsAlwaysBoundToTheBlocksRootRowAndNeverFollowsABatch()
    {
        using var fixture = new DirectoryView();
        var view = ViewRoot.ForBlockRoot(RootRow);
        using var borrow = new SnapshotBorrow(fixture.RootBlock);

        Assert.IsFalse(view.IsDirectoryView);
        Assert.IsNull(view.MatchablePath);
        Assert.IsTrue(view.IsPresent);
        Assert.AreEqual(RootRow, view.Row);
        Assert.IsTrue(view.Resolve(fixture.RootBlock, TestContext.CancellationToken));
        view.RefreshAfterBatch(fixture.RootBlock, [JournalEntries.Create(10, 1, "target", UsnReason.FileDelete)]);
        Assert.IsTrue(view.TryAdmit(borrow.Pinned!.Value, TestContext.CancellationToken, out var row));
        Assert.AreEqual(borrow.Pinned.Value.Block.Header.RootRow, row);
        Assert.AreEqual(0L, view.ResolutionDescents);
    }

    [TestMethod]
    public void Resolve_ReportsTheBoundRowsSequenceNumber()
    {
        using var fixture = new DirectoryView();

        Assert.IsTrue(fixture.View.Resolve(fixture.RootBlock, TestContext.CancellationToken));

        Assert.AreEqual((ushort)2, fixture.View.Sequence);
        Assert.AreEqual(TargetRow, fixture.View.Row);
    }

    [TestMethod]
    public void ForDirectory_WithABlankVolumeRoot_NeverResolvesAndAnswersAbsentWithoutAnotherDescent()
    {
        using var fixture = new DirectoryView();
        var view = ViewRoot.ForDirectory(Path.Combine(fixture.VolumePath, "target"), RootKind.LiveVolume, string.Empty);
        var rootBlock = ViewOver(fixture, view);

        Assert.IsFalse(view.Resolve(rootBlock, TestContext.CancellationToken));
        Assert.IsFalse(view.IsPresent);
        var descents = view.ResolutionDescents;
        using var borrow = new SnapshotBorrow(rootBlock);
        Assert.IsFalse(view.TryAdmit(borrow.Pinned!.Value, TestContext.CancellationToken, out _));
        Assert.AreEqual(descents, view.ResolutionDescents, "an absence on this mapping is answered without a descent");
    }

    [TestMethod]
    public void ForDirectory_WithABlankVolumeRoot_ResolvesAPathRootedAtTheBlocksRoot()
    {
        using var fixture = new DirectoryView();
        var view = ViewRoot.ForDirectory(Path.DirectorySeparatorChar + "target", RootKind.LiveVolume, string.Empty);

        Assert.IsTrue(view.Resolve(ViewOver(fixture, view), TestContext.CancellationToken));
        Assert.AreEqual(TargetRow, view.Row);
    }

    [TestMethod]
    public void RefreshAfterBatch_OfAnAbsentView_DescendsAgainOnlyForARestructureOfARowItsWalkStoodOn()
    {
        using var fixture = new DirectoryView();
        var view = ViewRoot.ForDirectory(Path.Combine(fixture.VolumePath, "target", "child"), RootKind.LiveVolume,
            fixture.VolumePath);
        var rootBlock = ViewOver(fixture, view);
        Assert.IsFalse(view.Resolve(rootBlock, TestContext.CancellationToken), "the walk stands on row 10 and misses 'child'");
        var descents = view.ResolutionDescents;

        view.RefreshAfterBatch(rootBlock, [JournalEntries.Create(99, 1, "zzz", UsnReason.FileCreate, parentRecordNumber: 7)]);
        view.RefreshAfterBatch(rootBlock,
            [JournalEntries.Create(TargetRow, 2, "other", UsnReason.DataExtend, parentRecordNumber: 77)]);
        Assert.AreEqual(descents, view.ResolutionDescents, "an unrelated record or a non-restructuring reason changes nothing");

        view.RefreshAfterBatch(rootBlock,
            [JournalEntries.Create(TargetRow, 3, "other", UsnReason.RenameOldName, parentRecordNumber: 77)]);

        Assert.AreEqual(descents + 1, view.ResolutionDescents, "a rename of a row the walk stood on looks the path up again");
        Assert.IsFalse(view.IsPresent);
    }

    [TestMethod]
    public void TryAdmit_AfterTheBoundRowsSequenceChanged_BindsTheSameDirectoryAgainWithTheNewSequence()
    {
        using var fixture = new DirectoryView(() => DirectoryView.Seed("target"));
        Assert.IsTrue(fixture.View.Resolve(fixture.RootBlock, TestContext.CancellationToken));
        fixture.Mapped.Replace(fixture.Replacement);
        Assert.AreEqual(WriteRefusal.None, new BlockWriter(fixture.Replacement).TryWriteRow(TargetRow, "target",
            DirectoryColumns(RootRow, 3)));
        var descents = fixture.View.ResolutionDescents;
        using var current = new SnapshotBorrow(fixture.RootBlock);

        Assert.IsTrue(fixture.View.TryAdmit(current.Pinned!.Value, TestContext.CancellationToken, out var row));

        Assert.AreEqual(TargetRow, row);
        Assert.AreEqual((ushort)3, fixture.View.Sequence);
        Assert.AreEqual(descents + 1, fixture.View.ResolutionDescents);
    }

    [TestMethod]
    public void TryAdmit_AfterTheBoundRowWasTombstoned_ReportsTheDirectoryAbsent()
    {
        using var fixture = new DirectoryView(() => DirectoryView.Seed("target"));
        Assert.IsTrue(fixture.View.Resolve(fixture.RootBlock, TestContext.CancellationToken));
        fixture.Mapped.Replace(fixture.Replacement);
        Assert.AreEqual(WriteRefusal.None, new BlockWriter(fixture.Replacement).MarkTombstone(TargetRow));
        using var current = new SnapshotBorrow(fixture.RootBlock);

        Assert.IsFalse(fixture.View.TryAdmit(current.Pinned!.Value, TestContext.CancellationToken, out _));

        Assert.IsFalse(fixture.View.IsPresent);
    }

    [TestMethod]
    public void TryAdmit_WhenTheReplacementHasNoRowAtTheBoundIndex_ReportsTheDirectoryAbsent()
    {
        using var fixture = new DirectoryView(SeedOnlyTheRoot);
        Assert.IsTrue(fixture.View.Resolve(fixture.RootBlock, TestContext.CancellationToken));
        fixture.Mapped.Replace(fixture.Replacement);
        using var current = new SnapshotBorrow(fixture.RootBlock);

        Assert.IsFalse(fixture.View.TryAdmit(current.Pinned!.Value, TestContext.CancellationToken, out _));

        Assert.IsFalse(fixture.View.IsPresent);
    }

    [TestMethod]
    public void TryAdmit_WhenTheBoundRowSitsBelowAnUnrenderableParentChain_ReportsTheDirectoryAbsent()
    {
        using var fixture = new DirectoryView(SeedTargetBelowAnEndlessChain);
        Assert.IsTrue(fixture.View.Resolve(fixture.RootBlock, TestContext.CancellationToken));
        fixture.Mapped.Replace(fixture.Replacement);
        using var current = new SnapshotBorrow(fixture.RootBlock);

        Assert.IsFalse(fixture.View.TryAdmit(current.Pinned!.Value, TestContext.CancellationToken, out _));

        Assert.IsFalse(fixture.View.IsPresent);
    }

    [TestMethod]
    public void CreateMembership_OfADirectoryViewWithNoAdmittedRow_Refuses()
    {
        using var fixture = new DirectoryView();
        Assert.IsTrue(fixture.View.Resolve(fixture.RootBlock, TestContext.CancellationToken));
        using var borrow = new SnapshotBorrow(fixture.RootBlock);

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() =>
            SubtreeAnchor.CreateMembership(borrow.Pinned!.Value, explicitAnchor: null, admittedViewRow: null));

        StringAssert.Contains(failure.Message, "admitted");
        var pinned = borrow.Pinned!.Value;
        Assert.IsTrue(fixture.View.TryAdmit(pinned, TestContext.CancellationToken, out var row));
        using var membership = SubtreeAnchor.CreateMembership(pinned, null, row);
        Assert.IsNotNull(membership);
        Assert.IsTrue(membership.Contains(TargetRow));
        Assert.IsFalse(membership.Contains(RootRow));
    }
}
