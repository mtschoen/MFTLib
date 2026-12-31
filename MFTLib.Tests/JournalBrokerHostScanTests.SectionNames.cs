using System.Runtime.InteropServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class JournalBrokerHostScanTests
{
    [TestMethod]
    [DataRow("")]
    [DataRow("other-block-C-0123456789abcdef0123456789abcdef")]
    [DataRow("MFTLIB-BLOCK-C-0123456789abcdef0123456789abcdef")]
    [DataRow("mftlib-block-D-0123456789abcdef0123456789abcdef")]
    [DataRow("mftlib-block-c-0123456789abcdef0123456789abcdef")]
    [DataRow(@"mftlib-block-C-0123456789abcdef\123456789abcdef")]
    [DataRow(@"Global\mftlib-block-C-0123456789abcdef0123456789abcdef")]
    [DataRow(@"Local\mftlib-block-C-0123456789abcdef0123456789abcdef")]
    [DataRow("mftlib-block-C_0123456789abcdef0123456789abcdef")]
    [DataRow("mftlib-block-C0123456789abcdef0123456789abcdef0")]
    [DataRow("mftlib-block-C-0123456789abcdef0123456789abcde")]
    [DataRow("mftlib-block-C-0123456789abcdef0123456789abcdef0")]
    [DataRow("mftlib-block-C-0123456789abcdef0123456789abcdeg")]
    public async Task ScanChannel_InvalidSectionName_WritesErrorWithoutTouchingVolumeOrSectionWriter(
        string invalidSectionName)
    {
        var cursorQueries = 0;
        var scanCalls = 0;
        using var writer = new RecordingBlockSectionWriter(new FakeTimeProvider());
        var volumeInfo = new NtfsVolumeInformation(1024 * 1000, 1024);
        var host = BrokerHostFactory.Create(new()
        {
            QueryCursor = _ =>
            {
                Interlocked.Increment(ref cursorQueries);
                return ArmedCursor;
            },
            ScanVolume = (_, _, _, _, _, _) =>
            {
                Interlocked.Increment(ref scanCalls);
                return [[BrokerHostFactory.Record(5, ".", 3)]];
            },
            QueryVolumeInformation = _ => volumeInfo,
            ProcessorCount = null
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: writer);

        var pipe = await harness.OpenScanChannelAsync('C', invalidSectionName);
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);
        await harness.SendControlAsync(new QueryVolumeFrame(51, 'C'));
        var controlReply = await harness.ReadControlAsync<VolumeInfoFrame>();

        Assert.HasCount(1, frames);
        var error = (ErrorFrame)frames[0];
        Assert.AreEqual(0u, error.RequestId);
        Assert.Contains("invalid section name", error.Message);
        Assert.IsNull(writer.LastSectionName);
        Assert.AreEqual(0, cursorQueries);
        Assert.AreEqual(0, scanCalls);
        Assert.AreEqual(51u, controlReply.RequestId);
    }

    [TestMethod]
    [DataRow("mftlib-block-C-0123456789abcdef0123456789abcdef")]
    [DataRow("mftlib-block-C-ABCDEF0123456789ABCDEF0123456789")]
    [DataRow("mftlib-block-C-0123456789abcdefABCDEF0123456789")]
    public async Task ScanChannel_ValidHexSectionNames_AreAccepted(string validSectionName)
    {
        using var blockWriter = new RecordingBlockSectionWriter(new FakeTimeProvider());
        var host = BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            ScanVolume = (_, _, _, _, _, _) => [[BrokerHostFactory.Record(5, ".", 3)]],
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation,
            ProcessorCount = null
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: blockWriter);

        var pipe = await harness.OpenScanChannelAsync('C', validSectionName);
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.AreEqual(BrokerFrameKind.ScanCompleted, frames[^1].Kind);
        Assert.AreEqual(validSectionName, blockWriter.LastSectionName);
    }

    [TestMethod]
    public async Task ScanChannel_ForwardsSharedScanArgumentsAndProducesExpectedRows()
    {
        MftRecord[][] batches =
        [
            [BrokerHostFactory.Record(5, ".", 3), BrokerHostFactory.Record(10, "folder", 3),
                new MftRecord(20, 10, new MftRecordFields(1, modifiedFileTime: RowWriting.KnownFileTime), "file.txt"), BrokerHostFactory.Record(21, "")],
            [BrokerHostFactory.Record(30, "other.txt"), new MftRecord(1UL << 33, 5, new MftRecordFields(1), "huge")]
        ];
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 9, 3, 0, 0, 0, TimeSpan.Zero));
        using var hostWriter = new RecordingBlockSectionWriter(timeProvider);
        var hostFrames = await ScanAsync(BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            ScanVolume = (_, _, _, _, _, _) => batches,
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation,
            ProcessorCount = null
        }), hostWriter);
        var skippedByHost = hostFrames.OfType<ScanReadyFrame>().Single().SkippedRecordCount;

        using var blockDirectory = new TempDirectory("mftlib-broker-block");
        using var directBlock = TestBlocks.Create(Path.Combine(blockDirectory.Path, "block.bin"),
            ProducerKind.Mft, 256, 4096, volumeSerial: 123, rootRow: 5, deleteOnClose: true,
            linkCapacity: LinkLayout.ComputeLinkCapacity(256));
        using var directSource = RowWriting.Source(batches);
        var result = MftBlockScan.WriteToBlock(directBlock, new BlockStamp(ArmedCursor, timeProvider), directSource,
            new MftScanOptions(), default, CancellationToken.None);

        Assert.AreEqual(skippedByHost, result.SkippedRecordCount);
        Assert.AreEqual(2L, result.SkippedRecordCount);
        Assert.AreSequenceEqual(BlockBytes(hostWriter.Block), BlockBytes(directBlock));
        await AssertExpectedRowsAsync(hostWriter.Block);
        await AssertExpectedRowsAsync(directBlock);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Scan_PassesTheRequestsDeleteOnCloseModeToTheBlockWriter(bool deleteOnClose)
    {
        var host = BrokerHostFactory.Create(new()
        {
            ScanVolume = (_, _, _, _, _, _) => [],
            ReadJournal = (_, since, _) => ([], since),
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation
        });
        var blockWriter = new ModeRecordingBlockSectionWriter();
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: blockWriter);
        var pipe = await harness.OpenChannelAsync('C');

        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new ArmAndScanFrame(NamedBlockSection.BuildSectionName('C'), IncludeFreed: false, deleteOnClose, ExpectedVolumeSerial: 0));
        await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.AreEqual(deleteOnClose, blockWriter.DeleteOnClose);
    }

    sealed class ModeRecordingBlockSectionWriter : IBlockSectionWriter
    {
        readonly CountingBlockSectionWriter _inner = new();

        public bool? DeleteOnClose { get; private set; }

        public BlockWriteResult Write(BlockSectionTarget target, UsnJournalCursor cursor, IMftSliceSource source,
            MftScanOptions scanOptions, BlockWriteReporting reporting, CancellationToken cancellationToken)
        {
            DeleteOnClose = target.DeleteOnClose;
            return _inner.Write(target, cursor, source, scanOptions, reporting, cancellationToken);
        }
    }

    static async Task AssertExpectedRowsAsync(BlockFile block)
    {
        Assert.AreEqual(4u, block.Header.LiveRowCount);
        Assert.AreEqual(31u, block.Header.RowCount);
        Assert.AreEqual(RowFlags.None, block.Rows[21].Flags);
        var rootPath = Path.Combine(Path.GetDirectoryName(block.Path)!, "scan-oracle");
        var rootBlock = new RootBlock(new VolumeKey('C'), block, rootPath);
        try
        {
            (string RelativePath, uint Row, string Name, uint Parent, RowFlags Flags)[] expected =
            [
                ("", 5, ".", 5, RowFlags.InUse | RowFlags.Directory),
                ("folder", 10, "folder", 5, RowFlags.InUse | RowFlags.Directory),
                ("folder/file.txt", 20, "file.txt", 10, RowFlags.InUse),
                ("other.txt", 30, "other.txt", 5, RowFlags.InUse)
            ];
            foreach (var row in expected)
            {
                var entry = LookupEngine.Find(PinnedRootBlock.Current(rootBlock), Path.Combine(rootPath, row.RelativePath));
                Assert.IsNotNull(entry, $"Expected lookup for {row.RelativePath}");
                Assert.AreEqual(row.Row, entry.Value.RowIndex);
                Assert.AreEqual(row.Name, entry.Value.Name);
                Assert.AreEqual(row.Parent, rootBlock.Block.Rows[(int)row.Row].ParentRow);
                Assert.AreEqual(row.Flags, rootBlock.Block.Rows[(int)row.Row].Flags);
            }

            Assert.IsNull(LookupEngine.Find(PinnedRootBlock.Current(rootBlock), Path.Combine(rootPath, "huge")));
        }
        finally
        {
            await rootBlock.ReleaseNowAsync();
        }
    }

    static byte[] BlockBytes(BlockFile block)
    {
        var header = block.Header;
        return
        [
            .. MemoryMarshal.AsBytes(new ReadOnlySpan<BlockHeader>(in header)),
            .. MemoryMarshal.AsBytes(block.Rows),
            .. MemoryMarshal.AsBytes(block.SequenceNumbers),
            .. MemoryMarshal.AsBytes(block.NameEntries),
            .. MemoryMarshal.AsBytes(block.Buckets),
            .. block.GetNamePoolBytes(0, checked((int)block.NamePoolCapacity))
        ];
    }
}
