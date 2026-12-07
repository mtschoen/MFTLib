using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     The fixture holds freed records of every trust outcome. A native scan of it that includes freed rows,
///     written through the managed trust rule, attaches exactly the freed records whose parent chain verifies
///     and detaches the rest.
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("DumpFile")]
public sealed class FreedRowsFixtureParityTests : IDisposable
{
    static readonly ulong[] TrustedFreedRecords = [12, 13, 14, 15];
    static readonly ulong[] UntrustedFreedRecords = [16, 17, 21, 22];

    TempFile _fixtureFile = null!;
    string _fixturePath = null!;
    string _imagePath = null!;

    [TestInitialize]
    public void Initialize()
    {
        _fixtureFile = new TempFile("mftlib-freed-parity", create: false);
        _fixturePath = _fixtureFile.Path;
        _imagePath = Path.ChangeExtension(_fixturePath, ".img");
        MftFixture.Generate(_fixturePath);
    }

    [TestCleanup]
    public void Cleanup()
    {
        NativeTestHooks.NativeResetTestState();
        _fixtureFile.Dispose();
    }

    public void Dispose() => Cleanup();

    [TestMethod]
    public void ManagedTrustRule_SplitsTheFixturesFreedRecordsByTheirParentChain()
    {
        using var scanned = FixtureVolume.Parse(_imagePath, File.ReadAllBytes(_fixturePath), true);
        var freedRecords = scanned.ToRecords().Where(record => !record.InUse).Select(record => record.RecordNumber).ToArray();
        using var block = TestBlocks.Create(Path.Combine(Path.GetDirectoryName(_fixturePath)!, "parity.bin"),
            ProducerKind.Mft, 32, 4096, volumeSerial: 1, rootRow: 5, deleteOnClose: true);
        RowWriting.WriteBatches(new BlockWriter(block), [scanned.ToRecords()],
            new MftScanOptions { IncludeFreed = true }, CancellationToken.None);

        Assert.AreSequenceEqual([.. TrustedFreedRecords, .. UntrustedFreedRecords], freedRecords, SequenceOrder.InAnyOrder);
        foreach (var recordNumber in freedRecords)
        {
            Assert.IsTrue(block.Rows[(int)recordNumber].IsDeleted, $"record {recordNumber} is a deleted row");
            Assert.AreEqual(TrustedFreedRecords.Contains(recordNumber),
                block.Rows[(int)recordNumber].ParentRow != BlockLayout.DetachedParentRow,
                $"record {recordNumber}: the managed rule attaches it exactly when its parent chain verifies");
        }
    }

    [TestMethod]
    public void NativeScan_ReportsEveryRecordsReferencedParentSequence()
    {
        using var result = FixtureVolume.Parse(_imagePath, File.ReadAllBytes(_fixturePath), true);
        var sequences = result.ToRecords().ToDictionary(record => record.RecordNumber, record => record.ParentSequenceNumber);

        Assert.AreEqual((ushort)6, sequences[8], "sub references its parent, the root, at sequence 6");
        Assert.AreEqual((ushort)0, sequences[6], "live records without a stated parent sequence report zero");
        Assert.AreEqual((ushort)6, sequences[12]);
        Assert.AreEqual((ushort)13, sequences[13]);
        Assert.AreEqual((ushort)9, sequences[15]);
        Assert.AreEqual((ushort)12, sequences[17]);
    }
}
