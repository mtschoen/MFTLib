using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.LinkBlocks;

namespace MFTLib.Tests.Index;

/// <summary>
///     Each way a link region can be damaged is refused by the full pass, and by the writer member that meets it, with a
///     diagnostics line and nothing changed.
/// </summary>
[TestClass]
public sealed class LinkRegionCorruptionTests
{
    const uint First = LinkLayout.FirstRowIndex;

    public enum Damage
    {
        ChainCycle,
        EntryToAFreedRow,
        BucketOutsideTheRegion,
        BucketBelowTheRegion,
        NextOutsideTheUsedRows,
        EntryInAnotherBucket,
        FlagWithoutRows,
        RowsWithoutAFlag,
        RowMissingFromItsChain,
        FreeHeadAtALiveRow
    }

    static void Inflict(BlockFile block, Damage damage)
    {
        ref var bucket = ref block.LinkBuckets[block.LinkBucketOf(FirstFile)];
        switch (damage)
        {
            case Damage.ChainCycle: block.LinkEntries[0].Next = bucket; break;
            case Damage.EntryToAFreedRow:
                FileRow.WriteDescriptorWord(ref block.RowAt(First), block.RowAt(First).NameId,
                    RowFlags.InUse | RowFlags.Tombstone | RowFlags.HasOtherLinks);
                break;
            case Damage.BucketOutsideTheRegion: bucket = First + block.LinkCapacity; break;
            case Damage.BucketBelowTheRegion: bucket = FirstFile; break;
            case Damage.NextOutsideTheUsedRows: block.LinkEntries[0].Next = First + block.LinkRowCount; break;
            case Damage.EntryInAnotherBucket: block.LinkEntries[0].FileRecordNumber++; break;
            case Damage.FlagWithoutRows: bucket = 0; break;
            case Damage.RowsWithoutAFlag:
                FileRow.WriteDescriptorWord(ref block.RowAt(FirstFile), block.RowAt(FirstFile).NameId, RowFlags.InUse);
                break;
            case Damage.RowMissingFromItsChain: bucket = block.LinkEntries[1].Next; break;
            case Damage.FreeHeadAtALiveRow: block.PublishFreeLinkRow(First); break;
        }
    }

    static BlockFile CreateDamaged(Damage damage, List<string> diagnostics)
    {
        var block = Create();
        var writer = new BlockWriter(block);
        Assert.AreEqual(First, writer.AddLink(FirstFile, "one"));
        Assert.AreEqual(First + 1, writer.AddLink(FirstFile, "two"));
        AssertSound(block);
        Inflict(block, damage);
        block.Diagnostics = diagnostics.Add;
        return block;
    }

    [TestMethod]
    [DataRow(Damage.ChainCycle, "is a cycle")]
    [DataRow(Damage.EntryToAFreedRow, "free row")]
    [DataRow(Damage.BucketOutsideTheRegion, "outside the")]
    [DataRow(Damage.BucketBelowTheRegion, "outside the")]
    [DataRow(Damage.NextOutsideTheUsedRows, "outside the")]
    [DataRow(Damage.EntryInAnotherBucket, "holds row")]
    [DataRow(Damage.FlagWithoutRows, "has no link row")]
    [DataRow(Damage.RowsWithoutAFlag, "not flagged")]
    [DataRow(Damage.RowMissingFromItsChain, "wrong chain")]
    [DataRow(Damage.FreeHeadAtALiveRow, "wrong chain")]
    public void TheFullPass_NamesTheDamage(Damage damage, string expected)
    {
        using var block = CreateDamaged(damage, []);

        var failure = LinkRegionIntegrity.Check(block);

        Assert.IsNotNull(failure);
        Assert.Contains(expected, failure);
    }

    [TestMethod]
    [DataRow(Damage.ChainCycle)]
    [DataRow(Damage.EntryToAFreedRow)]
    [DataRow(Damage.BucketOutsideTheRegion)]
    [DataRow(Damage.BucketBelowTheRegion)]
    [DataRow(Damage.NextOutsideTheUsedRows)]
    [DataRow(Damage.EntryInAnotherBucket)]
    [DataRow(Damage.FlagWithoutRows)]
    public void ALookup_ThrowsInsteadOfAnsweringFromDamage(Damage damage)
    {
        var diagnostics = new List<string>();
        using var block = CreateDamaged(damage, diagnostics);
        var writer = new BlockWriter(block);

        Assert.ThrowsExactly<InvalidDataException>(() => writer.LinksOf(FirstFile));
        Assert.ThrowsExactly<InvalidDataException>(() => writer.TryFindFileRow(FirstFile, FolderB, "file-9", out _));

        Assert.HasCount(2, diagnostics);
        Assert.Contains("corrupt link region", diagnostics[0]);
    }

    [TestMethod]
    [DataRow(Damage.RowsWithoutAFlag)]
    [DataRow(Damage.FreeHeadAtALiveRow)]
    public void AnAdd_ThrowsAndChangesNothing(Damage damage)
    {
        using var block = CreateDamaged(damage, []);
        var names = block.NameEntryCount;

        Assert.ThrowsExactly<InvalidDataException>(() =>
            new BlockWriter(block).TryAddLinkRow(FirstFile, "three", FileColumns, out _));

        Assert.AreEqual(names, block.NameEntryCount);
        Assert.AreEqual(2u, block.LinkRowCount);
        Assert.AreEqual(0u, block.Header.LinkChangeInProgress);
    }

    [TestMethod]
    public void RemovingARowItsChainLost_ThrowsAndLeavesItLive()
    {
        using var block = CreateDamaged(Damage.RowMissingFromItsChain, []);

        Assert.ThrowsExactly<InvalidDataException>(() => new BlockWriter(block).MarkTombstone(First + 1));

        Assert.IsTrue(block.RowAt(First + 1).IsLive);
        Assert.AreEqual(0u, block.Header.LinkChangeInProgress);
    }

    [TestMethod]
    public void AFlagInABlockWithNoLinkRegion_IsCorrupt()
    {
        using var block = Create(linkCapacity: 0);
        FileRow.WriteDescriptorWord(ref block.RowAt(FirstFile), block.RowAt(FirstFile).NameId,
            RowFlags.InUse | RowFlags.HasOtherLinks);

        Assert.ThrowsExactly<InvalidDataException>(() => new BlockWriter(block).LinksOf(FirstFile));
    }

    [TestMethod]
    public void APostingRowOutsideBothRegions_IsCorrupt()
    {
        using var block = Create(complete: false);
        var writer = new BlockWriter(block);
        writer.AddLink(FirstFile, "posted");
        writer.Complete(Moment, null, cancellationToken: CancellationToken.None);
        Assert.IsTrue(NamePool.TryFindOrdinal(block, "posted", out var nameId));
        block.PostingRows[(int)block.PostingOffsets[(int)nameId]] = First + block.LinkCapacity;

        Assert.ThrowsExactly<InvalidDataException>(() => PostingCandidates.Gather(block, [nameId], CancellationToken.None));
    }

    [TestMethod]
    [DataRow("LinkRowCount")]
    [DataRow("FreeLinkRowBelowTheRegion")]
    [DataRow("FreeLinkRowPastTheUsedRows")]
    [DataRow("LinkCapacity")]
    [DataRow("LinkChangeInProgress")]
    [DataRow("PostingBaseRowCount")]
    public void AnImpossibleHeader_IsRejectedAtOpenAndForASection(string field)
    {
        using var block = Create();
        new BlockWriter(block).AddLink(FirstFile, "one");
        var header = block.Header;
        Assert.IsNull(BlockHeader.Validate(in header, header.VolumeSerial, block.Length));
        Assert.IsNull(BlockHeader.ValidateSection(in header, block.Length));
        switch (field)
        {
            case "LinkRowCount": header.LinkRowCount = header.LinkCapacity + 1; break;
            case "FreeLinkRowBelowTheRegion": header.FreeLinkRow = FirstFile; break;
            case "FreeLinkRowPastTheUsedRows": header.FreeLinkRow = First + 1; break;
            case "LinkCapacity": header.LinkCapacity = LinkLayout.MaximumLinkCapacity; break;
            case "LinkChangeInProgress": header.LinkChangeInProgress = 1; break;
            case "PostingBaseRowCount": header.PostingBaseRowCount = header.RowCount + header.LinkRowCount + 1; break;
        }

        Assert.AreEqual(BlockValidationResult.InconsistentRegions,
            BlockHeader.Validate(in header, header.VolumeSerial, block.Length));
        Assert.AreEqual(BlockValidationResult.InconsistentRegions, BlockHeader.ValidateSection(in header, block.Length));
    }

    [TestMethod]
    public void PublishedCursors_AreAdoptedOnlyWhenTheLinkCursorsFit()
    {
        using var writerSide = Create();
        new BlockWriter(writerSide).AddLink(FirstFile, "one");
        using var client = TestBlocks.Create(producer: ProducerKind.Mft, slotCapacity: writerSide.SlotCapacity,
            namePoolCapacity: writerSide.NamePoolCapacity, rootRow: Root, linkCapacity: writerSide.LinkCapacity);
        var published = writerSide.Header;

        published.LinkRowCount = published.LinkCapacity + 1;
        Assert.IsFalse(client.TryAdoptPublishedCursors(published));
        published = writerSide.Header;
        published.LinkCapacity++;
        Assert.IsFalse(client.TryAdoptPublishedCursors(published));
        Assert.AreEqual(0u, client.LinkRowCount);

        Assert.IsTrue(client.TryAdoptPublishedCursors(writerSide.Header));
        Assert.AreEqual(1u, client.LinkRowCount);
    }
}
