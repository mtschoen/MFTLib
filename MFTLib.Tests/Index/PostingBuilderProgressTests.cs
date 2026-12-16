using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class PostingBuilderProgressTests
{
    [TestMethod]
    public void Build_OverMoreRowsThanTheProgressCadence_ReportsMidPassOnlyToACaller()
    {
        const int rowCount = PostingBuilder.ProgressCadence + 1;
        using var block = TestBlocks.Create(slotCapacity: rowCount + 8, namePoolCapacity: 64);
        Assert.AreEqual(WriteRefusal.None, SyntheticNamePool.TryGetOrAdd(block, "shared.txt", out var nameId));
        for (var row = 0; row < rowCount; row++)
        {
            FileRow.WriteDescriptorWord(ref block.Rows[row], nameId, RowFlags.InUse);
        }

        block.PublishRowCount(rowCount);
        var reports = 0;

        PostingBuilder.Build(block, () => reports++, CancellationToken.None);

        // One report opens each of the two passes, one more lands at the cadence boundary inside each.
        Assert.AreEqual(4, reports);
        Assert.AreEqual((uint)rowCount, block.PostingBaseRowCount);
        PostingBuilder.Build(block, null, CancellationToken.None);
        Assert.AreEqual(4, reports);
        Assert.AreEqual((uint)rowCount, block.PostingBaseRowCount);
        Assert.IsNull(SyntheticNamePool.CheckPostingIntegrity(block));
    }
}
