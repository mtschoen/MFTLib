using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
[SuppressMessage("Design", "CA1001",
    Justification = "Cleanup is [TestCleanup], the MSTest-idiomatic disposal path this test project uses " +
                     "throughout rather than IDisposable on the test class itself.")]
public class FileEntryTests
{
    static readonly DateTime ScanMoment = new(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc);
    static readonly DateTime FileMoment = new(2026, 8, 30, 14, 5, 0, DateTimeKind.Utc);

    SyntheticBlockBuilder _builder = null!;
    RootBlock[] _snapshot = null!;
    uint _directoryRow;
    uint _fileRow;
    uint _deletedRow;

    [TestInitialize]
    public void Initialize()
    {
        _builder = new SyntheticBlockBuilder();
        var root = _builder.AddRoot();
        _directoryRow = _builder.AddRow("Documents", new RowColumns(root,
            RowFlags.InUse | RowFlags.Directory, (uint)FileAttributes.Directory, 0, ScanMoment.Ticks, 0));
        _fileRow = _builder.AddRow("report.pdf", new RowColumns(_directoryRow, RowFlags.InUse,
            (uint)FileAttributes.Archive, 4096, FileMoment.Ticks, 0));
        _deletedRow = _builder.AddRow("gone.tmp", _directoryRow, RowFlags.InUse | RowFlags.Tombstone, 10,
            FileMoment, sequenceNumber: 0);
        _builder.Complete(ScanMoment);

        var block = _builder.OpenForReading(out _)!;
        var rootBlock = new RootBlock(new VolumeKey(_builder.Drive), block);
        _snapshot = [rootBlock];
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _snapshot.ReleaseNowAsync();
        _builder.Dispose();
    }

    [TestMethod]
    public void FileEntry_IsSixteenBytes()
    {
        Assert.AreEqual(16, Unsafe.SizeOf<FileEntry>());
    }

    [TestMethod]
    public void Properties_ReadStraightFromTheMappedRow()
    {
        var entry = FileEntry.Create(_snapshot[0], _fileRow);

        Assert.AreEqual("report.pdf", entry.Name);
        Assert.AreEqual(4096L, entry.Size);
        Assert.IsTrue(entry.IsSizeKnown);
        Assert.AreEqual(FileMoment, entry.LastWriteTime);
        Assert.AreEqual(FileAttributes.Archive, entry.Attributes);
        Assert.IsFalse(entry.IsDirectory);
        Assert.IsFalse(entry.IsDeleted);
        Assert.IsTrue(entry.IsValid);
    }

    [TestMethod]
    public void DirectoryEntry_ReadsAsDirectoryWithZeroSize()
    {
        var entry = FileEntry.Create(_snapshot[0], _directoryRow);
        Assert.AreEqual(entry.RecordKey.Root, entry.Root);
        Assert.IsTrue(entry.IsDirectory);
        Assert.AreEqual(0L, entry.Size);
        Assert.AreEqual("Documents", entry.Name);
    }

    [TestMethod]
    public void TombstonedEntry_ReadsAsDeletedAndKeepsItsName()
    {
        var entry = FileEntry.Create(_snapshot[0], _deletedRow);
        Assert.AreEqual(entry.RecordKey.Root, entry.Root);
        Assert.IsTrue(entry.IsDeleted);
        Assert.AreEqual("gone.tmp", entry.Name);
    }

    [TestMethod]
    public void Id_CarriesDriveLetterRowNumberAndProducerKind()
    {
        var entry = FileEntry.Create(_snapshot[0], _fileRow);
        var id = entry.RecordKey;

        Assert.AreEqual(new VolumeKey('T'), entry.Root);
        Assert.AreEqual(id.Root, entry.Root);
        Assert.AreEqual(new VolumeKey('T'), id.Root);
        Assert.AreEqual(_fileRow, id.RecordNumber);
        Assert.AreEqual(ProducerKind.Walk, id.ProducerKind);
        Assert.AreEqual((ushort)0, id.SequenceNumber);
    }

    [TestMethod]
    public async Task SizeUnknownRow_ReportsSizeNotKnown()
    {
        using var builder = new SyntheticBlockBuilder('V');
        var root = builder.AddRoot();
        var row = builder.AddRow("huge.bin", root, RowFlags.InUse | RowFlags.SizeUnknown, 0, FileMoment, sequenceNumber: 0);
        builder.Complete(ScanMoment);

        var block = builder.OpenForReading(out _)!;
        RootBlock[] snapshot = [new RootBlock(new VolumeKey('V'), block)];
        try
        {
            var entry = FileEntry.Create(snapshot[0], row);
            Assert.AreEqual(new VolumeKey('V'), entry.Root);
            Assert.AreEqual(entry.RecordKey.Root, entry.Root);
            Assert.IsFalse(entry.IsSizeKnown);
            Assert.AreEqual(0L, entry.Size);
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public void DefaultEntry_IsNotValidAndDoesNotThrowOnIsValid()
    {
        var entry = default(FileEntry);
        Assert.IsFalse(entry.IsValid);
        Assert.IsFalse(entry.IsDisposed);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = entry.RecordKey);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = entry.Root);
        var failure = Assert.ThrowsExactly<InvalidOperationException>(() => entry.OpenStream(FileAccess.Read));
        Assert.Contains(entry.ToString(), failure.Message);
    }

    [TestMethod]
    public void Equality_ComparesSnapshotRootAndRow()
    {
        var first = FileEntry.Create(_snapshot[0], _fileRow);
        var second = FileEntry.Create(_snapshot[0], _fileRow);
        var other = FileEntry.Create(_snapshot[0], _directoryRow);

        Assert.AreEqual(first, second);
        Assert.AreNotEqual(first, other);
    }

    [TestMethod]
    public async Task Open_MftProducerNoRootDirectoryConfigured_ThrowsInvalidOperation()
    {
        using var builder = new SyntheticBlockBuilder('M');
        var root = builder.AddRoot();
        var fileRow = builder.AddRow("record.dat", root, RowFlags.InUse, 128, FileMoment, sequenceNumber: 0);
        builder.Complete(ScanMoment);
        builder.MutateHeader((ref header) => header.ProducerKind = ProducerKind.Mft);

        var block = builder.OpenForReading(out _)!;
        var rootBlock = new RootBlock(new VolumeKey(builder.Drive), block);
        RootBlock[] snapshot = [rootBlock];
        try
        {
            var entry = FileEntry.Create(snapshot[0], fileRow);
            var failure = Assert.ThrowsExactly<InvalidOperationException>(() => entry.OpenStream(FileAccess.Read));
            Assert.Contains(entry.ToString(), failure.Message);
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public void Open_NoRootDirectoryConfigured_ThrowsInvalidOperation()
    {
        // Initialize's RootBlock is built without a rootDirectoryPath, matching the case
        // documented on RootBlock.RootDirectoryPath: a synthetic block that never calls Open.
        var entry = FileEntry.Create(_snapshot[0], _fileRow);
        Assert.ThrowsExactly<InvalidOperationException>(() => entry.OpenStream(FileAccess.Read));
    }

    [TestMethod]
    public void DefaultEntry_IsEqualToItselfAndHashesStably()
    {
        var first = default(FileEntry);
        var second = default(FileEntry);

        Assert.IsFalse(first.IsValid);
        Assert.IsTrue(first.Equals(second));
        Assert.AreEqual(first.GetHashCode(), second.GetHashCode());
    }
}
