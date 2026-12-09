using System.Buffers.Binary;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     What a dump import accepts and what it rejects, through the producer and through an index
///     opened on the public factory. A rejected dump settles the volume as a producer failure with
///     the check's own message; an accepted one is a complete block with a zero journal cursor.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class MftDumpValidationTests : IDisposable
{
    const string RecordSizeMessage = "Invalid or unsupported MFT record size.";
    const string PartialRecordMessage = "File size is not a whole multiple of record size.";
    const string NoRootMessage = "The dump has no valid allocated root record.";
    const string DuplicateMessage = "The dump contains duplicate base record numbers.";
    const string OutsideIndexMessage = "The dump contains required record numbers outside the index range.";

    TempDirectory _tempDirectory = null!;
    string TemporaryDirectoryPath => _tempDirectory.Path;

    [TestInitialize]
    public void Initialize()
    {
        _tempDirectory = new TempDirectory("mftlib-dump");
    }

    public void Dispose()
    {
        FileUtilities.Hooks.ResetToDefaults();
        MFTLibNative.Hooks.ResetToDefaults();
        JournalQueryFake.Reset();
        _tempDirectory.Dispose();
    }

    public static IEnumerable<object[]> RejectedDumps =>
    [
        ["empty", Array.Empty<byte>(), "The dump file is empty."],
        ["one byte", new byte[1], "The dump file could not be read completely."],
        ["short header", MftDumpFixture.Standard()[..31], "The dump file could not be read completely."],
        ["bad signature", Changed(dump => dump[0] = (byte)'B'), RecordSizeMessage],
        ["512-byte records", Changed(dump => DeclareRecordSize(dump, 512)), RecordSizeMessage],
        ["2048-byte records", Changed(dump => DeclareRecordSize(dump, 2048)), RecordSizeMessage],
        ["8192-byte records", Changed(dump => DeclareRecordSize(dump, 8192)), RecordSizeMessage],
        ["partial final record", MftDumpFixture.Standard()[..^100], PartialRecordMessage],
        ["invalid fixup", Changed(dump => dump[(7 * 1024) + 510] ^= 0xFF),
            "The dump contains an invalid MFT record fixup."],
        ["no root record", WithRecords(records => records.Remove(5)), NoRootMessage],
        ["freed root", WithRecords(records => records[5] = records[5] with { InUse = false }), NoRootMessage],
        ["root that is a file", WithRecords(records => records[5] = records[5] with { IsDirectory = false }),
            NoRootMessage],
        ["root whose parent is another record", WithRecords(records => records[5] = records[5] with { Parent = 6 }),
            NoRootMessage],
        ["root with a malformed attribute", Changed(dump => BreakFirstAttribute(dump, 5)), NoRootMessage],
        ["parent above 32 bits", WithRecords(records => records[9] = records[9] with { Parent = 0x1_0000_0000 }),
            OutsideIndexMessage],
        ["parent at the top of 48 bits",
            WithRecords(records => records[9] = records[9] with { Parent = 0xFFFF_FFFF_FFFF }), OutsideIndexMessage],
        ["parent past the planned block", WithRecords(records => records[9] = records[9] with { Parent = 10_000_000 }),
            OutsideIndexMessage]
    ];

    [TestMethod]
    [DynamicData(nameof(RejectedDumps))]
    [TestCategory("DumpFile")]
    public async Task Open_RejectedDump_SettlesAsProducerFailedWithTheChecksMessage(string description,
        byte[] dump, string message)
    {
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, dump);

        await using var index = await FileIndex.OpenAsync(Options(path), CancellationToken.None);

        var root = index.Status;
        Assert.AreEqual(RootState.Failed, root.State, description);
        Assert.AreEqual(RootFailureKind.ProducerFailed, root.Failure?.Kind, description);
        Assert.AreEqual(message, root.Failure?.Message, description);
        Assert.IsFalse(root.Watch.IsSupported, description);
    }

    [TestMethod]
    public async Task Open_MissingDump_SettlesAsProducerFailedWithTheOpenError()
    {
        await using var index = await FileIndex.OpenAsync(Options(Path.Combine(TemporaryDirectoryPath, "absent.mft")),
            CancellationToken.None);

        var root = index.Status;
        Assert.AreEqual(RootFailureKind.ProducerFailed, root.Failure?.Kind);
        Assert.StartsWith("Failed to open file. Error: ", root.Failure?.Message);
    }

    [TestMethod]
    [DataRow(1024)]
    [DataRow(4096)]
    [TestCategory("DumpFile")]
    public async Task Open_ValidDump_IsReadyWithEveryRecordsNameSizeAndTime(int recordSize)
    {
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, MftDumpFixture.Standard(recordSize));

        await using var index = await FileIndex.OpenAsync(Options(path), CancellationToken.None);

        var root = index.Status;
        Assert.AreEqual(RootState.Ready, root.State);
        Assert.AreEqual(BlockOrigin.ProducedByScan, root.Block!.Origin);
        Assert.AreEqual(0u, root.Block.SkippedRecordCount);
        Assert.AreEqual(7u, root.Block.LiveRowCount);
        Assert.IsFalse(root.Block.IsCapacityExhausted);
        Assert.IsFalse(root.Watch.IsSupported);
        Assert.IsNull(root.Failure);

        var notes = index.Find("dump:/D/documents/Notes.txt", TestContext.CancellationToken)!.Value;
        Assert.AreEqual(11L, notes.Size);
        Assert.IsTrue(notes.IsSizeKnown);
        Assert.AreEqual(DateTime.FromFileTimeUtc(MftDumpFixture.BaseFileTime + 10_000_000), notes.LastWriteTime);
        Assert.AreEqual(22L, index.Find("dump:/D/documents/Deep/leaf.txt", TestContext.CancellationToken)!.Value.Size);
        Assert.IsFalse(index.Find("dump:/D/sizeless.bin", TestContext.CancellationToken)!.Value.IsSizeKnown);
        Assert.IsTrue(index.Find("dump:/D/documents", TestContext.CancellationToken)!.Value.IsDirectory);
        Assert.AreSequenceEqual(["$MFT", "documents", "sizeless.bin"], [.. index.RootEntry(TestContext.CancellationToken).Children(TestContext.CancellationToken).Select(child => child.Name)], SequenceOrder.InAnyOrder);
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public async Task Open_RecordWithAMalformedAttribute_IsOmittedAndNotCountedAsSkipped()
    {
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, Changed(dump => BreakFirstAttribute(dump, 9)));

        await using var index = await FileIndex.OpenAsync(Options(path), CancellationToken.None);

        var root = index.Status;
        Assert.AreEqual(RootState.Ready, root.State);
        Assert.AreEqual(0u, root.Block!.SkippedRecordCount);
        Assert.AreEqual(6u, root.Block.LiveRowCount);
        Assert.IsNull(index.Find("dump:/D/documents/Deep/leaf.txt", TestContext.CancellationToken));
        Assert.IsNotNull(index.Find("dump:/D/documents/Deep", TestContext.CancellationToken));
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public async Task Open_NeverTouchesTheLiveVolumeThatSharesTheLetter()
    {
        FileUtilities.Hooks._getVolumeHandle = path => throw new AssertFailedException($"A dump opened the volume {path}.");
        JournalQueryFake.Serve(() => throw new AssertFailedException("A dump queried a live journal."));
        MFTLibNative.Hooks._parseMftRecordsWithProgress = (_, _, _, _, _) =>
            throw new AssertFailedException("A dump parsed a live volume.");
        MFTLibNative.Hooks._parseMftRecordsStreaming = (_, _, _, _, _, _) =>
            throw new AssertFailedException("A dump parsed a live volume.");
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, MftDumpFixture.Standard());

        await using var index = await FileIndex.OpenAsync(
            Options(path, MftIndexSources.FromMftDumpFile(path, 'c'), 'C'), CancellationToken.None);

        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.AreEqual("dump:/C/documents/Notes.txt", index.Find("dump:/C/documents/Notes.txt", TestContext.CancellationToken)!.Value.Path);
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public async Task Produce_ValidDump_CompletesABlockWithAZeroCursorAndTheRequestedIdentity()
    {
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, MftDumpFixture.Standard());
        var request = Request() with { CacheTag = new CacheTag("DUMP", 3) };

        var result = await new MftDumpBlockProducer(path, new FakeTimeProvider()).ProduceAsync(request, CancellationToken.None);

        using var block = result.Block;
        var header = block.Header;
        Assert.AreEqual(0u, result.SkippedRecordCount);
        Assert.IsNull(result.CatchUpLoss);
        Assert.AreEqual(0UL, header.UsnJournalIdentifier);
        Assert.AreEqual(0L, header.UsnNextUsn);
        Assert.AreEqual(0u, header.VolumeSerial);
        Assert.AreEqual(ProducerKind.Mft, header.ProducerKind);
        Assert.AreEqual(5u, header.RootRow);
        Assert.AreEqual(new CacheTag("DUMP", 3), header.CacheTag);
        Assert.IsNull(BlockHeader.Validate(in header, 0, block.Length));
        Assert.AreEqual(11u, header.RowCount, "rows are dense by record number, and the last record is 10");
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public async Task Produce_ReportsTheScanTotalThenIndexing()
    {
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, MftDumpFixture.Standard());
        var samples = new List<IndexScanProgress>();
        var request = Request() with { Progress = new SynchronousProgress<IndexScanProgress>(samples.Add) };

        using var block = (await new MftDumpBlockProducer(path, new FakeTimeProvider()).ProduceAsync(request, CancellationToken.None)).Block;

        var scanning = samples.Where(sample => sample.Phase == IndexScanPhase.Scanning).ToArray();
        var indexing = samples.Where(sample => sample.Phase == IndexScanPhase.Indexing).ToArray();
        Assert.IsNotEmpty(scanning);
        Assert.AreEqual(16u, scanning[^1].WrittenRowCount);
        Assert.AreEqual(16u, scanning[^1].ExpectedRowCount);
        Assert.HasCount(1, indexing);
        Assert.AreEqual(0u, indexing[0].WrittenRowCount);
        Assert.IsNull(indexing[0].ExpectedRowCount);
        Assert.IsTrue(samples.All(sample => sample.Root == new VolumeKey('D') && sample.Outcome is null));
        Assert.AreEqual(samples.Count - 1, samples.IndexOf(indexing[0]), "the one Indexing sample is the last");
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public async Task Produce_ReleasesTheDumpFileAfterSuccessAndAfterFailure()
    {
        var valid = MftDumpFixture.WriteFile(TemporaryDirectoryPath, MftDumpFixture.Standard(), "valid.mft");
        var invalid = MftDumpFixture.WriteFile(TemporaryDirectoryPath, Changed(dump => dump[(7 * 1024) + 510] ^= 0xFF),
            "invalid.mft");

        (await new MftDumpBlockProducer(valid, new FakeTimeProvider()).ProduceAsync(Request(), CancellationToken.None)).Block.Dispose();
        await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => new MftDumpBlockProducer(invalid, new FakeTimeProvider()).ProduceAsync(Request(), CancellationToken.None));

        foreach (var path in new[] { valid, invalid })
        {
            await using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.IsGreaterThan(0, exclusive.Length, path);
        }
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public async Task Produce_RejectedDump_LeavesNoBlockFileBehind()
    {
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, WithRecords(records => records.Remove(5)));
        var request = Request(onDisk: true);

        var failure = await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => new MftDumpBlockProducer(path, new FakeTimeProvider()).ProduceAsync(request, CancellationToken.None));

        Assert.AreEqual(NoRootMessage, failure.Message);
        Assert.IsFalse(request.Store.Exists(request.BlockPath));
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public async Task Produce_DumpTheParserRejects_SurfacesTheRejectionAndLeavesNoBlockFile()
    {
        // The parse streams into a block created first, so a rejected dump leaves only scratch space
        // that is disposed with its delete-on-close handle.
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, Changed(dump => dump[(7 * 1024) + 510] ^= 0xFF));
        var blockPath = Path.Combine(TemporaryDirectoryPath, "rejected-block.mlix");
        var request = Request(onDisk: true) with { BlockPath = blockPath };

        var failure = await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => new MftDumpBlockProducer(path, new FakeTimeProvider()).ProduceAsync(request, CancellationToken.None));

        Assert.AreEqual("The dump contains an invalid MFT record fixup.", failure.Message);
        Assert.IsFalse(request.Store.Exists(blockPath));
    }

    [TestMethod]
    public void Produce_SourceWithNoBatches_HasNoRoot()
    {
        var failure = ProduceFails();

        Assert.AreEqual(NoRootMessage, failure.Message);
    }

    [TestMethod]
    public void Produce_DuplicateBaseRecordNumbers_AreRejected()
    {
        var failure = ProduceFails(_ => [Root(), Leaf(7, 5), Leaf(8, 5)], _ => [Leaf(9, 5), Leaf(7, 6)]);

        Assert.AreEqual(DuplicateMessage, failure.Message);
    }

    [TestMethod]
    public void Produce_DuplicateRecordNumbersPastTheBlock_AreRejected()
    {
        var failure = ProduceFails(
            _ => [Root(), Leaf(0x2_0000_0000, 5), Leaf(0x2_0000_0001, 5), Leaf(0x2_0000_0000, 5)]);

        Assert.AreEqual(DuplicateMessage, failure.Message);
    }

    [TestMethod]
    public void Produce_AFreedRecordRepeatingAnAllocatedNumber_IsDroppedNotADuplicate()
    {
        var result = Produce(_ => [Root(), Leaf(7, 5), Leaf(7, 5) with { InUse = false }]);

        using var block = result.Block;
        Assert.AreEqual(0u, result.SkippedRecordCount);
        Assert.AreEqual(8u, block.Header.RowCount);
    }

    [TestMethod]
    public void Produce_ParentAboveThirtyTwoBits_IsRejectedWhileAnOversizedLeafIsSkippedAndCounted()
    {
        var skipped = Produce(capacity =>
            [Root(), Leaf(7, 5), Leaf(0x1_0000_0000, 5), Leaf(capacity, 5), Leaf(capacity + 9, 7)]);
        using var block = skipped.Block;
        var rejected = ProduceFails(_ => [Root(), Leaf(7, 0x1_0000_0000)]);

        Assert.AreEqual(3u, skipped.SkippedRecordCount, "one record above 32 bits and two past the block");
        Assert.IsTrue(block.Header.IsCapacityExhausted, "a row past the block marks the block as capacity exhausted");
        Assert.AreEqual(OutsideIndexMessage, rejected.Message);
    }

    [TestMethod]
    public void Produce_ParentAtTheLastRowIsAccepted_AndOneRowPastItIsRejected()
    {
        using var accepted = Produce(capacity => [Root(), Leaf(7, capacity - 1)]).Block;
        var rejected = ProduceFails(capacity => [Root(), Leaf(7, capacity)]);

        Assert.AreEqual(OutsideIndexMessage, rejected.Message);
    }

    [TestMethod]
    [DataRow("no record five", false, true, true, 5UL)]
    [DataRow("freed", true, false, true, 5UL)]
    [DataRow("a file", true, true, false, 5UL)]
    [DataRow("under another record", true, true, true, 6UL)]
    public void Produce_InvalidRoot_IsRejectedOnceEveryBatchIsWritten(string description, bool present,
        bool inUse, bool isDirectory, ulong parent)
    {
        MftRecordTestValues[] root = present
            ? [Root() with { InUse = inUse, IsDirectory = isDirectory, ParentRecordNumber = parent }]
            : [];
        var batchesRead = 0;
        var failure = ProduceFails(_ =>
        {
            batchesRead++;
            return [.. root, Leaf(7, 5)];
        }, _ =>
        {
            batchesRead++;
            return [Leaf(8, 5)];
        });

        Assert.AreEqual(NoRootMessage, failure.Message, description);
        Assert.AreEqual(2, batchesRead, description);
    }

    [TestMethod]
    public void Produce_OnlyFreedRecords_HasNoRoot()
    {
        var failure = ProduceFails(_ => [Root() with { InUse = false }, Leaf(7, 5) with { InUse = false }]);

        Assert.AreEqual(NoRootMessage, failure.Message);
    }

    [TestMethod]
    public async Task Produce_TokenCancelledBeforeTheScan_IsCancelledWithoutOpeningTheDump()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var producer = new MftDumpBlockProducer(Path.Combine(TemporaryDirectoryPath, "absent.mft"), new FakeTimeProvider());

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(
            () => producer.ProduceAsync(Request(), cancellation.Token));
    }

    [TestMethod]
    public void Produce_TokenCancelledBetweenBatches_IsCancelledAndLeavesNoBlockFile()
    {
        using var cancellation = new CancellationTokenSource();
        Action cancel = cancellation.Cancel;
        var token = cancellation.Token;
        var request = Request(onDisk: true);

        var cancelled = Assert.ThrowsExactly<OperationCanceledException>(
            () => WriteBatches(request, CancelAfterFirstBatch(cancel), token));

        Assert.AreEqual(token, cancelled.CancellationToken);
        Assert.IsFalse(request.Store.Exists(request.BlockPath));
    }

    [TestMethod]
    public async Task Produce_NullRequest_Throws()
    {
        var producer = new MftDumpBlockProducer(Path.Combine(TemporaryDirectoryPath, "absent.mft"), new FakeTimeProvider());

        await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            () => producer.ProduceAsync(null!, CancellationToken.None));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("  ")]
    public void Constructor_BlankPath_Throws(string path)
    {
        Assert.ThrowsExactly<ArgumentException>(() => new MftDumpBlockProducer(path, new FakeTimeProvider()), path);
    }

    [TestMethod]
    public void Validation_NullArguments_Throw()
    {
        using var block = TestBlocks.Create(Path.Combine(TemporaryDirectoryPath, "validation.mlix"), ProducerKind.Mft, 64, 1024, volumeSerial: 0, rootRow: 5, deleteOnClose: true);

        Assert.ThrowsExactly<ArgumentNullException>(() => new MftDumpRecordValidation(null!));
    }

    static readonly NtfsVolumeInformation StandardGeometry = new(16 * 1024, 1024);

    static IEnumerable<IReadOnlyList<MftRecord>> CancelAfterFirstBatch(Action cancel)
    {
        yield return [MftRecordFactory.Create(Root()), MftRecordFactory.Create(Leaf(7, 5))];
        cancel();
        yield return [MftRecordFactory.Create(Leaf(8, 5))];
    }

    InvalidDataException ProduceFails(params Func<ulong, MftRecordTestValues[]>[] batches)
    {
        var request = Request(onDisk: true);
        var failure = Assert.ThrowsExactly<InvalidDataException>(() => Produce(request, batches));
        Assert.IsFalse(request.Store.Exists(request.BlockPath), "a rejected import leaves no block file");
        return failure;
    }

    MftBlockProduceResult Produce(params Func<ulong, MftRecordTestValues[]>[] batches) =>
        Produce(Request(), batches);

    // Writes synthetic dump batches directly through the pipeline, sizing each batch against the slot capacity
    // planned from the same WritePlan as the writer.
    static MftBlockProduceResult Produce(MftBlockProduceRequest request, Func<ulong, MftRecordTestValues[]>[] batches)
    {
        var plan = StandardWritePlan();
        ulong capacity = MftBlockCapacity.Plan(plan.Volume, request.MinimumCapacities).SlotCapacity;
        var records = batches.Select(IReadOnlyList<MftRecord> (batch) =>
            batch(capacity).Select(MftRecordFactory.Create).ToArray());
        return WriteBatches(request, records, CancellationToken.None, plan);
    }

    static MftBlockProduceResult WriteBatches(MftBlockProduceRequest request,
        IEnumerable<IReadOnlyList<MftRecord>> batches, CancellationToken cancellationToken,
        MftBlockProducerPipeline.WritePlan? writePlan = null)
    {
        var plan = writePlan ?? StandardWritePlan();
        return MftBlockProducerPipeline.Write(request, plan,
            () => new MftRecordSliceSource(_ => batches, MftRowValidation.Dump), null, cancellationToken);
    }

    static MftBlockProducerPipeline.WritePlan StandardWritePlan() =>
        new(StandardGeometry, new BlockStamp(default, new FakeTimeProvider()), new MftScanOptions());

    MftBlockProduceRequest Request(bool onDisk = false) => new()
    {
        Volume = 'D',
        VolumeSerial = 0,
        BlockPath = Path.Combine(TemporaryDirectoryPath, $"{Guid.NewGuid():N}.mlix"),
        Store = onDisk ? FileBlockStore.Instance : MemoryBlockDirectory.Anonymous,
        DeleteOnClose = true
    };

    static FileIndexOptions Options(string path, MftIndexSource? source = null, char driveLetter = 'D') => new()
    {
        BlockStore = MemoryBlockDirectory.Anonymous,
        MftSource = source ?? MftIndexSources.FromMftDumpFile(path, driveLetter)
    };

    static MftRecordTestValues Root() => new()
    {
        RecordNumber = 5,
        ParentRecordNumber = 5,
        IsDirectory = true,
        FileName = "."
    };

    static MftRecordTestValues Leaf(ulong recordNumber, ulong parent) => new()
    {
        RecordNumber = recordNumber,
        ParentRecordNumber = parent,
        FileName = $"file-{recordNumber}.txt"
    };

    static byte[] Changed(Action<byte[]> change)
    {
        var dump = MftDumpFixture.Standard();
        change(dump);
        return dump;
    }

    static byte[] WithRecords(Action<Dictionary<int, DumpRecord>> change)
    {
        var records = MftDumpFixture.StandardRecords();
        change(records);
        return MftDumpFixture.Build(1024, 16, records);
    }

    static void DeclareRecordSize(byte[] dump, uint recordSize) =>
        BinaryPrimitives.WriteUInt32LittleEndian(dump.AsSpan(0x1C), recordSize);

    // Gives the record's first attribute a length that runs past the record, which the parser
    // refuses to walk, so the record yields no row. No sector tail is touched.
    static void BreakFirstAttribute(byte[] dump, int recordNumber)
    {
        var record = dump.AsSpan(recordNumber * 1024, 1024);
        BinaryPrimitives.WriteUInt32LittleEndian(record[(MftDumpFixture.FirstAttributeOffset(record) + 4)..], 0x7FFF_FFF0);
    }

    public TestContext TestContext { get; set; } = null!;
}
