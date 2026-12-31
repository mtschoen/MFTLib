using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.LinkBlocks;

namespace MFTLib.Tests.Index;

/// <summary>Growth, copy, name compaction, postings and candidate queries over a block with link rows.</summary>
[TestClass]
public sealed class LinkRegionCopyTests
{
    const uint Files = 40;

    /// <summary>A block whose files share buckets with nobody, one file has a removed link, and one name is unused.</summary>
    static BlockFile CreateLinked(bool complete = true)
    {
        var block = Create(Files, complete: complete);
        var writer = new BlockWriter(block);
        for (var link = 0u; link < 30; link++)
        {
            writer.AddLink(FirstFile + link % 7, $"link-{link}");
        }

        Accept(writer.MarkTombstone(LinkLayout.FirstRowIndex + 4));
        Accept(writer.MarkTombstone(LinkLayout.FirstRowIndex + 9));
        writer.AddLink(FirstFile + 20, "reuses-a-slot");
        Accept(writer.TryRenameRow(LinkLayout.FirstRowIndex + 1, "renamed", FolderA));
        return block;
    }

    static BlockFile CreateTarget(BlockFile source, uint? slotCapacity = null, uint? linkCapacity = null) =>
        TestBlocks.Create(producer: ProducerKind.Mft, slotCapacity: slotCapacity ?? source.SlotCapacity,
            namePoolCapacity: source.NamePoolCapacity, rootRow: Root, linkCapacity: linkCapacity ?? source.LinkCapacity);

    static void AssertSameLinks(BlockFile source, BlockFile target)
    {
        Assert.AreEqual(source.LinkRowCount, target.LinkRowCount);
        Assert.AreEqual(source.FreeLinkRow, target.FreeLinkRow);
        for (var ordinal = 0u; ordinal < source.LinkRowCount; ordinal++)
        {
            var row = LinkLayout.FirstRowIndex + ordinal;
            var from = source.LinkEntries[(int)ordinal];
            var to = target.LinkEntries[(int)ordinal];
            Assert.AreEqual(source.NameOf(row), target.NameOf(row));
            Assert.AreEqual(source.RowAt(row).ParentRow, target.RowAt(row).ParentRow);
            Assert.AreEqual(source.RowAt(row).Flags, target.RowAt(row).Flags);
            Assert.AreEqual((from.FileRecordNumber, from.FileSequenceNumber, from.ReuseCounter),
                (to.FileRecordNumber, to.FileSequenceNumber, to.ReuseCounter));
        }

        for (var file = FirstFile; file < FirstFile + Files; file++)
        {
            CollectionAssert.AreEquivalent(new BlockWriter(source).LinksOf(file), new BlockWriter(target).LinksOf(file));
        }

        AssertSound(target);
    }

    [TestMethod]
    public void GrowingTheRecordRegion_MovesNoLinkRow()
    {
        using var source = CreateLinked();
        using var target = CreateTarget(source, slotCapacity: 4 * source.SlotCapacity);

        BlockCopier.Copy(source, target, buildPostings: true, CancellationToken.None);

        AssertSameLinks(source, target);
        new BlockWriter(target).AddLink(FirstFile + 21, "takes-the-free-slot");
        AssertSound(target);
    }

    [TestMethod]
    public void GrowingTheLinkRegion_RelinksEveryBucketForItsNewCount()
    {
        using var source = CreateLinked();
        using var target = CreateTarget(source, linkCapacity: 64 * 1024);
        Assert.AreNotEqual(source.LinkBucketCount, target.LinkBucketCount);

        BlockCopier.Copy(source, target, buildPostings: true, CancellationToken.None);

        AssertSameLinks(source, target);
    }

    [TestMethod]
    public void ACompactingCopy_KeepsTheNamesOnlyLinkRowsUse()
    {
        using var source = CreateLinked();
        Accept(new BlockWriter(source).TryRenameRow(FirstFile + 30, "file-8", FolderA));
        using var references = NameReferences.Count(source);
        using var target = CreateTarget(source);

        BlockCopier.CopyCompacting(source, target, references, CancellationToken.None);

        Assert.IsLessThan(source.NameEntryCount, target.NameEntryCount);
        AssertSameLinks(source, target);
    }

    [TestMethod]
    public void AReferenceCountTakenBeforeALinkWasAdded_NoLongerDescribesTheBlock()
    {
        using var source = CreateLinked();
        using var references = NameReferences.Count(source);
        new BlockWriter(source).AddLink(FirstFile + 9, "link-0");
        new BlockWriter(source).AddLink(FirstFile + 9, "link-1");

        Assert.ThrowsExactly<ArgumentException>(() => references.EnsureDescribes(source));
    }

    [TestMethod]
    public void ATargetWithTooFewLinkRowsOrItsOwn_IsRefused()
    {
        using var source = CreateLinked();
        using var small = CreateTarget(source, linkCapacity: source.LinkRowCount - 1);

        Assert.ThrowsExactly<ArgumentException>(() =>
            BlockCopier.Copy(source, small, buildPostings: false, CancellationToken.None));
    }

    [TestMethod]
    public void Postings_ListLinkRowsAfterRecordRows_FromTheBaseAndFromTheDelta()
    {
        using var block = Create(Files, complete: false);
        var writer = new BlockWriter(block);
        var inBase = writer.AddLink(FirstFile, "file-9");
        writer.Complete(Moment, null, cancellationToken: CancellationToken.None);
        var inDelta = writer.AddLink(FirstFile, "file-9", FolderA);
        AssertSound(block);
        Assert.IsTrue(NamePool.TryFindOrdinal(block, "file-9", out var nameId));

        using var candidates = PostingCandidates.Gather(block, [nameId], CancellationToken.None);

        CollectionAssert.AreEqual(new[] { FirstFile + 1, inBase, inDelta }, candidates.Rows.ToArray());
    }

    [TestMethod]
    [DataRow(4, DisplayName = "sorted by comparison")]
    [DataRow(4000, DisplayName = "sorted through the bitmap")]
    public async Task ExactNameQueries_ReturnLinkRowsInOrder(int links)
    {
        await using var linked = new LinkedRoot(Files, linkCapacity: 4096);
        var (writer, root, pinned) = (linked.Writer, linked.Indexed, linked.Pinned);
        var expected = new List<uint> { FirstFile + 1 };
        for (var link = 0u; link < links; link++)
        {
            expected.Add(writer.AddLink(FirstFile + link % Files, "file-9"));
        }

        var query = new SearchQuery("file-9", NameMatchMode.Exact);

        var found = SearchEngine.Search(pinned, query, null, CancellationToken.None);
        CollectionAssert.AreEqual(expected, found.Select(entry => entry.RowIndex).ToList());
        CollectionAssert.AreEqual(expected,
            SearchEngine.Enumerate(pinned, query, null, CancellationToken.None).Select(entry => entry.RowIndex).ToList());
        CollectionAssert.AreEqual(expected, EnumerateRowIndexes(root, query));
        Assert.AreEqual(LinkedRoot.PathInB("file-9"), found[^1].Path);
        Assert.AreEqual(42, found[^1].Size);
    }

    static List<uint> EnumerateRowIndexes(RootBlock root, SearchQuery query)
    {
        using var borrow = new SnapshotBorrow(root);
        using var enumerator = new IndexRowEnumerator(
            RowEnumerationResources.ForSingle(new QueryScope(borrow, CancellationToken.None), query), query);
        var rows = new List<uint>();
        while (enumerator.MoveNext())
        {
            Assert.AreEqual("file-9", enumerator.Current.Name.ToString());
            Assert.AreEqual(42, enumerator.Current.Size);
            rows.Add(enumerator.Current.ToEntry().RowIndex);
        }

        return rows;
    }

    [TestMethod]
    public async Task APathThroughALink_IsFoundByLookupAndDescribedAsAChangeSite()
    {
        await using var linked = new LinkedRoot(Files);
        var (writer, pinned) = (linked.Writer, linked.Pinned);
        var row = writer.AddLink(FirstFile, "only-a-link");

        Assert.AreEqual(row, LookupEngine.Find(pinned, LinkedRoot.PathInB("only-a-link"), cancellationToken: CancellationToken.None)!.Value.RowIndex);
        Assert.AreEqual(LinkedRoot.PathInB("only-a-link"), IndexNavigation.BuildChangeSite(pinned, row).Path);
        Accept(writer.MarkDeletePending(row, LinkedRoot.PathInB("only-a-link")));
        Assert.AreEqual(LinkedRoot.PathInB("only-a-link"), IndexNavigation.BuildChangeSite(pinned, row).Path);
    }

    [TestMethod]
    public void AnUnnamedLinkRow_IsFoundByTheEmptyNameQuery()
    {
        using var block = Create(Files);
        var row = new BlockWriter(block).AddLink(FirstFile, "");

        using var candidates = PostingCandidates.Gather(block, [0u], CancellationToken.None);

        CollectionAssert.AreEqual(new[] { row }, candidates.Rows.ToArray());
    }

    [TestMethod]
    public void AFullLinkRegion_IsGrownByTheWatchPlanAndByARescan()
    {
        using var block = Create(linkCapacity: 1);
        var writer = new BlockWriter(block);
        writer.AddLink(FirstFile, "fills-it");
        writer.MarkCapacityExhausted();
        var current = WatchGrowthPlan.CapacitiesOf(block);
        using var references = NameReferences.Count(block);

        var plan = WatchGrowthPlan.Plan(current, block.RowCount, WriteRefusal.Links, FirstFile, references.Usage);

        Assert.AreEqual(current with { LinkCapacity = 2 }, plan.Capacities);
        Assert.AreEqual(new BlockCapacities(0, 0, 0, 0, 2), BlockLayout.GrowthMinimum(in block.Header));
        Assert.AreEqual(new BlockCapacities(0, 0, 0, 0, 2), BlockLayout.RetryMinimum(in block.Header));
        Assert.IsTrue(BlockLayout.RetryGrowsCapacity(in block.Header));
        Accept(writer.MarkTombstone(LinkLayout.FirstRowIndex));
        Assert.AreEqual(0u, BlockLayout.RetryMinimum(in block.Header).LinkCapacity, "a free slot is room");
    }
}
