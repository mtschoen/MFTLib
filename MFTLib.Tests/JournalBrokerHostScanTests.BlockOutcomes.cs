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
    sealed class RecordingLinkFrames : IBlockScanFrameSink
    {
        internal uint PlannedCapacity { get; private set; }

        internal List<LinkBatchFrame> Batches { get; } = [];

        public void Capacity(uint capacity) => PlannedCapacity = capacity;

        public void Batch(MftScannedLink[] links, string[] names) => Batches.Add(new LinkBatchFrame(links, names));
    }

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
            var frames = new RecordingLinkFrames();
            var written = new RealBlockSectionWriter().Write(new BlockSectionTarget(sectionName, DeleteOnClose: false), cursor, source,
                new MftScanOptions(), new BlockWriteReporting(null, null) { LinkFrames = frames }, CancellationToken.None);

            Assert.AreEqual(101L, written.RowCount);
            Assert.AreEqual(18L, written.NamePoolUsedBytes);
            Assert.AreEqual(0L, written.SkippedRecordCount);
            Assert.IsFalse(block.Header.IsComplete, "the host leaves a flushed block for the client to mark");
            block.ExtendLinkCapacity(frames.PlannedCapacity);
            var clientWriter = new BlockWriter(block);
            using (var access = block.TakeAccess())
            {
                foreach (var batch in frames.Batches)
                {
                    for (var index = 0; index < batch.Links.Length; index++)
                    {
                        Assert.AreEqual(WriteRefusal.None, MftBlockLinkSink.Instance.TryAddLink(clientWriter, access,
                            in batch.Links[index], batch.Names[index]));
                    }
                }
            }

            clientWriter.Complete(DateTime.UnixEpoch, null, cancellationToken: TestContext.CancellationToken);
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
    public void RealBlockSectionWriter_LinkBatchesStayBelowTheirBoundAndFinalizeOnTheClient()
    {
        using var blockDirectory = new TempDirectory("mftlib-broker-link-batches");
        var sectionName = NamedBlockSection.BuildSectionName('C');
        var (block, lifetime) = NamedBlockSection.Create(
            TestBlocks.Options(Path.Combine(blockDirectory.Path, "block.bin"), ProducerKind.Mft, 128, 4 << 20,
                nameEntryCapacity: 60000, volumeSerial: 123, rootRow: 5, deleteOnClose: true), sectionName);
        using (block)
        using (lifetime)
        {
            using var source = new LinkSource(Enumerable.Range(0, 50000)
                .Select(index => LinkSlice(8, 1, $"alias-{index}")).ToArray());
            var frames = new RecordingLinkFrames();
            new RealBlockSectionWriter().Write(new BlockSectionTarget(sectionName, DeleteOnClose: false),
                new UsnJournalCursor(7, 100), source, new MftScanOptions(),
                new BlockWriteReporting(null, null) { LinkFrames = frames }, TestContext.CancellationToken);

            Assert.IsGreaterThan(1, frames.Batches.Count);
            Assert.IsTrue(frames.Batches.All(batch => 4 + batch.Links.Zip(batch.Names)
                .Sum(pair => 14 + (pair.Second.Length * 2)) <= (1 << 20) + 4));
            block.ExtendLinkCapacity(frames.PlannedCapacity);
            var writer = new BlockWriter(block);
            using (var access = block.TakeAccess())
            {
                foreach (var batch in frames.Batches)
                {
                    for (var index = 0; index < batch.Links.Length; index++)
                    {
                        Assert.AreEqual(WriteRefusal.None, MftBlockLinkSink.Instance.TryAddLink(writer, access,
                            in batch.Links[index], batch.Names[index]));
                    }
                }
            }

            writer.Complete(DateTime.UnixEpoch, null, cancellationToken: TestContext.CancellationToken);
            Assert.AreEqual(50000u, block.LinkRowCount);
            Assert.IsNull(PostingIntegrity.Check(block));
        }
    }

    [TestMethod]
    public void BrokerBlock_ExactlyFullLinkFrame_FlushesBeforeTheNextLink()
    {
        const int linkEntryBytes = 14;
        const int maximumFrameBytes = 1 << 20;
        const int longNameUnits = 255;
        const int longEntryBytes = linkEntryBytes + sizeof(char) * longNameUnits;
        var longNameCount = (maximumFrameBytes - sizeof(int)) / longEntryBytes;
        var remainingBytes = maximumFrameBytes - sizeof(int) - longNameCount * longEntryBytes;
        var finalName = new string('b', (remainingBytes - linkEntryBytes) / sizeof(char));
        var names = Enumerable.Range(0, longNameCount)
            .Select(index => index.ToString("D8", System.Globalization.CultureInfo.InvariantCulture).PadRight(longNameUnits, 'a'));
        using var block = TestBlocks.Create(producer: ProducerKind.Mft, rootRow: 5);
        using var source = new LinkSource([.. names.Append(finalName).Append("last").Select(name => LinkSlice(8, 1, name))]);
        var frames = new RecordingLinkFrames();

        var result = MftBlockScan.WriteToBrokerBlock(block, ScanArmedCursor, source, new MftScanOptions(),
            new BlockWriteReporting(null, null) { LinkFrames = frames }, TestContext.CancellationToken);

        Assert.AreEqual(0L, result.SkippedRecordCount);
        Assert.HasCount(2, frames.Batches);
        Assert.HasCount(longNameCount + 1, frames.Batches[0].Names);
        Assert.AreEqual(finalName, frames.Batches[0].Names[^1]);
        Assert.AreEqual(maximumFrameBytes, sizeof(int) + frames.Batches[0].Names.Sum(name => linkEntryBytes + name.Length * sizeof(char)));
        Assert.AreSequenceEqual(["last"], frames.Batches[1].Names);
    }

    sealed class LinkSource(params MftParsedSlice[] links) : IVolumeScan
    {
        public MftRowValidation Validation => MftRowValidation.None;

        public IEnumerable<MftParsedSlice> Slices() =>
        [
            MftParsedSlice.Pack([
                new MftRecord(5, 5, new MftRecordFields(3, 0, 0, 0, 1, 5), "."),
                new MftRecord(8, 5, new MftRecordFields(1, 0, 0, 0, 1, 5), "file")
            ]),
            .. links
        ];

        public MftSliceCompletion Finish() => new(0, []);

        internal Action? OnQueryLinks { get; set; }

        public FileLayoutResult QueryLinks(ulong reference, CancellationToken token)
        {
            OnQueryLinks?.Invoke();
            return new FileLayoutResult(new FileLinksAnswer(
                [new FileLinkName(5, "file"), new FileLinkName(5, "alias")], 1010));
        }

        public void Dispose()
        {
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
            await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: new RealBlockSectionWriter());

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
