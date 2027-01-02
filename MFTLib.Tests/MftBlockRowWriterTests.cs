using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
public sealed class MftBlockRowWriterTests : IDisposable
{
    static readonly DateTime ModifiedUtc = new(2026, 9, 3, 12, 34, 56, DateTimeKind.Utc);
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
    public void WriteBatches_Issue882_DoesNotAllocateAnAccessScopePerRow()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 8192, namePoolCapacity: 256, volumeSerial: 123, rootRow: 5);
        var writer = new BlockWriter(block);
        var options = new MftScanOptions();
        // Warm the mapping and interning paths before measuring the allocation contract.
        RowWriting.WriteBatches(writer, [[Record(5, "same")]], options, CancellationToken.None);
        const int smallRowCount = 1024;
        const int largeRowCount = 4096;
        // Packing the records into slices is the source's work, so it happens before the writer is measured.
        using var smallSource = new PackedSliceSource([MftParsedSlice.Pack(Records(6, smallRowCount))]);
        using var largeSource = new PackedSliceSource([MftParsedSlice.Pack(Records(6 + smallRowCount, largeRowCount))]);

        var smallAllocated = MeasureAllocatedBytes(() =>
            // ReSharper disable once AccessToDisposedClosure -- measured before the source is disposed
            MftBlockRowWriter.Write(writer, smallSource, options, null, CancellationToken.None));
        var result = default(BlockWriteResult);
        var largeAllocated = MeasureAllocatedBytes(() =>
            // ReSharper disable once AccessToDisposedClosure -- measured before the source is disposed
            result = MftBlockRowWriter.Write(writer, largeSource, options, null,
                CancellationToken.None));

        // One-off allocations (tiered JIT, lazy initialization, coverage instrumentation) land in either
        // call and cancel in the difference; a per-row scope object of at least 24 bytes cannot, so the
        // growth across the extra rows must stay under 4 bytes per row.
        var growth = largeAllocated - smallAllocated;
        var growthBudget = 4L * (largeRowCount - smallRowCount);
        Assert.IsLessThan(growthBudget, growth, "A batch must not allocate a scope object for each row.");
        Assert.AreEqual(6L + smallRowCount + largeRowCount, result.RowCount);
        Assert.AreEqual(1u + smallRowCount + largeRowCount, block.Header.LiveRowCount);
        Assert.AreEqual(1u, block.NameEntryCount);
    }

    private static MftRecord[] Records(int firstRow, int count) =>
        Enumerable.Range(firstRow, count).Select(row => Record((ulong)row, "same")).ToArray();

    private static long MeasureAllocatedBytes(Action action)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [TestMethod]
    public void WriteBatches_MapsColumnsAtRecordNumbersAndReturnsHeaderTotals()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 256, volumeSerial: 123, rootRow: 5);
        MftRecord[] records =
        [
            new(5, 5, new MftRecordFields(3, FileAttributes.Directory, 999, ModifiedUtc.ToFileTimeUtc()), "."),
            new(20, 5, new MftRecordFields(1, FileAttributes.Archive | FileAttributes.Hidden,
                5_000_000_000, ModifiedUtc.ToFileTimeUtc()), "snow\u2603.txt"),
            new(21, 20, new MftRecordFields(0x8001), "unknown")
        ];

        var result = RowWriting.WriteBatches(new BlockWriter(block), [records],
            new MftScanOptions(), CancellationToken.None);

        Assert.AreEqual(5u, block.Rows[20].ParentRow);
        Assert.AreEqual((uint)(FileAttributes.Archive | FileAttributes.Hidden), block.Rows[20].Attributes);
        Assert.AreEqual(5_000_000_000L, block.Rows[20].Size);
        Assert.AreEqual(ModifiedUtc.Ticks, block.Rows[20].ModifiedTicks);
        Assert.AreEqual(RowFlags.InUse, block.Rows[20].Flags);
        Assert.AreEqual("snow\u2603.txt", NamePool.ReadRowName(block, 20).ToString());
        Assert.AreEqual(5u, block.Rows[5].ParentRow);
        Assert.AreEqual(0L, block.Rows[5].Size);
        Assert.AreEqual(RowFlags.InUse | RowFlags.Directory, block.Rows[5].Flags);
        Assert.AreEqual(RowFlags.InUse | RowFlags.SizeUnknown | RowFlags.LastWriteTimeUnknown, block.Rows[21].Flags);
        Assert.AreEqual(0L, block.Rows[21].Size);
        Assert.AreEqual(RowFlags.None, block.Rows[19].Flags);
        Assert.AreEqual(22L, result.RowCount);
        Assert.AreEqual(27L, result.NamePoolUsedBytes); // ASCII root, alignment byte, UTF-16 name, ASCII name.
        Assert.AreEqual(block.Header.RowCount, result.RowCount);
        Assert.AreEqual(block.Header.NamePoolUsed, result.NamePoolUsedBytes);
        Assert.AreEqual(0L, result.SkippedRecordCount);
        Assert.IsFalse(block.Header.IsCapacityExhausted);
        Assert.IsFalse(block.Header.IsComplete);
    }

    [TestMethod]
    [DataRow((FileAttributes)0, FileAttributes.Directory)]
    [DataRow(FileAttributes.Hidden | FileAttributes.System, FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System)]
    [DataRow((FileAttributes)0x10000000, (FileAttributes)0x10000010)]
    public void WriteBatches_ProjectsAttributesFromRecordKind(FileAttributes source, FileAttributes expected)
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft, rootRow: 5);
        MftRecord[] records =
        [
            new(5, 5, new MftRecordFields(3, source), "."),
            new(6, 5, new MftRecordFields(1, FileAttributes.Directory | FileAttributes.Archive), "file.txt")
        ];

        RowWriting.WriteBatches(new BlockWriter(block), [records], new MftScanOptions(), CancellationToken.None);

        Assert.AreEqual((uint)expected, block.Rows[5].Attributes);
        Assert.AreEqual((uint)FileAttributes.Archive, block.Rows[6].Attributes);
    }

    [TestMethod]
    [DataRow(0L)]
    [DataRow(-1L)]
    [DataRow(long.MaxValue)]
    public void WriteBatches_UnrepresentableLastWriteTime_IsStoredAsUnknown(long fileTime)
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 256, volumeSerial: 123, rootRow: 5);
        var record = new MftRecord(20, 5, new MftRecordFields(1, size: 7, modifiedFileTime: fileTime), "record");

        RowWriting.WriteBatches(new BlockWriter(block), [[record]],
            new MftScanOptions(), CancellationToken.None);

        Assert.AreEqual(RowFlags.InUse | RowFlags.LastWriteTimeUnknown, block.Rows[20].Flags);
        Assert.AreEqual(0L, block.Rows[20].ModifiedTicks);
        Assert.AreEqual(7L, block.Rows[20].Size);
    }

    [TestMethod]
    public void WriteBatches_CopiesSequenceNumberIntoItsRecordSlot()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 256, volumeSerial: 123, rootRow: 5);
        var record = new MftRecord(20, 5, new MftRecordFields(1, sequenceNumber: 37), "record");

        RowWriting.WriteBatches(new BlockWriter(block), [[record]],
            new MftScanOptions(), CancellationToken.None);

        Assert.AreEqual((ushort)37, block.SequenceNumbers[20]);
    }

    [TestMethod]
    public void WriteBatches_SlotCapacityOverflowIsCountedAndMarksCapacityExhaustion()
    {
        // The pool is roomy, so only rows ran out and the scan keeps reading: a larger block is never retried for rows.
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 4096, volumeSerial: 123, rootRow: 5);
        var result = RowWriting.WriteBatches(new BlockWriter(block),
            [[Record(32, "overflow"), Record(31, "last")]], new MftScanOptions(), CancellationToken.None);

        Assert.AreEqual(1L, result.SkippedRecordCount);
        Assert.AreEqual(32L, result.RowCount);
        Assert.AreEqual(4L, result.NamePoolUsedBytes);
        Assert.IsTrue(block.Header.IsCapacityExhausted);
    }

    [TestMethod]
    public void WriteBatches_RecordNumberBeyondUInt32AndEmptyNamesAreSkipped()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 256, volumeSerial: 123, rootRow: 5);
        var result = RowWriting.WriteBatches(new BlockWriter(block),
            [[Record((ulong)uint.MaxValue + 1, "overflow"), Record(6, ""), Record(7, "kept")]],
            new MftScanOptions(), CancellationToken.None);

        Assert.AreEqual(2L, result.SkippedRecordCount);
        Assert.AreEqual(8L, result.RowCount);
        Assert.AreEqual(4L, result.NamePoolUsedBytes);
        Assert.AreEqual(RowFlags.None, block.Rows[0].Flags);
        Assert.AreEqual(RowFlags.None, block.Rows[6].Flags);
        Assert.IsFalse(block.Header.IsCapacityExhausted);
    }

    [TestMethod]
    public void WriteBatches_ParentRecordNumberBeyondUInt32IsSkipped()
    {
        // Both identifiers are 48-bit on disk. Truncating the parent instead of skipping
        // the record would silently point the child at an unrelated row rather than leave
        // it out of the block.
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 256, volumeSerial: 123, rootRow: 5);
        var result = RowWriting.WriteBatches(new BlockWriter(block),
            [[RecordWithParent(8, (ulong)uint.MaxValue + 1, "orphan"), Record(9, "kept")]],
            new MftScanOptions(), CancellationToken.None);

        Assert.AreEqual(1L, result.SkippedRecordCount);
        Assert.AreEqual(RowFlags.None, block.Rows[8].Flags);
        Assert.AreEqual("kept", NamePool.ReadRowName(block, 9).ToString());
    }

    [TestMethod]
    public void WriteBatches_NamePoolOverflowStopsReadingFurtherRecordsAndBatches()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 4, volumeSerial: 123, rootRow: 5);
        var batchesRequested = 0;

        IEnumerable<IReadOnlyList<MftRecord>> Batches()
        {
            batchesRequested++;
            yield return [Record(5, "abc"), Record(6, "long"), Record(7, "z")];
            batchesRequested++;
            yield return [Record(8, "y")];
        }

        var result = RowWriting.WriteBatches(new BlockWriter(block),
            Batches(), new MftScanOptions(), CancellationToken.None);

        Assert.AreEqual(1, batchesRequested);
        Assert.AreEqual(1L, result.SkippedRecordCount);
        Assert.AreEqual(6L, result.RowCount);
        Assert.AreEqual(3L, result.NamePoolUsedBytes);
        Assert.AreEqual(RowFlags.None, block.Rows[6].Flags);
        Assert.IsTrue(block.Header.IsCapacityExhausted);
    }

    [TestMethod]
    public void WriteBatches_NameEntryExhaustionStopsReadingFurtherRecords()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 4096, nameEntryCapacity: 2, volumeSerial: 123, rootRow: 5);
        var requested = 0;

        IEnumerable<IReadOnlyList<MftRecord>> Batches()
        {
            requested++;
            yield return [Record(5, "a"), Record(6, "b"), Record(7, "c")];
            requested++;
            yield return [Record(8, "d")];
        }

        var result = RowWriting.WriteBatches(new BlockWriter(block),
            Batches(), new MftScanOptions(), CancellationToken.None);

        Assert.AreEqual(1, requested);
        Assert.AreEqual(1L, result.SkippedRecordCount);
        Assert.IsTrue(block.Header.IsCapacityExhausted);
    }

    [TestMethod]
    public void WriteBatches_WritesEachBatchBeforeRequestingTheNextAndPublishesOneStepPerSlice()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 256, volumeSerial: 123, rootRow: 5);
        var operation = new RecordingOperationReporter();
        var writer = new BlockWriter(block);

        IEnumerable<IReadOnlyList<MftRecord>> Batches()
        {
            yield return [Record(5, ".")];
            Assert.AreEqual(".", NamePool.ReadRowName(writer.Block, 5).ToString());
            yield return [Record(20, "file"), Record(21, "")];
        }

        RowWriting.WriteBatches(writer, Batches(), new MftScanOptions(), MftRowValidation.None,
            operation, CancellationToken.None);

        Assert.AreSequenceEqual([MftBlockRowWriter.WriteStep, MftBlockRowWriter.WriteStep], operation.Steps);
    }

    [TestMethod]
    public void WriteBatches_CancelledBeforeStartingDoesNotEnumerate()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 256, volumeSerial: 123, rootRow: 5);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cancellationToken = cancellation.Token;
        var writer = new BlockWriter(block);

        IEnumerable<IReadOnlyList<MftRecord>> Batches()
        {
            Assert.Fail("A cancelled scan must not request a batch.");
            yield break;
        }

        Assert.ThrowsExactly<OperationCanceledException>(() =>
            RowWriting.WriteBatches(writer, Batches(), new MftScanOptions(), cancellationToken));
        Assert.AreEqual(0u, block.Header.RowCount);
        Assert.IsFalse(block.Header.IsComplete);
    }

    [TestMethod]
    public void WriteBatches_CancelledAfterBatchLeavesLaterRowsUnwritten()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 256, volumeSerial: 123, rootRow: 5);
        using var cancellation = new CancellationTokenSource();
        var writer = new BlockWriter(block);
        var cancellationToken = cancellation.Token;

        IEnumerable<IReadOnlyList<MftRecord>> Batches()
        {
            yield return [Record(5, ".")];
            cancellation.Cancel();
            yield return [Record(6, "file")];
        }

        Assert.ThrowsExactly<OperationCanceledException>(() =>
            RowWriting.WriteBatches(writer, Batches(), new MftScanOptions(), cancellationToken));

        Assert.AreEqual(6u, block.Header.RowCount);
        Assert.AreEqual(RowFlags.None, block.Rows[6].Flags);
        Assert.IsFalse(block.Header.IsComplete);
    }

    [TestMethod]
    public void WriteBatches_EmptyInputReturnsExistingHeaderState()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 256, volumeSerial: 123, rootRow: 5);
        var writer = new BlockWriter(block);
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(5, ".", new RowColumns(5, RowFlags.InUse, 0, 0, 0, 0)));
        writer.MarkCapacityExhausted();

        var result = RowWriting.WriteBatches(writer, [], new MftScanOptions(), CancellationToken.None);

        Assert.AreEqual(new BlockWriteResult(6, 1, 0), result);
        Assert.IsTrue(block.Header.IsCapacityExhausted);
    }

    [TestMethod]
    public void WriteBatches_WritesEveryInUseRecordWhateverItsName()
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 256, volumeSerial: 123, rootRow: 5);
        MftRecord[] records =
        [
            new(5, 5, new MftRecordFields(3, FileAttributes.Directory, 0, RowWriting.KnownFileTime), "directory"),
            new(10, 5, new MftRecordFields(1, FileAttributes.Normal, 100, RowWriting.KnownFileTime), "a.txt"),
            new(11, 5, new MftRecordFields(1, FileAttributes.Normal, 200, RowWriting.KnownFileTime), ".git"),
            new(12, 5, new MftRecordFields(1, FileAttributes.Normal, 300, RowWriting.KnownFileTime), "HEAD")
        ];

        var result = RowWriting.WriteBatches(
            new BlockWriter(block), [records], new MftScanOptions(), CancellationToken.None);

        Assert.AreEqual(RowFlags.InUse | RowFlags.Directory, block.Rows[5].Flags);
        Assert.AreEqual(RowFlags.InUse, block.Rows[10].Flags);
        Assert.AreEqual(RowFlags.InUse, block.Rows[11].Flags);
        Assert.AreEqual(RowFlags.InUse, block.Rows[12].Flags);
        Assert.AreEqual(13L, result.RowCount);
        Assert.AreEqual(0L, result.SkippedRecordCount);
    }

    static MftRecord Record(ulong recordNumber, string name)
    {
        return new MftRecord(recordNumber, 5, new MftRecordFields(1), name);
    }

    static MftRecord RecordWithParent(ulong recordNumber, ulong parentRecordNumber, string name)
    {
        return new MftRecord(recordNumber, parentRecordNumber, new MftRecordFields(1), name);
    }

    sealed class PackedSliceSource(IReadOnlyList<MftParsedSlice> slices) : IMftSliceSource
    {
        public MftRowValidation Validation => MftRowValidation.None;

        public IEnumerable<MftParsedSlice> Slices() => slices;

        public MftSliceCompletion Finish() => new(0, []);

        public void Dispose()
        {
        }
    }

    [TestMethod]
    [DataRow("length", 30)]
    [DataRow("offset", 16)]
    public void Write_AnEntryWhoseNameLiesOutsideTheStringPool_IsRejectedAsInvalidData(string field, int fieldOffset)
    {
        using var block = TestBlocks.Create(_blockPath, ProducerKind.Mft,
            slotCapacity: 32, namePoolCapacity: 256, volumeSerial: 123, rootRow: 5);
        var slice = MftParsedSlice.Pack([Record(5, "root"), Record(6, "a.txt")]);
        // The second entry's name field now points beyond the pool the slice carries.
        var entry = slice.Entries.AsSpan((int)MFTLibNative.NativeCompactEntrySize);
        entry.Slice(fieldOffset, field == "length" ? sizeof(ushort) : sizeof(ulong)).Fill(0xFF);
        using var source = new PackedSliceSource([slice]);

        var thrown = Assert.ThrowsExactly<InvalidDataException>(() =>
            MftBlockRowWriter.Write(new BlockWriter(block), source, new MftScanOptions(), null, CancellationToken.None));

        Assert.AreEqual("Native MFT string offset is outside its pool", thrown.Message);
    }

    [TestMethod]
    public void PackLinks_RefusesALengthThatWouldBeTruncatedInThePackedEntry()
    {
        var name = new string('x', ushort.MaxValue + 1);

        var failure = Assert.ThrowsExactly<ArgumentException>(() =>
            MftParsedSlice.PackLinks([new MftSyntheticLink(8, 1, 5, 1, name)]));

        Assert.AreEqual("links", failure.ParamName);
        Assert.Contains("Link on record 8", failure.Message);
    }
}
