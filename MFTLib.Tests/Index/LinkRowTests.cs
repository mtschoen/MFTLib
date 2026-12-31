using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.LinkBlocks;

namespace MFTLib.Tests.Index;

/// <summary>Adding, finding and removing the names of a file after its first (MFTLib issue 1823, step 2).</summary>
[TestClass]
public sealed class LinkRowTests
{
    const uint BucketStride = 1024;

    [TestMethod]
    public void AddedLink_IsARowAboveTheRecordRange_NamingItsFile()
    {
        using var block = Create();
        var writer = new BlockWriter(block);

        var row = writer.AddLink(FirstFile, "second.txt");

        Assert.AreEqual(LinkLayout.FirstRowIndex, row);
        Assert.AreEqual("second.txt", block.NameOf(row));
        Assert.AreEqual(FolderB, block.RowAt(row).ParentRow);
        Assert.AreEqual(42, block.RowAt(row).Size);
        Assert.AreEqual(FileSequence, block.FileSequenceAt(row));
        Assert.AreEqual(FirstFile, block.LinkEntries[0].FileRecordNumber);
        Assert.IsTrue(block.IsFlagged(FirstFile));
        Assert.IsFalse(block.IsFlagged(FirstFile + 1));
        Assert.AreEqual($"file-{FirstFile}", block.NameOf(FirstFile));
        Assert.AreEqual((8u, 4u), BlockHeader.ReadLiveCounts(in block.Header), "another name is no other file");
        AssertSound(block);
    }

    [TestMethod]
    public void Find_MatchesParentAndExactName_InEitherRegion()
    {
        using var block = Create();
        var writer = new BlockWriter(block);
        var inB = writer.AddLink(FirstFile, "Name.txt");
        var inA = writer.AddLink(FirstFile, "Name.txt", FolderA);
        writer.AddLink(FirstFile + 1, "other.txt");

        Assert.IsTrue(writer.TryFindFileRow(FirstFile, FolderB, "Name.txt", out var found));
        Assert.AreEqual(inB, found);
        Assert.IsTrue(writer.TryFindFileRow(FirstFile, FolderA, "Name.txt", out found));
        Assert.AreEqual(inA, found);
        Assert.IsTrue(writer.TryFindFileRow(FirstFile, FolderA, $"file-{FirstFile}", out found));
        Assert.AreEqual(FirstFile, found);
        Assert.IsFalse(writer.TryFindFileRow(FirstFile, FolderB, "name.txt", out _), "case is exact");
        Assert.IsFalse(writer.TryFindFileRow(FirstFile, FolderB, "other.txt", out _), "another file's link");
        Assert.IsFalse(writer.TryFindFileRow(FirstFile + 2, FolderB, "Name.txt", out _), "a file with one name");
        Assert.IsFalse(writer.TryFindFileRow(4000, FolderB, "Name.txt", out _), "a record never written");
        Assert.IsEmpty(writer.LinksOf(4000));
    }

    [TestMethod]
    public void FilesSharingABucket_KeepTheirOwnLinks()
    {
        using var block = Create(files: 3 * BucketStride);
        var writer = new BlockWriter(block);
        uint[] files = [FirstFile, FirstFile + BucketStride, FirstFile + 2 * BucketStride];
        var expected = files.ToDictionary(file => file, _ => new List<uint>());
        for (var round = 0; round < 3; round++)
        {
            foreach (var file in files)
            {
                expected[file].Insert(0, writer.AddLink(file, $"link-{file}-{round}"));
            }
        }

        Accept(writer.MarkTombstone(expected[files[1]][1]));
        expected[files[1]].RemoveAt(1);

        foreach (var file in files)
        {
            Assert.AreEqual(block.LinkBucketOf(files[0]), block.LinkBucketOf(file));
            CollectionAssert.AreEqual(expected[file], writer.LinksOf(file));
        }

        AssertSound(block);
    }

    [TestMethod]
    public void AFileWith1024Links_AddsFindsAndRemovesEveryOne()
    {
        const int links = 1024;
        using var block = Create(linkCapacity: links);
        var writer = new BlockWriter(block);
        var rows = Enumerable.Range(0, links).Select(link => writer.AddLink(FirstFile, $"link-{link}")).ToArray();

        Assert.HasCount(links, writer.LinksOf(FirstFile));
        for (var link = 0; link < links; link++)
        {
            Assert.IsTrue(writer.TryFindFileRow(FirstFile, FolderB, $"link-{link}", out var found));
            Assert.AreEqual(rows[link], found);
        }

        AssertSound(block);
        foreach (var row in writer.LinksOf(FirstFile))
        {
            Assert.IsTrue(block.IsFlagged(FirstFile));
            Accept(writer.MarkTombstone(row));
        }

        Assert.IsFalse(block.IsFlagged(FirstFile));
        Assert.AreEqual((7u, 4u), BlockHeader.ReadLiveCounts(in block.Header));
        AssertSound(block);
    }

    [TestMethod]
    public void RemovingTheFirstNameWhileLinksSurvive_DeletesItsSlotAndPromotesNothing()
    {
        using var block = Create();
        var writer = new BlockWriter(block);
        var first = writer.AddLink(FirstFile, "one");
        var second = writer.AddLink(FirstFile, "two");

        Accept(writer.MarkTombstone(FirstFile));

        Assert.IsTrue(block.RowAt(FirstFile).IsDeleted);
        Assert.AreEqual($"file-{FirstFile}", block.NameOf(FirstFile));
        Assert.IsTrue(block.IsFlagged(FirstFile));
        CollectionAssert.AreEqual(new[] { second, first }, writer.LinksOf(FirstFile));
        Assert.IsTrue(writer.TryFindFileRow(FirstFile, FolderB, "one", out _));
        Assert.IsFalse(writer.TryFindFileRow(FirstFile, FolderA, $"file-{FirstFile}", out _), "the deleted name");
        var third = writer.AddLink(FirstFile, "three");
        Assert.AreEqual("three", block.NameOf(third));
        AssertSound(block);
    }

    [TestMethod]
    public void TheLiveFileCount_CountsAFileUntilItsLastLiveNameGoes()
    {
        using var block = Create();
        var writer = new BlockWriter(block);
        (uint Rows, uint Files) Counts() => BlockHeader.ReadLiveCounts(in block.Header);
        var first = writer.AddLink(FirstFile, "one");
        var second = writer.AddLink(FirstFile, "two");
        Assert.AreEqual((9u, 4u), Counts());

        Accept(writer.MarkTombstone(FirstFile));
        Assert.AreEqual((8u, 4u), Counts(), "links survive the first name");
        Accept(writer.MarkDeletePending(first, @"T:\B\one"));
        Assert.AreEqual((7u, 4u), Counts());
        Accept(writer.MarkDeletePending(second, @"T:\B\two"));
        Assert.AreEqual((6u, 3u), Counts(), "a pending name is not live");
        var third = writer.AddLink(FirstFile, "three");
        Assert.AreEqual((7u, 4u), Counts());
        Accept(writer.MarkTombstone(first));
        Accept(writer.MarkTombstone(second));
        Assert.AreEqual((7u, 4u), Counts());
        Accept(writer.MarkTombstone(third));
        Assert.AreEqual((6u, 3u), Counts());
        AssertSound(block);
    }

    [TestMethod]
    public void RemovingTheLastLinkRow_ClearsTheFlag()
    {
        using var block = Create();
        var writer = new BlockWriter(block);
        var first = writer.AddLink(FirstFile, "one");
        var second = writer.AddLink(FirstFile, "two");

        Accept(writer.MarkTombstone(second));
        Assert.IsTrue(block.IsFlagged(FirstFile));
        Accept(writer.MarkTombstone(first));

        Assert.IsFalse(block.IsFlagged(FirstFile));
        Assert.IsEmpty(writer.LinksOf(FirstFile));
        Accept(writer.MarkTombstone(first));
        Assert.AreEqual((7u, 4u), BlockHeader.ReadLiveCounts(in block.Header), "removing it again changes nothing");
        AssertSound(block);
    }

    [TestMethod]
    public async Task AReusedLinkSlot_IsANewIncarnation_ThatAnOldHandleNeverReads()
    {
        await using var linked = new LinkedRoot();
        var (block, writer, root) = (linked.Block, linked.Writer, linked.Indexed);
        var row = writer.AddLink(FirstFile, "old");
        var oldHandle = FileEntry.Create(root, row);
        Accept(writer.MarkTombstone(row));

        Assert.IsTrue(oldHandle.IsDeleted);
        Assert.AreEqual("old", oldHandle.Name, "a removed row stays readable until its slot is reused");

        Assert.AreEqual(row, writer.AddLink(FirstFile + 1, "new"));
        var newHandle = FileEntry.Create(root, row);

        Assert.AreEqual(1u, block.IncarnationAt(row));
        Assert.AreEqual("new", newHandle.Name);
        Assert.AreNotEqual(oldHandle, newHandle);
        Assert.IsTrue(oldHandle.IsDeleted);
        Assert.ThrowsExactly<InvalidOperationException>(() => oldHandle.Name);
        AssertSound(block);
    }

    [TestMethod]
    public async Task AReuseCounterPastSixteenBits_StillTellsHandlesApart()
    {
        await using var linked = new LinkedRoot();
        var (block, writer, root) = (linked.Block, linked.Writer, linked.Indexed);
        var row = writer.AddLink(FirstFile, "old");
        var oldHandle = FileEntry.Create(root, row);
        Accept(writer.MarkTombstone(row));
        block.LinkEntries[0].ReuseCounter = ushort.MaxValue;

        writer.AddLink(FirstFile, "new");

        Assert.AreEqual(0x10000u, block.IncarnationAt(row));
        Assert.IsTrue(oldHandle.IsDeleted);
    }

    [TestMethod]
    public void RemovedSlots_AreReusedNewestFirstBeforeFreshOnes()
    {
        using var block = Create(linkCapacity: 3);
        var writer = new BlockWriter(block);
        var rows = new[] { "a", "b", "c" }.Select(name => writer.AddLink(FirstFile, name)).ToArray();
        Assert.AreEqual(WriteRefusal.Links, writer.TryAddLinkRow(FirstFile, "d", FileColumns, out var refused));
        Assert.AreEqual(0u, refused);
        Accept(writer.MarkTombstone(rows[0]));
        Accept(writer.MarkTombstone(rows[2]));

        Assert.AreEqual(rows[2], writer.AddLink(FirstFile, "e"));
        Assert.AreEqual(rows[0], writer.AddLink(FirstFile, "f"));
        Assert.AreEqual(WriteRefusal.Links, writer.TryAddLinkRow(FirstFile, "g", FileColumns, out _));
        AssertSound(block);
    }

    [TestMethod]
    public void ARefusedAdd_ChangesNothing()
    {
        using var block = Create(deltaCapacity: 1);
        var writer = new BlockWriter(block);
        writer.AddLink(FirstFile, "uses-the-delta");
        var names = block.NameEntryCount;

        Assert.AreEqual(WriteRefusal.Delta, writer.TryAddLinkRow(FirstFile + 1, "refused", FileColumns, out _));
        Assert.AreEqual(WriteRefusal.Slots, writer.TryAddLinkRow(block.SlotCapacity, "refused", FileColumns, out _));

        Assert.AreEqual(names, block.NameEntryCount);
        Assert.AreEqual(1u, block.LinkRowCount);
        Assert.IsFalse(block.IsFlagged(FirstFile + 1));
        Assert.AreEqual(0u, block.Header.LinkChangeInProgress);
        AssertSound(block);
    }

    [TestMethod]
    public void AnAddThatNoFileOrLiveNameBacks_IsACallerError()
    {
        using var block = Create();
        var writer = new BlockWriter(block);

        Assert.ThrowsExactly<ArgumentException>(() => writer.TryAddLinkRow(4000, "x", FileColumns, out _));
        Assert.ThrowsExactly<ArgumentException>(() => writer.TryAddLinkRow(FirstFile, "x",
            FileColumns with { Flags = RowFlags.InUse | RowFlags.Tombstone }, out _));
        Assert.ThrowsExactly<ArgumentException>(() => writer.TryAddLinkRow(FirstFile, "x",
            FileColumns with { SequenceNumber = FileSequence + 1 }, out _));
    }

    [TestMethod]
    public void RenameMetadataDetachAndRenamePending_TakeALinkRow()
    {
        using var block = Create();
        var writer = new BlockWriter(block);
        var row = writer.AddLink(FirstFile, "before");

        Accept(writer.SetRenamePending(row, pending: true));
        Assert.AreEqual(RowFlags.InUse | RowFlags.HasOtherLinks | RowFlags.RenamePending, writer.ReadRowFlags(row));
        Accept(writer.TryRenameRow(row, "after", FolderA));
        Accept(writer.SetRenamePending(row, pending: false));
        Assert.IsTrue(writer.UpdateRowMetadata(row, 1, RowFreshness.ContentInvalidated));

        Assert.IsTrue(writer.TryFindFileRow(FirstFile, FolderA, "after", out var found));
        Assert.AreEqual(row, found);
        Assert.IsFalse(block.RowAt(row).SizeKnown);
        Assert.AreEqual((RowFlags)0, writer.ReadRowFlags(row) & RowFlags.RenamePending);
        Accept(writer.DetachRow(row));
        Assert.AreEqual(BlockLayout.DetachedParentRow, block.RowAt(row).ParentRow);
        AssertSound(block);
    }

    [TestMethod]
    public void AnIndexThatNamesNoRow_IsRefusedByEveryMember()
    {
        using var block = Create();
        var writer = new BlockWriter(block);
        foreach (var row in new[] { block.SlotCapacity, LinkLayout.FirstRowIndex, uint.MaxValue })
        {
            Assert.AreEqual(WriteRefusal.Slots, writer.MarkTombstone(row));
            Assert.AreEqual(WriteRefusal.Slots, writer.TryRenameRow(row, "x", FolderA));
            Assert.AreEqual(WriteRefusal.Slots, writer.SetRenamePending(row, pending: true));
            Assert.AreEqual(WriteRefusal.Slots, writer.DetachRow(row));
            Assert.AreEqual(RowFlags.None, writer.ReadRowFlags(row));
            Assert.IsFalse(writer.UpdateRowMetadata(row, 1, RowFreshness.Unchanged));
        }

        Assert.ThrowsExactly<IndexOutOfRangeException>(() => block.RowAt(block.SlotCapacity).Flags);
        Assert.ThrowsExactly<IndexOutOfRangeException>(() => block.RowAt(LinkLayout.FirstRowIndex + block.LinkCapacity).Flags);
    }

    [TestMethod]
    public void ADeletePendingLink_StaysInItsChainUntilItsTombstoneRestoresTheName()
    {
        using var block = Create();
        var writer = new BlockWriter(block);
        var row = writer.AddLink(FirstFile, "held");

        Accept(writer.MarkDeletePending(row, @"T:\B\held"));
        CollectionAssert.AreEqual(new[] { row }, writer.LinksOf(FirstFile));
        Assert.IsFalse(writer.TryFindFileRow(FirstFile, FolderB, "held", out _));
        Accept(writer.MarkTombstone(row));

        Assert.AreEqual("held", block.NameOf(row));
        Assert.IsFalse(block.IsFlagged(FirstFile));
        AssertSound(block);
    }

    [TestMethod]
    public void ARefusedRemovalOfADeletePendingLink_LeavesItLinked()
    {
        using var block = Create(deltaCapacity: 2);
        var writer = new BlockWriter(block);
        var row = writer.AddLink(FirstFile, "held");
        Accept(writer.MarkDeletePending(row, @"T:\B\held"));

        Assert.AreEqual(WriteRefusal.Delta, writer.MarkTombstone(row), "the restored name needs a posting");

        CollectionAssert.AreEqual(new[] { row }, writer.LinksOf(FirstFile));
        Assert.IsTrue(block.IsFlagged(FirstFile));
        Assert.AreEqual(0u, block.Header.LinkChangeInProgress);
        AssertSound(block);
    }

    [TestMethod]
    public void ARecordSlotRewrittenWhileLinksRemain_KeepsTheFlag()
    {
        using var block = Create();
        var writer = new BlockWriter(block);
        writer.AddLink(FirstFile, "of the old file");

        Accept(writer.TryWriteRow(FirstFile, "new file", FileColumns with { SequenceNumber = 4 }));

        Assert.IsTrue(block.IsFlagged(FirstFile));
        AssertSound(block);
    }

    [TestMethod]
    public void DeletedLinkRows_AreDetachedWhenTheirFolderSlotIsReused_ThenRelinkedOnReuse()
    {
        using var block = Create();
        var writer = new BlockWriter(block);
        var before = writer.AddLink(FirstFile, "before the links are built");
        Accept(writer.MarkTombstone(before));
        writer.InvalidateDeletedDescendants(FolderA);
        var after = writer.AddLink(FirstFile, "after");
        Assert.AreEqual(before, after);
        writer.InvalidateDeletedDescendants(FolderB);
        Assert.AreEqual(FolderB, block.RowAt(after).ParentRow, "a live row keeps its parent");

        Accept(writer.MarkTombstone(after));
        writer.InvalidateDeletedDescendants(FolderB);

        Assert.AreEqual(BlockLayout.DetachedParentRow, block.RowAt(after).ParentRow);
    }

    [TestMethod]
    public void ABlockWithNoLinkRegion_RefusesLinksAndFindsNone()
    {
        using var block = Create(linkCapacity: 0);
        var writer = new BlockWriter(block);

        Assert.AreEqual(0u, block.LinkBucketCount);
        Assert.AreEqual(WriteRefusal.Links, writer.TryAddLinkRow(FirstFile, "x", FileColumns, out _));
        Assert.IsEmpty(writer.LinksOf(FirstFile));
        AssertSound(block);
    }
}
