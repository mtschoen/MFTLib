using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Removing a deleted row's link costs one sibling examination however many deleted siblings share its
///     parent, so reusing slots never scales with the number of retained deleted siblings.
/// </summary>
[TestClass]
public class DeletedChildLinksTests
{
    const uint ParentRow = 6;
    const uint FirstSiblingRow = 100;
    const int SiblingCount = 300;

    [TestMethod]
    public void ReusingEverySiblingInReverseSlotOrder_ExaminesOneEntryPerReuse()
    {
        var links = LinkSiblings(SiblingCount);

        for (var offset = SiblingCount - 1; offset >= 0; offset--)
        {
            links.RemoveDeletedRow(FirstSiblingRow + (uint)offset, ParentRow);
        }

        Assert.AreEqual(SiblingCount * 1L, links.Observations._siblingsExamined);
    }

    [TestMethod]
    public void RepeatedDeleteAndReuseOfOneSlot_ExaminesOneEntryPerCycleWhileOtherSiblingsRemain()
    {
        var links = LinkSiblings(SiblingCount);
        const uint cycledRow = FirstSiblingRow + SiblingCount;
        const int cycleCount = 250;

        for (var cycle = 0; cycle < cycleCount; cycle++)
        {
            links.AddDeletedRow(cycledRow, ParentRow);
            links.RemoveDeletedRow(cycledRow, ParentRow);
        }

        Assert.AreEqual(cycleCount * 1L, links.Observations._siblingsExamined);
    }

    [TestMethod]
    public void RemovingARowThatWasNeverLinked_IsToleratedAndLeavesTheSiblingsLinked()
    {
        var links = LinkSiblings(3);

        links.RemoveDeletedRow(FirstSiblingRow + 50, ParentRow);
        links.RemoveDeletedRow(FirstSiblingRow, 999);

        Assert.AreEqual(1L, links.Observations._siblingsExamined);
        for (var offset = 0; offset < 3; offset++)
        {
            links.RemoveDeletedRow(FirstSiblingRow + (uint)offset, ParentRow);
        }

        Assert.AreEqual(4L, links.Observations._siblingsExamined);
    }

    static DeletedChildLinks LinkSiblings(int count)
    {
        var links = new DeletedChildLinks();
        for (var offset = 0; offset < count; offset++)
        {
            links.AddDeletedRow(FirstSiblingRow + (uint)offset, ParentRow);
        }

        return links;
    }

    [TestMethod]
    public void ADeletedRowWithADetachedParent_IsNeverLinkedAndHasNothingToUnlink()
    {
        var links = new DeletedChildLinks();

        links.AddDeletedRow(5, BlockLayout.DetachedParentRow);
        links.RemoveDeletedRow(5, BlockLayout.DetachedParentRow);

        Assert.AreEqual(0L, links.Observations._siblingsExamined);
    }

    [TestMethod]
    public void DetachingBelowASlotWhoseDeletedChildNamesItself_LeavesThatRowAlone()
    {
        using var block = TestBlocks.Create();
        var writer = new BlockWriter(block);
        var directory = new RowColumns(0, RowFlags.InUse | RowFlags.Directory, 16, 0, 0, 0);
        for (var row = 0u; row < 5; row++)
        {
            Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(row, $"row-{row}", directory));
        }

        var links = new DeletedChildLinks();
        links.AddDeletedRow(3, 3);
        links.AddDeletedRow(4, 3);

        links.DetachDescendants(block, 3);

        Assert.AreEqual(0u, block.Rows[3].ParentRow, "the reused slot is live again and is not detached");
        Assert.AreEqual(BlockLayout.DetachedParentRow, block.Rows[4].ParentRow);
        Assert.AreEqual(1L, links.Observations._descendantsVisited);
    }
}
