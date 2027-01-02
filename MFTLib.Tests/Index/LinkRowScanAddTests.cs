using System.Runtime.InteropServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.LinkBlocks;

namespace MFTLib.Tests.Index;

/// <summary>A scan's own link adds skip the search for unflagged link rows, and must still build the same region.</summary>
[TestClass]
public sealed class LinkRowScanAddTests
{
    const uint BucketStride = 1024;

    [TestMethod]
    public void AScansAdds_BuildTheRegionTheCheckedAddsBuild()
    {
        uint[] files = [FirstFile, FirstFile + 1, FirstFile + BucketStride];
        using var checkedBlock = Create(files: 2 * BucketStride, complete: false);
        using var scannedBlock = Create(files: 2 * BucketStride, complete: false);
        var checkedWriter = new BlockWriter(checkedBlock);
        var scannedWriter = new BlockWriter(scannedBlock);

        foreach (var name in new[] { "one", "two" })
        {
            foreach (var file in files)
            {
                checkedWriter.AddLink(file, name);
                Accept(scannedWriter.TryAddScannedLinkRow(file, name,
                    FileColumns with { ParentRow = FolderB }));
            }
        }

        CollectionAssert.AreEqual(Bytes(checkedBlock.LinkRows), Bytes(scannedBlock.LinkRows));
        CollectionAssert.AreEqual(Bytes(checkedBlock.LinkEntries), Bytes(scannedBlock.LinkEntries));
        CollectionAssert.AreEqual(Bytes(checkedBlock.LinkBuckets), Bytes(scannedBlock.LinkBuckets));
        CollectionAssert.AreEqual(Bytes(checkedBlock.Rows), Bytes(scannedBlock.Rows));
        Assert.AreEqual(BlockHeader.ReadLiveCounts(in checkedBlock.Header),
            BlockHeader.ReadLiveCounts(in scannedBlock.Header));
        AssertSound(scannedBlock);
    }

    [TestMethod]
    public void AScansAddPastTheRegion_IsRefusedAndChangesNothing()
    {
        using var block = Create(linkCapacity: 1, complete: false);
        var writer = new BlockWriter(block);
        var columns = FileColumns with { ParentRow = FolderB };
        Accept(writer.TryAddScannedLinkRow(FirstFile, "one", columns));

        Assert.AreEqual(WriteRefusal.Links, writer.TryAddScannedLinkRow(FirstFile + 1, "two", columns));

        Assert.AreEqual(1u, block.LinkRowCount);
        Assert.IsFalse(block.IsFlagged(FirstFile + 1));
    }

    [TestMethod]
    public void ForgetScannedName_RefusesACompletedBlockWithoutRemovingTheName()
    {
        using var block = Create(files: 1);
        var writer = new BlockWriter(block);
        var name = block.NameOf(FirstFile);

        Assert.ThrowsExactly<InvalidOperationException>(() => writer.ForgetScannedName(FirstFile));

        Assert.AreEqual(name, block.NameOf(FirstFile));
        Assert.IsTrue(block.RowAt(FirstFile).IsLive);
        AssertSound(block);
    }

    static byte[] Bytes<T>(Span<T> region)
        where T : unmanaged => MemoryMarshal.AsBytes(region).ToArray();
}
