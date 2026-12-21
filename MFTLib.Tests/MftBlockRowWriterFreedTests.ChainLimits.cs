using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The parent-chain limits of the freed-row trust rule: component count, path length, scratch growth and cancellation.
public sealed partial class MftBlockRowWriterFreedTests
{
    // One-unit names keep the path length inside its limit at the depth limit, so depth alone decides: the freed
    // directories and the freed file make MaximumPathDepth components, which still resolve; one more does not.
    [TestMethod]
    [DataRow(BlockLayout.MaximumPathDepth - 1, true)]
    [DataRow(BlockLayout.MaximumPathDepth, false)]
    public void TrustRule_ComponentLimit(int directoryCount, bool trusted)
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: BlockLayout.MaximumPathDepth + 64, namePoolCapacity: 4096, volumeSerial: 123, rootRow: 5);
        var records = new List<MftRecord> { Root() };
        for (var index = 0; index < directoryCount; index++)
        {
            var recordNumber = (ulong)(20 + index);
            records.Add(Freed(recordNumber, index == 0 ? 5 : recordNumber - 1, "d", 14,
                index == 0 ? RootSequence : (ushort)14, isDirectory: true));
        }

        records.Add(Freed(13, (ulong)(19 + directoryCount), "f", 14, parentSequence: 14));

        RowWriting.WriteBatches(new BlockWriter(block), [records], IncludingFreed, CancellationToken.None);

        Assert.AreEqual(trusted ? (uint)(19 + directoryCount) : BlockLayout.DetachedParentRow,
            block.Rows[13].ParentRow);
    }

    // 109 names of 300 units rebuild to 32,700 units plus 108 separators, past the 32,767-unit path limit.
    [TestMethod]
    [DataRow(108, true)]
    [DataRow(109, false)]
    public void TrustRule_PathLengthLimit(int componentCount, bool trusted)
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 256, namePoolCapacity: 65536, volumeSerial: 123, rootRow: 5);
        var longName = new string('n', 300);
        var records = new List<MftRecord> { Root() };
        for (var index = 0; index < componentCount - 1; index++)
        {
            var recordNumber = (ulong)(20 + index);
            records.Add(Freed(recordNumber, index == 0 ? 5 : recordNumber - 1, longName, 14,
                index == 0 ? RootSequence : (ushort)14, isDirectory: true));
        }

        records.Add(Freed(13, (ulong)(19 + componentCount - 1), longName, 14, parentSequence: 14));

        RowWriting.WriteBatches(new BlockWriter(block), [records], IncludingFreed, CancellationToken.None);

        var expectedUnits = (300L * componentCount) + (componentCount - 1);
        Assert.AreEqual(expectedUnits <= BlockLayout.MaximumPathUnits, trusted,
            "The case table agrees with the limit it exercises.");
        Assert.AreEqual(trusted ? (uint)(19 + componentCount - 1) : BlockLayout.DetachedParentRow,
            block.Rows[13].ParentRow);
    }

    [TestMethod]
    public void TrustRule_DeepChainScratchDoesNotGrowPerComponent()
    {
        const int chainLength = 65536;
        using var shallowBlock = TestBlocks.Create(Path.Combine(_directory.Path, "shallow.bin"), ProducerKind.Mft,
            slotCapacity: chainLength + 32, namePoolCapacity: chainLength * 4, volumeSerial: 123, rootRow: 5);
        using var deepBlock = TestBlocks.Create(Path.Combine(_directory.Path, "deep.bin"), ProducerKind.Mft,
            slotCapacity: chainLength + 32, namePoolCapacity: chainLength * 4, volumeSerial: 123, rootRow: 5);
        long shallowBefore = 0;
        long deepBefore = 0;
        using var shallowSource = new TrustSource(Chain(chainLength, deep: false),
            () => shallowBefore = GC.GetAllocatedBytesForCurrentThread());
        using var deepSource = new TrustSource(Chain(chainLength, deep: true),
            () => deepBefore = GC.GetAllocatedBytesForCurrentThread());

        MftBlockRowWriter.Write(new BlockWriter(shallowBlock), shallowSource, IncludingFreed, null,
            CancellationToken.None);
        var shallowAllocated = GC.GetAllocatedBytesForCurrentThread() - shallowBefore;
        MftBlockRowWriter.Write(new BlockWriter(deepBlock), deepSource, IncludingFreed, null, CancellationToken.None);
        var deepAllocated = GC.GetAllocatedBytesForCurrentThread() - deepBefore;

        var growth = deepAllocated - shallowAllocated;
        Assert.IsLessThan(4L * chainLength, growth,
            "Unresolved chain storage must fit in the verdict array, not a second tuple per component.");
        Assert.AreEqual(BlockLayout.DetachedParentRow, deepBlock.Rows[13].ParentRow);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Cancel after 4096 climb hops")]
    [DataRow(true, DisplayName = "Cancel after 4096 unwind hops")]
    public void TrustRule_DeepChainObservesCancellationDuringResolution(bool unwinding)
    {
        const int chainLength = BlockLayout.MaximumPathDepth;
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: chainLength + 32, namePoolCapacity: chainLength * 4, volumeSerial: 123, rootRow: 5);
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        Action cancel = cancellation.Cancel;
        block.Hooks._freedRowCheckpoint = checkpoint =>
        {
            Assert.IsFalse(token.IsCancellationRequested, "Resolution continued past the cancelled checkpoint.");
            if (checkpoint == (unwinding, 4096))
            {
                cancel();
            }
        };

        var records = Chain(chainLength, deep: true);
        var exception = Assert.ThrowsExactly<OperationCanceledException>(() =>
            RowWriting.WriteBatches(new BlockWriter(block), [records], IncludingFreed, token));

        Assert.AreEqual(token, exception.CancellationToken);
        Assert.AreEqual((uint)records[^1].ParentRecordNumber, block.Rows[13].ParentRow,
            "The over-depth freed leaf must still have its scanned parent.");
    }

    static List<MftRecord> Chain(int length, bool deep)
    {
        var records = new List<MftRecord>(length + 2) { Root() };
        for (var index = 0; index < length; index++)
        {
            var recordNumber = (ulong)(20 + index);
            records.Add(Live(recordNumber, deep && index > 0 ? recordNumber - 1 : 5, "d", 14,
                deep && index > 0 ? (ushort)14 : RootSequence, isDirectory: true));
        }

        records.Add(Freed(13, (ulong)(19 + length), "f", 14, parentSequence: 14));
        return records;
    }

    sealed class TrustSource(IReadOnlyList<MftRecord> records, Action finish) : IMftSliceSource
    {
        public MftRowValidation Validation => MftRowValidation.None;

        public IEnumerable<MftParsedSlice> Slices() => [MftParsedSlice.Pack(records)];

        public MftSliceCompletion Finish()
        {
            finish();
            return new MftSliceCompletion(0, []);
        }

        public void Dispose()
        {
        }
    }
}
