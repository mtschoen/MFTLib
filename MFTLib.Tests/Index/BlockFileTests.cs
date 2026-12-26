using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public class BlockFileTests
{
    static readonly DateTime ScanMoment = new(2026, 9, 2, 10, 0, 0, DateTimeKind.Utc);

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void Open_BlockWithoutCompleteFlag_IsRejected()
    {
        using var builder = new SyntheticBlockBuilder(onDisk: true);
        builder.AddRoot();

        using var block = BlockFile.Open(builder.BlockPath, builder.VolumeSerial, out var validation);
        Assert.AreEqual(BlockValidationResult.Incomplete, validation);
        Assert.IsNull(block);
    }

    [TestMethod]
    public void CompletedBlock_OpensAndRoundTripsRowsAndNames()
    {
        using var builder = new SyntheticBlockBuilder(onDisk: true);
        var root = builder.AddRoot();
        var childRow = builder.AddRow("report.pdf", new RowColumns(root, RowFlags.InUse, 32,
            4096, ScanMoment.Ticks, 0));
        builder.Complete(ScanMoment);

        using var block = builder.OpenForReading(out var validation);
        Assert.IsNull(validation);
        Assert.IsNotNull(block);

        Assert.AreEqual(BlockLayout.Magic, block.Header.Magic);
        Assert.AreEqual(BlockLayout.FormatVersion, block.Header.FormatVersion);
        Assert.AreEqual(ProducerKind.Enumeration, block.Header.ProducerKind);
        Assert.AreEqual(2u, block.Header.RowCount);
        Assert.AreEqual(2u, block.Header.LiveRowCount);
        Assert.AreEqual(ScanMoment, block.Header.ScanTimestampUtc);

        var row = block.Rows[(int)childRow];
        Assert.AreEqual(root, row.ParentRow);
        Assert.AreEqual(4096L, row.Size);
        Assert.AreEqual(32u, row.Attributes);
        Assert.IsTrue(row.IsInUse);
        Assert.IsFalse(row.IsDirectory);

        Assert.AreEqual("report.pdf", NamePool.ReadRowName(block, childRow).ToString());
    }

    [TestMethod]
    [DynamicData(nameof(BlockRejections.Rows), typeof(BlockRejections))]
    public void Open_CorruptBlock_IsRejected(BlockRejectionKind kind)
    {
        using var builder = new SyntheticBlockBuilder(onDisk: true);
        builder.AddRoot();
        builder.Complete(ScanMoment);
        builder.MutateHeader((ref header) => BlockRejections.Corrupt(ref header, kind));

        using var block = BlockFile.Open(builder.BlockPath, BlockRejections.RequestedSerial(builder.VolumeSerial, kind),
            out var validation);
        Assert.AreEqual(BlockRejections.ExpectedResult(kind), validation);
        Assert.IsNull(block);
    }

    [TestMethod]
    public void Open_PreviousFormatVersion_IsRejected()
    {
        using var builder = new SyntheticBlockBuilder(onDisk: true);
        builder.AddRoot();
        builder.Complete(ScanMoment);
        builder.MutateHeader((ref header) => header.FormatVersion = BlockLayout.FormatVersion - 1);

        using var block = builder.OpenForReading(out var validation);
        Assert.AreEqual(BlockValidationResult.WrongFormatVersion, validation);
        Assert.IsNull(block);
    }

    [TestMethod]
    public void Open_MissingFile_IsReportedWithoutThrowing()
    {
        using var missingFile = new TempFile("mftlib-missing", create: false);
        var missing = missingFile.Path;
        using var block = BlockFile.Open(missing, 1, out var validation);
        Assert.AreEqual(BlockValidationResult.WrongMagic, validation);
        Assert.IsNull(block);
    }

    /// <summary>
    ///     A path the file system cannot even describe (on Windows, one longer than the 32,767
    ///     characters a path may have, which fails describing the file with PathTooLongException)
    ///     is no usable block here, like a missing one: the caller discards it and cold-scans.
    /// </summary>
    [TestMethod]
    public void Open_PathTheFileSystemCannotDescribe_IsReportedWithoutThrowing()
    {
        using var directoryOwner = new TempDirectory("mftlib-overlong", create: false);
        var overLong = Path.Combine(directoryOwner.Path, new string('a', 40_000));

        using var block = BlockFile.Open(overLong, 1, out var validation);

        Assert.AreEqual(BlockValidationResult.WrongMagic, validation);
        Assert.IsNull(block);
    }

    [TestMethod]
    public void Open_TruncatedFile_IsRejectedWithoutThrowing()
    {
        using var builder = new SyntheticBlockBuilder(onDisk: true);
        builder.AddRoot();
        builder.Complete(ScanMoment);
        var truncated = Path.Combine(builder.DirectoryPath, "truncated.mlix");
        var headerPageBytes = new byte[BlockLayout.PageSize];
        using (var reader = new FileStream(builder.BlockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            reader.ReadExactly(headerPageBytes);
        }

        File.WriteAllBytes(truncated, headerPageBytes);

        using var block = BlockFile.Open(truncated, builder.VolumeSerial, out var validation);
        Assert.AreEqual(BlockValidationResult.InconsistentRegions, validation);
        Assert.IsNull(block);
    }

    [TestMethod]
    public void Open_NameDescriptorPastUsedPool_OpensAndTheNameReadThrows()
    {
        using var builder = new SyntheticBlockBuilder(onDisk: true);
        builder.AddRoot();
        var childRow = builder.AddRow("report.pdf", 0, RowFlags.InUse, 4096, ScanMoment, sequenceNumber: 0);
        builder.Complete(ScanMoment);
        builder.MutateNameDescriptor(childRow, uint.MaxValue - 1);

        using var block = builder.OpenForReading(out var validation);

        Assert.IsNull(validation);
        Assert.IsNotNull(block);
        Assert.ThrowsExactly<InvalidDataException>(() => SyntheticNamePool.ReadRowName(block, childRow));
    }

    [TestMethod]
    public void Open_NameDescriptorWithUnpublishedId_OpensAndTheNameReadThrows()
    {
        using var builder = new SyntheticBlockBuilder(onDisk: true);
        builder.AddRoot();
        var childRow = builder.AddRow("report.pdf", 0, RowFlags.InUse, 4096, ScanMoment, sequenceNumber: 0);
        builder.Complete(ScanMoment);
        builder.MutateNameDescriptor(childRow, builder.OpenForWriting().NameEntryCount + 1);

        using var block = builder.OpenForReading(out var validation);

        Assert.IsNull(validation);
        Assert.IsNotNull(block);
        Assert.ThrowsExactly<InvalidDataException>(() => SyntheticNamePool.ReadRowName(block, childRow));
    }

    [TestMethod]
    public void DeleteOnClose_RemovesTheFileWhenDisposed()
    {
        using var directoryOwner = new TempDirectory("mftlib-index");
        var directory = directoryOwner.Path;
        var path = Path.Combine(directory, "volatile.mlix");
        using (TestBlocks.Create(path, namePoolCapacity: 256, volumeSerial: 1, deleteOnClose: true))
        {
            Assert.AreEqual(OperatingSystem.IsWindows(), File.Exists(path));
        }

        Assert.IsFalse(File.Exists(path));
    }

    [TestMethod]
    public void DeleteOnClose_OnNonWindows_LeavesNoFileInTheDirectoryWhileTheBlockStaysUsable()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows removes the file through FILE_FLAG_DELETE_ON_CLOSE; only other platforms unlink after creating.");
        }

        using var directoryOwner = new TempDirectory("mftlib-index");
        var path = Path.Combine(directoryOwner.Path, "volatile.mlix");
        using var block = TestBlocks.Create(path, slotCapacity: 64, namePoolCapacity: 256, volumeSerial: 1, deleteOnClose: true);

        Assert.IsEmpty(Directory.GetFileSystemEntries(directoryOwner.Path));
        block.Rows[3] = default;
        block.SequenceNumbers[5] = 42;
        Assert.AreEqual((ushort)42, block.SequenceNumbers[5]);
    }

    [TestMethod]
    public void Rows_LengthIsSlotCapacityNotRowCount()
    {
        using var builder = new SyntheticBlockBuilder(slotCapacity: 256, onDisk: true);
        builder.AddRoot();
        builder.Complete(ScanMoment);

        using var block = builder.OpenForReading(out _);
        Assert.HasCount(256, block!.Rows);
    }

    [TestMethod]
    public void Dispose_CalledTwice_IsIdempotent()
    {
        using var builder = new SyntheticBlockBuilder(onDisk: true);
        builder.AddRoot();
        builder.Complete(ScanMoment);

        var block = builder.OpenForReading(out _)!;
        block.Dispose();
        block.Dispose();
    }

    [TestMethod]
    public void Length_IsTheTotalMappedByteLength()
    {
        using var builder = new SyntheticBlockBuilder(slotCapacity: 64, namePoolCapacity: 512, onDisk: true);
        builder.AddRoot();
        builder.Complete(ScanMoment);

        using var block = builder.OpenForReading(out _);
        var expectedLength = BlockLayout.TotalBlockBytes(64, 64, BlockLayout.ComputeDeltaCapacity(64), 512);
        Assert.AreEqual(expectedLength, block!.Length);
    }

    [TestMethod]
    public void Create_WithAnEntryCapacityOtherThanTheSlotCapacity_LaysOutAndReopens()
    {
        using var directoryOwner = new TempDirectory("mftlib-entry-capacity");
        var path = Path.Combine(directoryOwner.Path, "entries.mlix");
        var options = TestBlocks.Options(path, slotCapacity: 4096, namePoolCapacity: 1048576,
            volumeSerial: 1) with
        { NameEntryCapacity = 10000 };
        var columns = new RowColumns(0, RowFlags.InUse | RowFlags.Directory, 0, 0, 0, 0);
        using (var block = BlockFile.Create(options))
        {
            Assert.AreEqual(10000u, block.Header.NameEntryCapacity);
            Assert.AreEqual(4096u, block.Header.BucketCount);
            Assert.AreEqual(BlockLayout.TotalBlockBytes(4096, 10000, BlockLayout.ComputeDeltaCapacity(4096), 1048576), block.Length);
            var writer = new BlockWriter(block);
            Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(0, string.Empty, columns));
            writer.Complete(ScanMoment, null, cancellationToken: TestContext.CancellationToken);
        }

        using var reopened = BlockFile.Open(path, 1, out var validation);
        Assert.IsNull(validation);
        Assert.IsNotNull(reopened);
        for (var index = 0; index < 10000; index++)
        {
            Assert.AreEqual(WriteRefusal.None, NamePool.TryGetOrAdd(reopened, $"name-{index}", out _));
        }

        var reopenedWriter = new BlockWriter(reopened);
        Assert.AreNotEqual(WriteRefusal.None, reopenedWriter.TryWriteRow(1, "name-10000", columns));
        reopenedWriter.MarkCapacityExhausted();
        Assert.AreEqual(10000u, reopened.NameEntryCount);
        Assert.IsTrue(reopened.Header.IsCapacityExhausted);
    }

    [TestMethod]
    public void OpenMapping_MappedFileConstructionItselfFails_DisposesTheFileStreamBeforeRethrowing()
    {
        using var directoryOwner = new TempDirectory("mftlib-index");
        var directory = directoryOwner.Path;
        var path = Path.Combine(directory, "empty.mlix");
        File.WriteAllBytes(path, []);

        // An existing but empty file with a zero mapping capacity makes
        // MemoryMappedFile.CreateFromFile itself throw, before it is ever assigned, which
        // exercises the branch that disposes the FileStream directly rather than through it.
        Assert.ThrowsExactly<ArgumentException>(() =>
            FileMapping.Open(path, FileMode.Open, mappingCapacity: 0, viewLength: 0, fileOptions: FileOptions.None));

        // If the failed attempt's FileStream were not disposed, this exclusive reopen would
        // fail with a sharing violation instead of succeeding.
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [TestMethod]
    public void OpenMapping_MappingConstructionFails_ReleasesTheFileHandleBeforeRethrowing()
    {
        using var directoryOwner = new TempDirectory("mftlib-index");
        var directory = directoryOwner.Path;
        var path = Path.Combine(directory, "unmappable.mlix");

        // A view larger than the mapping's own capacity makes CreateViewAccessor throw after
        // the FileStream and MemoryMappedFile already exist, exercising the cleanup path.
        Assert.ThrowsExactly<UnauthorizedAccessException>(() =>
            FileMapping.Open(path, FileMode.Create, mappingCapacity: 4096, viewLength: 8192,
                fileOptions: FileOptions.None));

        // If the failed attempt's FileStream were not disposed, this exclusive reopen would
        // fail with a sharing violation instead of succeeding.
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [TestMethod]
    public void Open_FileLockedWithNoSharing_ReportsWrongMagicWithoutThrowing()
    {
        using var directoryOwner = new TempDirectory("mftlib-index");
        var directory = directoryOwner.Path;
        var path = Path.Combine(directory, "locked.mlix");
        File.WriteAllBytes(path, new byte[BlockLayout.HeaderRegionBytes]);

        // A handle opened with no sharing at all makes OpenMapping's own FileStream
        // construction throw a sharing-violation IOException, exercising the branch
        // that reports it as WrongMagic rather than a validation-level rejection.
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var block = BlockFile.Open(path, 1, out var validation);
        Assert.AreEqual(BlockValidationResult.WrongMagic, validation);
        Assert.IsNull(block);
    }

    [TestMethod]
    public void TryDeleteFailedCreate_FileIsReadOnly_DoesNotThrow()
    {
        using var directoryOwner = new TempDirectory("mftlib-index");
        var directory = directoryOwner.Path;
        var path = Path.Combine(directory, "readonly.mlix");
        File.WriteAllBytes(path, [1, 2, 3]);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            // Windows treats the read-only attribute as delete-denying, so the delete fails with
            // UnauthorizedAccessException and this call swallows it. Unix unlink ignores a file's
            // own permission bits (only the containing directory's write permission matters), so
            // the delete there simply succeeds. Either way this call must not throw.
            FileBlockStore.Instance.TryDeleteFailedCreate(path);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }
        }
    }

    [TestMethod]
    public void TryDeleteFailedCreate_FileIsLockedWithNoSharing_DoesNotThrow()
    {
        using var directoryOwner = new TempDirectory("mftlib-index");
        var directory = directoryOwner.Path;
        var path = Path.Combine(directory, "locked.mlix");
        File.WriteAllBytes(path, [1, 2, 3]);

        // FileShare.None makes Windows' delete fail with a sharing-violation IOException,
        // swallowed by this call. Unix has no mandatory share-mode locking, so unlink
        // succeeds there even with the handle still open. Either way this call must not
        // throw.
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        FileBlockStore.Instance.TryDeleteFailedCreate(path);
    }

    [TestMethod]
    public void BuildAndInitialize_ConstructionFails_DisposesTheMappingAndDeletesTheFile()
    {
        using var directoryOwner = new TempDirectory("mftlib-index");
        var directory = directoryOwner.Path;
        var path = Path.Combine(directory, "partial.mlix");
        var options = TestBlocks.Options(path, namePoolCapacity: 4096);
        var length = BlockLayout.TotalBlockBytes(options.SlotCapacity, options.SlotCapacity, BlockLayout.ComputeDeltaCapacity(options.SlotCapacity), options.NamePoolCapacity);
        var (mappedFile, view, file) = FileMapping.Open(path, FileMode.Create, length, length, FileOptions.None);

        // Disposing the view before handing it over makes acquiring the base pointer in the
        // constructor throw, reproducing the state a real failure leaves behind: the mapping
        // exists and the file is on disk, but no BlockFile owns either of them yet.
        view.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(
            () => BlockFile.BuildAndInitialize(options, length, new BlockMappingParts(mappedFile, view, file)));

        // Cache mode does not delete on close, so nothing else would ever remove this file:
        // it would occupy the canonical path carrying no valid header at all.
        Assert.IsFalse(File.Exists(path), "a failed create must not leave a header-less file behind");

        // A surviving mapping would keep the deleted file alive and fail this outright.
        Assert.IsEmpty(Directory.EnumerateFileSystemEntries(directory));
    }

    [TestMethod]
    public void TryDeleteFailedCreate_ThrowingDiagnosticStillDeletesWithoutThrowing()
    {
        using var directoryOwner = new TempDirectory("mftlib-cleanup");
        var directory = directoryOwner.Path;
        var path = Path.Combine(directory, "rejected.mlix");
        File.WriteAllBytes(path, [1, 2, 3]);
        FileBlockStore.Instance.TryDeleteFailedCreate(path,
            _ => throw new InvalidOperationException("diagnostic sink failed"));
        Assert.IsFalse(File.Exists(path));
    }

    const string CanonicalName = "T-000000000BADF00D.mlix";

    [TestMethod]
    public void Flush_OfABlockInAMemoryStore_ReportsTheWholeBlockToACallerAndAcceptsNone()
    {
        using var directory = new MemoryBlockDirectory();
        using var block = TestBlocks.Create(Path.Combine(directory.Path, CanonicalName));
        var reported = new List<long>();

        block.Flush(null);
        block.Flush(reported.Add);

        Assert.AreSequenceEqual(new[] { block.Length }, reported);
    }

    [TestMethod]
    public void GetNamePoolBytes_PastThePoolOrWithANegativeLength_IsRefused()
    {
        using var block = TestBlocks.Create();
        var capacity = block.NamePoolCapacity;

        Assert.AreEqual(8, block.GetNamePoolBytes(capacity - 8, 8).Length);
        var pastEnd = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => block.GetNamePoolBytes(capacity - 8, 9));
        Assert.AreEqual("offset", pastEnd.ParamName);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => block.GetNamePoolBytes(uint.MaxValue, 8));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => block.GetNamePoolBytes(0, -1));
    }

    [TestMethod]
    [DataRow(typeof(IOException))]
    [DataRow(typeof(UnauthorizedAccessException))]
    public void Open_WhenTheStoreCannotDescribeTheBlock_ReportsNoUsableBlock(Type faultType)
    {
        using var inner = new MemoryBlockStore(new FakeTimeProvider());
        var store = new FaultingBlockStore(inner);
        var path = Path.Combine(Path.GetTempPath(), CanonicalName);
        store.FailTryGetLength = _ => (Exception)Activator.CreateInstance(faultType)!;

        using var block = BlockFile.Open(store, path, 0x0BADF00D, out var validation);

        Assert.IsNull(block);
        Assert.AreEqual(BlockValidationResult.WrongMagic, validation);
    }

    [TestMethod]
    [DataRow(typeof(IOException))]
    [DataRow(typeof(UnauthorizedAccessException))]
    public void Open_WhenTheStoreRefusesTheMapping_ReportsNoUsableBlockAndLeavesTheBlockInPlace(Type faultType)
    {
        using var inner = new MemoryBlockStore(new FakeTimeProvider());
        var store = new FaultingBlockStore(inner);
        var path = Path.Combine(Path.GetTempPath(), CanonicalName);
        store.PrepareDirectory(Path.GetDirectoryName(path)!);
        TestBlocks.Create(path, store: store).Dispose();
        store.FailOpenMapping = _ => (Exception)Activator.CreateInstance(faultType)!;

        using var block = BlockFile.Open(store, path, 0x0BADF00D, out var validation);

        Assert.IsNull(block);
        Assert.AreEqual(BlockValidationResult.WrongMagic, validation);
        Assert.IsTrue(store.Exists(path));
    }

    [TestMethod]
    public void TryReadStoredRootKey_ReadsAWrittenKeyAndRefusesAFileShorterThanOnePage()
    {
        using var inner = new MemoryBlockStore(new FakeTimeProvider());
        var store = new FaultingBlockStore(inner);
        var directory = Path.GetTempPath();
        store.PrepareDirectory(directory);
        var written = Path.Combine(directory, CanonicalName);
        using var block = TestBlocks.Create(written, store: store);
        var truncated = Path.Combine(directory, "T-0000000000000001.mlix");
        using var stub = store.CreateMapping(truncated, BlockLayout.HeaderRegionBytes / 2, deleteOnClose: false).View;

        Assert.IsTrue(BlockFile.TryReadStoredRootKey(store, written, out var root));
        Assert.AreEqual(SeededBlocks.RootFor(written), root);
        Assert.IsFalse(BlockFile.TryReadStoredRootKey(store, truncated, out var missing));
        Assert.AreEqual(default, missing);
    }

    [TestMethod]
    [DataRow(typeof(IOException))]
    [DataRow(typeof(UnauthorizedAccessException))]
    public void TryReadStoredRootKey_WhenTheStoreCannotReadTheStart_ReportsUnreadable(Type faultType)
    {
        using var inner = new MemoryBlockStore(new FakeTimeProvider());
        var store = new FaultingBlockStore(inner);
        store.FailTryReadStart = _ => (Exception)Activator.CreateInstance(faultType)!;

        Assert.IsFalse(BlockFile.TryReadStoredRootKey(store, Path.Combine(Path.GetTempPath(), CanonicalName),
            out var root));
        Assert.AreEqual(default, root);
    }
}
