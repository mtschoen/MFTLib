using System.Runtime.Versioning;
using System.Threading.Channels;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class JournalBrokerHostScanTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void RealBlockSectionWriter_WritesBlock_ClientCanReadItBack()
    {
        using var blockDirectory = new TempDirectory("mftlib-broker-block");
        var sectionName = NamedBlockSection.BuildSectionName('C');
        var (block, lifetime) = NamedBlockSection.Create(
            TestBlocks.Options(Path.Combine(blockDirectory.Path, "block.bin"), ProducerKind.Mft, 128, 1024,
                volumeSerial: 123, rootRow: 5, deleteOnClose: true),
            sectionName);
        using (block)
        using (lifetime)
        {
            var cursor = new UsnJournalCursor(7, 100);
            using var source = RowWriting.Source(
                [[new MftRecord(5, 5, new MftRecordFields(3), "."),
                    new MftRecord(100, 5, new MftRecordFields(1, FileAttributes.Normal, 2048), "nöte.txt")]]);
            var written = new RealBlockSectionWriter(new FakeTimeProvider()).Write(new BlockSectionTarget(sectionName, DeleteOnClose: false), cursor, source,
                new MftScanOptions(), default, CancellationToken.None);

            Assert.AreEqual(101L, written.RowCount);
            Assert.AreEqual(18L, written.NamePoolUsedBytes);
            Assert.AreEqual(0L, written.SkippedRecordCount);
            Assert.IsFalse(block.Header.IsComplete, "the host leaves a flushed block for the client to mark");
            block.CommitAndMarkComplete();
            Assert.AreEqual(cursor.JournalIdentifier, block.Header.UsnJournalIdentifier);
            Assert.AreEqual(cursor.NextUsn, block.Header.UsnNextUsn);
            var published = block.Header;
            Assert.IsNull(BlockHeader.ValidateSection(in published, block.Length));
            Assert.IsTrue(block.TryAdoptPublishedCursors(published));
            Assert.AreEqual("nöte.txt", NamePool.ReadRowName(block, 100).ToString());
            Assert.AreEqual(2048L, block.Rows[100].Size);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task ArmAndScan_SectionHeaderRewrittenBeforeOpen_FailsTheScanWithTheRejection()
    {
        using var blockDirectory = new TempDirectory("mftlib-broker-block");
        var sectionName = NamedBlockSection.BuildSectionName('C');
        var (block, lifetime) = NamedBlockSection.Create(
            TestBlocks.Options(Path.Combine(blockDirectory.Path, "block.bin"), ProducerKind.Mft, 128, 1024,
                volumeSerial: 123, rootRow: 5, deleteOnClose: true),
            sectionName);
        using (block)
        using (lifetime)
        {
            block.Header.NamePoolCapacity += BlockLayout.PageSize;
            var host = BrokerHostFactory.Create(new()
            {
                QueryCursor = _ => ScanArmedCursor,
                ScanVolume = (_, _, _, _, _, _) => [[ScanRecord(100, "a.txt")]],
                QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation
            });
            await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: new RealBlockSectionWriter(new FakeTimeProvider()));

            var frames = await ScanFramesAsync(harness, 'C', sectionName);

            var error = (ErrorFrame)frames[^1];
            Assert.Contains(nameof(BlockValidationResult.InconsistentRegions), error.Message);
            Assert.AreEqual(0u, block.Header.RowCount, "a refused section receives no rows");
        }
    }

    [TestMethod]
    public async Task ScanChannel_BlockSourceFailureLeavesIncompleteBlockAndEmitsNoScanReady()
    {
        using var blockWriter = new RecordingBlockSectionWriter(new FakeTimeProvider());

        static IEnumerable<IReadOnlyList<MftRecord>> Batches()
        {
            yield return [BrokerHostFactory.Record(5, ".", 3)];
            throw new IOException("record batch failed");
        }

        var frames = await ScanAsync(BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            ScanVolume = (_, _, _, _, _, _) => Batches(),
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation,
            ProcessorCount = null
        }), blockSectionWriter: blockWriter);

        Assert.AreEqual(6u, blockWriter.Block.Header.RowCount);
        Assert.IsFalse(blockWriter.Block.Header.IsComplete);
        Assert.AreEqual(0UL, blockWriter.Block.Header.UsnJournalIdentifier);
        Assert.AreEqual("record batch failed", frames.OfType<ErrorFrame>().Single().Message);
        Assert.DoesNotContain(frame => frame.Kind == BrokerFrameKind.ScanReady, frames);
    }

    [TestMethod]
    public async Task ScanChannel_BlockProgressReportsScanningThenIndexing()
    {
        using var blockWriter = new RecordingBlockSectionWriter(new FakeTimeProvider());
        var parsingReported = new TestGate();
        var host = BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            ScanVolume = (_, _, reporting, _, _, _) =>
            {
                reporting.Progress!.Report(BlockWriteProgress.Scanning(500, 1000));
                parsingReported.MarkEntered();
                parsingReported.WaitForRelease(TestContext.CancellationToken);
                return [[BrokerHostFactory.Record(5, ".", 3)], [BrokerHostFactory.Record(20, "file.txt")]];
            },
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation,
            ProcessorCount = null
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: blockWriter);
        var pipe = await harness.OpenScanChannelAsync('C');

        await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe); // Cursor
        var firstProgress = await HostChannelHarness.ReadFrameAsync<ScanProgressFrame>(pipe, TestContext.CancellationToken);
        Assert.AreEqual(BlockScanPhase.Scanning, firstProgress.Progress.Phase);
        Assert.AreEqual(500L, firstProgress.Progress.RecordsProcessed);
        Assert.AreEqual(1000L, firstProgress.Progress.TotalRecords);
        parsingReported.Release();
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        var remaining = frames.OfType<ScanProgressFrame>()
            .Select(frame => frame.Progress).ToArray();
        Assert.AreSequenceEqual([BlockWriteProgress.Indexing], remaining);
    }

    [TestMethod]
    public async Task ScanChannel_HeldScanningSampleIsFlushedBeforeThePhaseChangeFrame()
    {
        var timeProvider = new FakeTimeProvider();
        await using var pipes = new InMemoryPipePair();
        using var owner = new CancellationTokenSource();
        var pipeWriter = new HostPipeWriter(pipes.Host, "progress-test", timeProvider, heartbeatsWhenIdle: false, owner);
        var progress = Channel.CreateUnbounded<BlockWriteProgress>();
        var pump = BrokerTestHarness.RunProgressPumpAsync(pipeWriter, progress.Reader, timeProvider, CancellationToken.None);

        progress.Writer.TryWrite(BlockWriteProgress.Scanning(500, 1000));
        var firstSample = await HostChannelHarness.ReadFrameAsync<ScanProgressFrame>(pipes.Client, TestContext.CancellationToken);
        Assert.AreEqual(BlockWriteProgress.Scanning(500, 1000), firstSample.Progress);

        progress.Writer.TryWrite(BlockWriteProgress.Scanning(750, 1000));
        progress.Writer.TryWrite(BlockWriteProgress.Scanning(1000, 1000));
        progress.Writer.TryWrite(BlockWriteProgress.Indexing);
        progress.Writer.Complete();
        await pump.WaitAsync(TestContext.CancellationToken);
        await pipes.Host.DisposeAsync();
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipes.Client);

        var remaining = frames.OfType<ScanProgressFrame>()
            .Select(frame => frame.Progress).ToArray();
        Assert.AreSequenceEqual([BlockWriteProgress.Scanning(1000, 1000), BlockWriteProgress.Indexing], remaining);
    }

    [TestMethod]
    public async Task ScanChannel_CancelledBlockScanLeavesIncompleteBlockWithoutErrorOrScanReady()
    {
        using var blockWriter = new RecordingBlockSectionWriter(new FakeTimeProvider());
        var scanParked = new TestGate();

        // The second batch is yielded only once the session has ended, so the writer meets a
        // cancelled token before it can write it.
        IEnumerable<IReadOnlyList<MftRecord>> Batches(CancellationToken cancellationToken)
        {
            yield return [BrokerHostFactory.Record(5, ".", 3)];
            scanParked.MarkEntered();
            if (WaitHandle.WaitAny([cancellationToken.WaitHandle, TestContext.CancellationToken.WaitHandle]) != 0)
            {
                throw new TimeoutException("The scan was never cancelled.");
            }

            yield return [BrokerHostFactory.Record(20, "file.txt")];
        }

        var host = BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            ScanVolume = (_, _, _, _, _, cancellationToken) => Batches(cancellationToken),
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation,
            ProcessorCount = null
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: blockWriter);
        var pipe = await harness.OpenScanChannelAsync('C');
        await scanParked.Entered.WaitAsync(TestContext.CancellationToken);

        await harness.CloseControlAsync();
        await harness.Serve.WaitAsync(TestContext.CancellationToken);
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.AreEqual(6u, blockWriter.Block.Header.RowCount);
        Assert.IsFalse(blockWriter.Block.Header.IsComplete);
        Assert.DoesNotContain(frame => frame.Kind is BrokerFrameKind.ScanReady or BrokerFrameKind.Error, frames);
    }
}
