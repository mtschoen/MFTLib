using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     Freed MFT records become deleted rows, and a freed row keeps its parent only when its whole parent chain
///     verifies; every other freed row is detached.
/// </summary>
[TestClass]
public sealed class MftBlockRowWriterFreedTests : IDisposable
{
    const ushort RootSequence = 5;
    static readonly MftScanOptions IncludingFreed = new() { IncludeFreed = true };
    MemoryBlockDirectory _directory = null!;
    string _blockPath = null!;

    [TestInitialize]
    public void Initialize()
    {
        _directory = new MemoryBlockDirectory("mftlib-row-writer");
        _blockPath = Path.Combine(_directory.Path, "block.bin");
    }

    [TestCleanup]
    public void Cleanup() => _directory.Dispose();

    public void Dispose() => Cleanup();

    [TestMethod]
    public void FreedRow_HasTheFlagsAJournalDeleteLeavesAndIsNotLive()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 1024, volumeSerial: 123, rootRow: 5);
        MftRecord[] records =
        [
            Root(),
            Live(20, 5, "live.txt", sequence: 3, parentSequence: RootSequence),
            Freed(21, 5, "freed.txt", sequence: 4, parentSequence: RootSequence),
            Freed(22, 5, "freed-dir", sequence: 9, parentSequence: RootSequence, isDirectory: true)
        ];

        var result = RowWriting.WriteBatches(new BlockWriter(block), [records], IncludingFreed, CancellationToken.None);

        Assert.AreEqual(RowFlags.InUse | RowFlags.Tombstone, block.Rows[21].Flags);
        Assert.AreEqual(RowFlags.InUse | RowFlags.Tombstone | RowFlags.Directory, block.Rows[22].Flags);
        Assert.IsTrue(block.Rows[21].IsDeleted);
        Assert.AreEqual((ushort)4, block.SequenceNumbers[21]);
        Assert.AreEqual("freed.txt", NamePool.ReadRowName(block, 21).ToString());
        Assert.AreEqual(2u, block.Header.LiveRowCount, "Only the root and the live file are live.");
        Assert.AreEqual(23L, result.RowCount);
        Assert.AreEqual(0L, result.SkippedRecordCount);
    }

    [TestMethod]
    public void LiveRows_AreUnchangedWhenFreedRowsAreIncluded()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 1024, volumeSerial: 123, rootRow: 5);

        RowWriting.WriteBatches(new BlockWriter(block), [[Root(), Live(20, 5, "a.txt", 1, RootSequence)]],
            IncludingFreed, CancellationToken.None);

        Assert.AreEqual(RowFlags.InUse | RowFlags.Directory, block.Rows[5].Flags);
        Assert.AreEqual(RowFlags.InUse, block.Rows[20].Flags);
        Assert.AreEqual(5u, block.Rows[20].ParentRow);
    }

    [TestMethod]
    public void FreedRecord_WithoutTheOption_GetsNoRowAndIsNotCounted()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 1024, volumeSerial: 123, rootRow: 5);
        MftRecord[] records = [Root(), Freed(21, 5, "freed.txt", 4, RootSequence)];

        var result = RowWriting.WriteBatches(new BlockWriter(block), [records], new MftScanOptions(), CancellationToken.None);

        Assert.AreEqual(RowFlags.None, block.Rows[21].Flags);
        Assert.AreEqual(6L, result.RowCount);
        Assert.AreEqual(0L, result.SkippedRecordCount);
        Assert.AreEqual(1u, block.Header.LiveRowCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void FreedInclusion_WritesEveryFreedRecordWhateverItsName(bool includeFreed)
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 1024, volumeSerial: 123, rootRow: 5);
        MftRecord[] records =
        [
            Root(),
            Freed(12, 5, "freed-dir", 14, RootSequence, isDirectory: true),
            Freed(13, 12, "ignored.txt", 14, 14),
            Freed(14, 12, "KEEP.txt", 14, 14)
        ];

        RowWriting.WriteBatches(new BlockWriter(block), [records],
            new MftScanOptions { IncludeFreed = includeFreed }, CancellationToken.None);

        Assert.AreEqual(includeFreed, block.Rows[12].IsDeleted);
        Assert.AreEqual(includeFreed, block.Rows[13].IsDeleted);
        Assert.AreEqual(includeFreed, block.Rows[14].IsDeleted);
        if (includeFreed)
        {
            Assert.AreEqual(12u, block.Rows[14].ParentRow, "A freed file under a verified directory keeps its parent.");
        }
    }

    [TestMethod]
    public void TrustedFreedRow_KeepsItsParentAndUntrustedFreedRowIsDetached()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 1024, volumeSerial: 123, rootRow: 5);
        MftRecord[] records =
        [
            Root(),
            Live(12, 5, "dir", sequence: 6, parentSequence: RootSequence, isDirectory: true),
            Freed(13, 12, "trusted.txt", 14, parentSequence: 6),
            Freed(14, 12, "stale.txt", 15, parentSequence: 5)
        ];

        RowWriting.WriteBatches(new BlockWriter(block), [records], IncludingFreed, CancellationToken.None);

        Assert.AreEqual(12u, block.Rows[13].ParentRow);
        Assert.AreEqual(BlockLayout.DetachedParentRow, block.Rows[14].ParentRow);
        Assert.AreEqual("stale.txt", NamePool.ReadRowName(block, 14).ToString());
        Assert.AreEqual(5u, block.Rows[12].ParentRow, "A live row is never detached.");
    }

    [TestMethod]
    public void TrustRule_ParentArrivingInALaterBatch_StillVerifiesTheChild()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 1024, volumeSerial: 123, rootRow: 5);
        var freedFile = Freed(13, 12, "early.txt", 14, parentSequence: 6);
        var directory = Live(12, 5, "dir", 6, RootSequence, isDirectory: true);

        RowWriting.WriteBatches(new BlockWriter(block), [[freedFile], [directory], [Root()]], IncludingFreed, CancellationToken.None);

        Assert.AreEqual(12u, block.Rows[13].ParentRow);
    }

    // Each case builds root -> directory 12 -> freed file 13 and changes one fact of the chain.
    [TestMethod]
    [DataRow(true, (ushort)6, (ushort)6, true, DisplayName = "live parent, equal sequence")]
    [DataRow(true, (ushort)6, (ushort)5, false, DisplayName = "live parent, stored one higher than referenced")]
    [DataRow(true, (ushort)6, (ushort)7, false, DisplayName = "live parent, referenced above stored")]
    [DataRow(false, (ushort)14, (ushort)14, true, DisplayName = "freed parent, equal sequence")]
    [DataRow(false, (ushort)14, (ushort)13, true, DisplayName = "freed parent, stored one higher")]
    [DataRow(false, (ushort)14, (ushort)12, false, DisplayName = "freed parent, stored two higher")]
    [DataRow(false, (ushort)14, (ushort)15, false, DisplayName = "freed parent, referenced above stored")]
    [DataRow(false, (ushort)0, ushort.MaxValue, true, DisplayName = "freed parent, sequence wraps around")]
    [DataRow(true, (ushort)0, ushort.MaxValue, false, DisplayName = "live parent never wraps")]
    public void TrustRule_ParentSequence(bool parentLive, ushort storedSequence, ushort referencedSequence,
        bool trusted)
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 1024, volumeSerial: 123, rootRow: 5);
        var directory = parentLive
            ? Live(12, 5, "dir", storedSequence, RootSequence, isDirectory: true)
            : Freed(12, 5, "dir", storedSequence, RootSequence, isDirectory: true);

        RowWriting.WriteBatches(new BlockWriter(block),
            [[Root(), directory, Freed(13, 12, "file.txt", 20, referencedSequence)]], IncludingFreed, CancellationToken.None);

        Assert.AreEqual(trusted ? 12u : BlockLayout.DetachedParentRow, block.Rows[13].ParentRow);
    }

    [TestMethod]
    public void TrustRule_FinalHopMustMatchTheRootSequence()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 1024, volumeSerial: 123, rootRow: 5);
        MftRecord[] records =
        [
            Root(),
            Freed(12, 5, "dir", 14, parentSequence: RootSequence + 1, isDirectory: true),
            Freed(13, 12, "file.txt", 14, parentSequence: 14)
        ];

        RowWriting.WriteBatches(new BlockWriter(block), [records], IncludingFreed, CancellationToken.None);

        Assert.AreEqual(BlockLayout.DetachedParentRow, block.Rows[12].ParentRow);
        Assert.AreEqual(BlockLayout.DetachedParentRow, block.Rows[13].ParentRow,
            "A file under a directory that does not reach the root does not reach it either.");
    }

    [TestMethod]
    public void TrustRule_MissingOrNonDirectoryParentIsUntrusted()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 1024, volumeSerial: 123, rootRow: 5);
        MftRecord[] records =
        [
            Root(),
            Live(10, 5, "plain.txt", 3, RootSequence),
            Freed(13, 29, "no-such-parent.txt", 14, 0),
            Freed(14, 10, "under-a-file.txt", 14, 3),
            Freed(15, 31, "beyond-the-rows.txt", 14, 0)
        ];

        RowWriting.WriteBatches(new BlockWriter(block), [records], IncludingFreed, CancellationToken.None);

        Assert.AreEqual(BlockLayout.DetachedParentRow, block.Rows[13].ParentRow);
        Assert.AreEqual(BlockLayout.DetachedParentRow, block.Rows[14].ParentRow);
        Assert.AreEqual(BlockLayout.DetachedParentRow, block.Rows[15].ParentRow);
    }

    [TestMethod]
    public void TrustRule_ParentChainCycle_IsUntrustedForEveryMember()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 1024, volumeSerial: 123, rootRow: 5);
        MftRecord[] records =
        [
            Root(),
            Freed(12, 13, "a", 14, parentSequence: 14, isDirectory: true),
            Freed(13, 12, "b", 14, parentSequence: 14, isDirectory: true),
            Freed(14, 12, "leaf.txt", 14, parentSequence: 14)
        ];

        RowWriting.WriteBatches(new BlockWriter(block), [records], IncludingFreed, CancellationToken.None);

        Assert.AreEqual(BlockLayout.DetachedParentRow, block.Rows[12].ParentRow);
        Assert.AreEqual(BlockLayout.DetachedParentRow, block.Rows[13].ParentRow);
        Assert.AreEqual(BlockLayout.DetachedParentRow, block.Rows[14].ParentRow);
    }

    [TestMethod]
    public void TrustRule_ASelfParentedFreedRecordIsUntrusted()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 1024, volumeSerial: 123, rootRow: 5);

        RowWriting.WriteBatches(new BlockWriter(block),
            [[Root(), Freed(12, 12, "loop", 14, parentSequence: 14, isDirectory: true)]], IncludingFreed, CancellationToken.None);

        Assert.AreEqual(BlockLayout.DetachedParentRow, block.Rows[12].ParentRow);
    }

    [TestMethod]
    public void TrustRule_AFreedRootRecordIsNeverTrusted()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 1024, volumeSerial: 123, rootRow: 5);
        var freedRoot = new MftRecord(5, 5, new MftRecordFields(2, FileAttributes.Directory, 0, 0, RootSequence,
            RootSequence), ".");

        RowWriting.WriteBatches(new BlockWriter(block), [[freedRoot]], IncludingFreed, CancellationToken.None);

        Assert.AreEqual(BlockLayout.DetachedParentRow, block.Rows[5].ParentRow);
    }

    [TestMethod]
    public void TrustRule_RootWithoutAStoredNameIsNamedDotAndStillVerifiesTheFinalHop()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 1024, volumeSerial: 123, rootRow: 5);
        var namelessRoot = new MftRecord(5, 5, new MftRecordFields(3, FileAttributes.Directory, 0, 0, RootSequence),
            "");
        MftRecord[] records =
        [
            namelessRoot,
            Freed(12, 5, "dir", 14, parentSequence: RootSequence, isDirectory: true),
            Freed(13, 12, "file.txt", 14, parentSequence: 14)
        ];

        var result = RowWriting.WriteBatches(new BlockWriter(block), [records], IncludingFreed, CancellationToken.None);

        Assert.AreEqual(0L, result.SkippedRecordCount, "The writer names a root with no stored name \".\".");
        Assert.AreEqual(".", NamePool.ReadRowName(block, 5).ToString());
        Assert.AreEqual(5u, block.Rows[12].ParentRow);
        Assert.AreEqual(12u, block.Rows[13].ParentRow);
    }

    [TestMethod]
    public void TrustRule_RootThatGetsNoRowStillVerifiesTheFinalHopFromItsObservedFacts()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 1024, volumeSerial: 123, rootRow: 5);
        // A parent past 32 bits is skipped and counted, so record 5 gets no row; the rule asks it only for its kind
        // and sequence, which the writer observed before skipping it.
        var rowlessRoot = new MftRecord(5, 0x1_0000_0005, new MftRecordFields(3, FileAttributes.Directory, 0, 0,
            RootSequence), ".");
        MftRecord[] records =
        [
            rowlessRoot,
            Freed(12, 5, "dir", 14, parentSequence: RootSequence, isDirectory: true),
            Freed(13, 12, "file.txt", 14, parentSequence: 14)
        ];

        var result = RowWriting.WriteBatches(new BlockWriter(block), [records], IncludingFreed, CancellationToken.None);

        Assert.AreEqual(1L, result.SkippedRecordCount, "the root's out-of-range parent skips it");
        Assert.IsFalse(block.Rows[5].IsInUse);
        Assert.AreEqual(5u, block.Rows[12].ParentRow);
        Assert.AreEqual(12u, block.Rows[13].ParentRow);
    }

    // A nameless directory other than the root cannot be a path component, so a freed child under it is detached
    // and keeps only its bare name; the same chain through a named directory verifies.
    [TestMethod]
    public void TrustRule_NamelessNonRootParent_DetachesTheFreedChildWithItsBareName()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 1024, volumeSerial: 123, rootRow: 5);
        MftRecord[] records =
        [
            Root(),
            Live(12, 5, "", 6, RootSequence, isDirectory: true),
            Freed(13, 12, "orphan.txt", 14, parentSequence: 6),
            Live(14, 5, "named", 7, RootSequence, isDirectory: true),
            Freed(15, 14, "kept.txt", 16, parentSequence: 7)
        ];

        RowWriting.WriteBatches(new BlockWriter(block), [records], IncludingFreed, CancellationToken.None);

        Assert.AreEqual(BlockLayout.DetachedParentRow, block.Rows[13].ParentRow);
        Assert.IsTrue(block.Rows[13].IsDeleted);
        Assert.AreEqual("orphan.txt", NamePool.ReadRowName(block, 13).ToString());
        Assert.AreEqual(14u, block.Rows[15].ParentRow, "The same chain through a named directory verifies.");
    }

    [TestMethod]
    public void TrustRule_WithoutAnyRootRecordNothingIsTrusted()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 1024, volumeSerial: 123, rootRow: 5);

        RowWriting.WriteBatches(new BlockWriter(block),
            [[Freed(12, 5, "dir", 14, parentSequence: RootSequence, isDirectory: true)]], IncludingFreed, CancellationToken.None);

        Assert.AreEqual(BlockLayout.DetachedParentRow, block.Rows[12].ParentRow);
    }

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

    [TestMethod]
    public void DetachedRows_DoNotChangeTheVerdictOfTheirNeighbours()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 1024, volumeSerial: 123, rootRow: 5);
        MftRecord[] records =
        [
            Root(),
            Freed(12, 5, "bad-dir", 14, parentSequence: 99, isDirectory: true),
            Freed(13, 5, "good-dir", 14, parentSequence: RootSequence, isDirectory: true),
            Freed(14, 13, "good.txt", 14, parentSequence: 14)
        ];

        RowWriting.WriteBatches(new BlockWriter(block), [records], IncludingFreed, CancellationToken.None);

        Assert.AreEqual(BlockLayout.DetachedParentRow, block.Rows[12].ParentRow);
        Assert.AreEqual(5u, block.Rows[13].ParentRow);
        Assert.AreEqual(13u, block.Rows[14].ParentRow);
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

    static MftRecord Root() => Live(5, 5, ".", RootSequence, RootSequence, isDirectory: true);

    static MftRecord Live(ulong recordNumber, ulong parent, string name, ushort sequence, ushort parentSequence,
        bool isDirectory = false) =>
        new(recordNumber, parent, new MftRecordFields((ushort)(isDirectory ? 3 : 1),
            isDirectory ? FileAttributes.Directory : FileAttributes.Normal, 0, 0, sequence, parentSequence), name);

    static MftRecord Freed(ulong recordNumber, ulong parent, string name, ushort sequence, ushort parentSequence,
        bool isDirectory = false) =>
        new(recordNumber, parent, new MftRecordFields((ushort)(isDirectory ? 2 : 0),
            isDirectory ? FileAttributes.Directory : FileAttributes.Normal, 0, 0, sequence, parentSequence), name);
}
