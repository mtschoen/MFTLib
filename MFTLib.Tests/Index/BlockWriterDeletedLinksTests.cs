using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

// Once a block has built its deleted-child links, every writer mutation of a deleted row must keep them current,
// so that reusing an ancestor slot detaches exactly the deleted rows that still hang below it.
[TestClass]
public sealed class BlockWriterDeletedLinksTests : IDisposable
{
    const uint DetachedRow = BlockLayout.DetachedParentRow;

    static readonly RowColumns Directory = new(0, RowFlags.InUse | RowFlags.Directory, 16, 0, 0, 0);

    readonly MemoryBlockDirectory _directory = new("mftlib-deleted-links");

    public void Dispose() => _directory.Dispose();

    static RowColumns Deleted(uint parentRow) => new(parentRow, RowFlags.InUse | RowFlags.Tombstone, 0, 0, 0, 0);

    // Rows 0 (root), 1 and 2 (directories under it); the links are built by a first invalidation of the root.
    (BlockFile Block, BlockWriter Writer) BlockWithLinks()
    {
        var block = TestBlocks.Create(Path.Combine(_directory.Path, "T-000000000BADF00D.mlix"));
        var writer = new BlockWriter(block);
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(0, "", Directory));
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(1, "one", Directory));
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(2, "two", Directory));
        writer.InvalidateDeletedDescendants(0);
        Assert.IsNotNull(block._deletedChildren);
        return (block, writer);
    }

    [TestMethod]
    public void WritingADeletedRowAfterTheLinksExist_LinksItSoReusingItsParentDetachesIt()
    {
        var (block, writer) = BlockWithLinks();
        using (block)
        {
            Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(3, "gone.txt", Deleted(1)));

            writer.InvalidateDeletedDescendants(1);

            Assert.AreEqual(DetachedRow, block.Rows[3].ParentRow);
        }
    }

    [TestMethod]
    public void RenamingADeletedRowToAnotherParent_MovesItsLink()
    {
        var (block, writer) = BlockWithLinks();
        using (block)
        {
            Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(3, "gone.txt", Deleted(1)));
            Assert.AreEqual(WriteRefusal.None, writer.TryRenameRow(3, "gone.txt", 2));

            writer.InvalidateDeletedDescendants(1);
            Assert.AreEqual(2u, block.Rows[3].ParentRow, "the old parent no longer reaches the row");

            writer.InvalidateDeletedDescendants(2);
            Assert.AreEqual(DetachedRow, block.Rows[3].ParentRow);
        }
    }

    [TestMethod]
    public void RenamingADeletedRowWithANewSpellingToAnotherParent_MovesItsLinkToo()
    {
        var (block, writer) = BlockWithLinks();
        using (block)
        {
            Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(3, "gone.txt", Deleted(1)));
            Assert.AreEqual(WriteRefusal.None, writer.TryRenameRow(3, "moved.txt", 2));

            writer.InvalidateDeletedDescendants(1);
            Assert.AreEqual(2u, block.Rows[3].ParentRow);
            writer.InvalidateDeletedDescendants(2);
            Assert.AreEqual(DetachedRow, block.Rows[3].ParentRow);
        }
    }

    [TestMethod]
    public void DetachingADeletedRow_DropsItsLinkFromTheOldParent()
    {
        var (block, writer) = BlockWithLinks();
        using (block)
        {
            Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(3, "gone.txt", Deleted(1)));
            Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(4, "also.txt", Deleted(1)));

            Assert.AreEqual(WriteRefusal.None, writer.DetachRow(3));
            writer.InvalidateDeletedDescendants(1);

            Assert.AreEqual(1L, block._deletedChildren!.Observations._descendantsVisited,
                "only the row still linked under the parent is visited");
            Assert.AreEqual(DetachedRow, block.Rows[4].ParentRow);
        }
    }

    [TestMethod]
    public void InvalidatingAnAncestorPastRowCount_ReturnsWithoutBuildingLinksOrDetaching()
    {
        using var block = TestBlocks.Create(Path.Combine(_directory.Path, "T-000000000BADF00D.mlix"));
        var writer = new BlockWriter(block);
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(0, "", Directory));
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(1, "orphan.txt", Deleted(2)));
        Assert.AreEqual(2u, block.RowCount);

        writer.InvalidateDeletedDescendants(block.RowCount);

        Assert.IsNull(block._deletedChildren);
        Assert.AreEqual(2u, block.Rows[1].ParentRow);
    }
}
