using System.Buffers;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class JournalBrokerHostScanTests
{
    [TestMethod]
    public async Task MftRecordBatchSource_StreamsBatchesToBlockSectionWriter()
    {
        using var blockWriter = new RecordingBlockSectionWriter(new FakeTimeProvider());
        var host = BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => new UsnJournalCursor(7UL, 0L),
            ScanVolume = (_, _, _, _, _, _) =>
            [
                [new MftRecord(1, 0, new MftRecordFields(1, FileAttributes.Archive, 100), "batch1.txt")],
                [new MftRecord(2, 0, new MftRecordFields(1, FileAttributes.Archive, 200), "batch2.txt")]
            ],
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: blockWriter);

        var frames = await ScanFramesAsync(harness);

        Assert.AreEqual(BrokerFrameKind.Cursor, frames[0].Kind);
        Assert.Contains(f => f.Kind == BrokerFrameKind.ScanProgress, frames);
        Assert.ContainsSingle(f => f.Kind == BrokerFrameKind.ScanReady, frames);
        Assert.AreEqual(3u, blockWriter.Block.Header.RowCount);
        Assert.AreEqual("batch1.txt", NamePool.ReadRowName(blockWriter.Block, 1).ToString());
        Assert.AreEqual("batch2.txt", NamePool.ReadRowName(blockWriter.Block, 2).ToString());
        Assert.AreEqual(2, InUseRowCount(blockWriter));
    }

    [TestMethod]
    public async Task ArmAndScan_InvalidFreedFlag_WritesMalformedErrorAndSessionContinues()
    {
        var host = BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ScanArmedCursor,
            ScanVolume = (_, _, _, _, _, _) => [[ScanRecord(5, ".", 3)]],
            QueryVolumeInformation = _ => ControlVolume
        });
        using var blockWriter = new RecordingBlockSectionWriter(new FakeTimeProvider());
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: blockWriter);
        var pipe = await harness.OpenChannelAsync('C');

        await HostChannelHarness.WriteRawAsync(cancellationToken: TestContext.CancellationToken, stream: pipe,
            write: writer =>
            {
                var buffer = new ArrayBufferWriter<byte>();
                BrokerProtocol.Write(buffer, new ArmAndScanFrame("section", IncludeFreed: false, DeleteOnClose: false, ExpectedVolumeSerial: 0));
                var bytes = buffer.WrittenSpan.ToArray();
                bytes[23] = 99;
                var destination = writer.GetSpan(bytes.Length);
                bytes.CopyTo(destination);
                writer.Advance(bytes.Length);
            });
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.HasCount(1, frames);
        var error = (ErrorFrame)frames[0];
        Assert.Contains("malformed", error.Message);
        Assert.Contains("99", error.Message);
        Assert.IsNull(blockWriter.LastSectionName, "No scan runs for a request the host could not decode.");
        await JournalBrokerHostTests.AssertControlStillAnswersAsync(harness);
    }

    [TestMethod]
    public async Task VolumeFailure_EmitsErrorFrameAndSessionContinues()
    {
        var host = BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => throw new InvalidOperationException("journal wrapped"),
            ScanVolume = (_, _, _, _, _, _) => [[ScanRecord(5, ".", 3)]],
            QueryVolumeInformation = _ => ControlVolume
        });
        using var blockWriter = new RecordingBlockSectionWriter(new FakeTimeProvider());
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: blockWriter);

        var frames = await ScanFramesAsync(harness, 'D');

        Assert.HasCount(1, frames);
        var error = (ErrorFrame)frames[0];
        Assert.AreEqual(0u, error.RequestId);
        Assert.AreEqual("journal wrapped", error.Message);
        await JournalBrokerHostTests.AssertControlStillAnswersAsync(harness);
    }

    [TestMethod]
    public async Task ScanChannel_WritesEveryRecord()
    {
        using var blockWriter = new RecordingBlockSectionWriter(new FakeTimeProvider());
        var host = BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            ScanVolume = (_, _, _, _, _, _) => [[BrokerHostFactory.Record(5, ".", 3)], [BrokerHostFactory.Record(20, "file.txt")]],
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation,
            ProcessorCount = null
        });

        var frames = await ScanAsync(host, blockSectionWriter: blockWriter);

        Assert.DoesNotContain(frame => frame.Kind == BrokerFrameKind.Error, frames);
        Assert.AreEqual(BrokerFrameKind.ScanCompleted, frames[^1].Kind);
        Assert.StartsWith("mftlib-block-C-", blockWriter.LastSectionName);
        Assert.AreEqual(RowFlags.InUse | RowFlags.Directory, blockWriter.Block.Rows[5].Flags);
        Assert.AreEqual(RowFlags.InUse, blockWriter.Block.Rows[20].Flags);
    }

    [TestMethod]
    public async Task ScanChannel_RecordsTheSourceOmitted_AreAddedToTheSkippedRecordCount()
    {
        using var blockWriter = new RecordingBlockSectionWriter(new FakeTimeProvider());
        var host = BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            ScanVolume = (_, _, _, _, recordsOmitted, _) =>
            {
                recordsOmitted(3);
                return [[BrokerHostFactory.Record(5, ".", 3)], [BrokerHostFactory.Record(20, "file.txt"), BrokerHostFactory.Record(uint.MaxValue + 1UL, "wide")]];
            },
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation,
            ProcessorCount = null
        });

        var frames = await ScanAsync(host, blockSectionWriter: blockWriter);

        Assert.AreEqual(4L, frames.OfType<ScanReadyFrame>().Single().SkippedRecordCount,
            "three left out by the source and one the writer could not place");
    }

    [TestMethod]
    public async Task ScanChannel_WithoutSectionWriterReportsNamedError()
    {
        var host = BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            ScanVolume = (_, _, _, _, _, _) => [[BrokerHostFactory.Record(5, ".", 3)]],
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation,
            ProcessorCount = null
        });

        var frames = await ScanAsync(host, null);

        Assert.Contains("blockSectionWriter",
            frames.OfType<ErrorFrame>().Single().Message);
        Assert.DoesNotContain(frame => frame.Kind == BrokerFrameKind.ScanReady, frames);
    }

    static int InUseRowCount(RecordingBlockSectionWriter writer) =>
        writer.Block.Rows.ToArray().Count(row => (row.Flags & RowFlags.InUse) != 0);
}
