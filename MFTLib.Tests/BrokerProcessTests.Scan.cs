using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BrokerProcessTests
{
    [TestMethod]
    public async Task ScanVolume_ReturnsArmedCursorAndBlockAfterCatchUp()
    {
        var advanced = new UsnJournalCursor(7, 1500);
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ReadJournal = CatchUpSources.ToTip(advanced, JournalEntries.Create(20, 1200, "file.txt"))
        }));
        var target = TestBlockSections.Target() with { CacheTag = new CacheTag("TEST", 3) };

        var result = await broker.Process.ScanVolumeAsync(target with { Volume = 'c' }, new MftScanOptions(), null, CancellationToken.None)
            .WaitAsync(TestContext.CancellationToken);
        using var block = result.Block;

        var (_, sectionBlock, lifetime) = broker.Sections.Single();
        Assert.AreEqual(Armed, result.ArmedCursor);
        Assert.AreEqual(Armed.NextUsn, block.Header.UsnNextUsn);
        Assert.AreNotEqual(advanced.NextUsn, block.Header.UsnNextUsn);
        Assert.IsNull(result.CatchUpLoss);
        Assert.AreSame(sectionBlock, block);
        Assert.IsGreaterThan(0u, block.Header.RowCount);
        Assert.AreEqual(Armed.JournalIdentifier, block.Header.UsnJournalIdentifier);
        Assert.AreEqual(target.CacheTag, block.Header.CacheTag);
        Assert.AreEqual(target.BlockPath, block.Path);
        Assert.IsTrue(lifetime.IsDisposed, "The section name is unpublished once the block is written.");
    }

    [TestMethod]
    public async Task ScanVolume_TheTargetMinimumSizesTheSection()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create());
        var baselineResult = await broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
            null, CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        using var baseline = baselineResult.Block;
        var target = TestBlockSections.Target() with
        {
            MinimumCapacities = new BlockCapacities(0, 0, 2 * baseline.NamePoolCapacity, 0)
        };

        var grownResult = await broker.Process.ScanVolumeAsync(target, new MftScanOptions(),
            null, CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        using var grown = grownResult.Block;

        Assert.AreEqual(2 * baseline.NamePoolCapacity, grown.NamePoolCapacity);
        Assert.AreEqual(baseline.SlotCapacity, grown.SlotCapacity);
        Assert.AreEqual(baseline.NameEntryCapacity, grown.NameEntryCapacity);
    }

    [TestMethod]
    public async Task ScanVolume_ReportsProgress()
    {
        var reports = new List<BlockWriteProgress>();
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ScanVolume = (_, _, reporting, _, _, _) =>
            {
                reporting.Progress?.Report(BlockWriteProgress.Scanning(2, 2));
                return [[BrokerHostFactory.Record(5, ".", 3)], [BrokerHostFactory.Record(20, "file.txt")]];
            }
        }));
        var progressSink = new SynchronousProgress<BlockWriteProgress>(report =>
        {
            lock (reports)
            {
                reports.Add(report);
            }
        });

        var result = await broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(), progressSink, CancellationToken.None)
            .WaitAsync(TestContext.CancellationToken);
        result.Block.Dispose();

        Assert.IsNotEmpty(reports);
        Assert.AreEqual(BlockScanPhase.Indexing, reports[^1].Phase);
    }

    [TestMethod]
    public async Task ScanVolume_CatchUpLostBeforeScanReady_IsProtocolError()
    {
        var lost = await ScanScriptedAsync(
            pipe => HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ArmedCursor(Armed)),
            pipe => HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe,
                frame: BrokerFrame.CatchUpLost(TrimmedLoss())));

        Assert.AreEqual('C', lost.Volume);
        Assert.Contains("CatchUpLost", lost.Message);
    }

    [TestMethod]
    public async Task ScanVolume_ScanCompletedAfterCatchUpLost_IsProtocolError()
    {
        var lost = await ScanScriptedAsync(
            pipe => HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ArmedCursor(Armed)),
            pipe => HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ScanReady(0)),
            pipe => HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe,
                frame: BrokerFrame.CatchUpLost(TrimmedLoss())),
            pipe => HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ScanCompleted()));

        Assert.AreEqual('C', lost.Volume);
        Assert.Contains("ScanCompleted", lost.Message);
    }

    [TestMethod]
    public async Task ScanVolume_JournalBatchAsTerminalFrame_IsProtocolError()
    {
        var lost = await ScanScriptedAsync(
            pipe => HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ArmedCursor(Armed)),
            pipe => HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ScanReady(0)),
            pipe => HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe,
                frame: BrokerFrame.JournalBatch(Armed, [], [])));

        Assert.AreEqual('C', lost.Volume);
        Assert.Contains("JournalBatch", lost.Message);
        Assert.Contains("ScanCompleted or CatchUpLost", lost.Message);
    }

    // After its terminal frame the host only closes the channel. A frame the host starts and never
    // finishes is a lost channel, not the EOF that completes the scan.
    [TestMethod]
    public async Task ScanVolume_TruncatedFrameAfterTerminal_IsChannelLost()
    {
        var lost = await ScanScriptedAsync(
            pipe => HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ArmedCursor(Armed)),
            pipe => HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ScanReady(0)),
            pipe => HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ScanCompleted()),
            pipe => WriteRawAsync(pipe, [10, 0, 0, 0, (byte)BrokerFrameKind.Heartbeat]));

        Assert.AreEqual('C', lost.Volume);
        Assert.Contains("Truncated", lost.Message);
    }

    [TestMethod]
    public async Task ScanVolume_InvalidFrameLengthAfterTerminal_IsChannelLost()
    {
        var lost = await ScanScriptedAsync(
            pipe => HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ArmedCursor(Armed)),
            pipe => HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ScanReady(0)),
            pipe => HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ScanCompleted()),
            pipe => WriteRawAsync(pipe, BitConverter.GetBytes(0)));

        Assert.AreEqual('C', lost.Volume);
        Assert.Contains("too short", lost.Message);
    }

    [TestMethod]
    public async Task ScanVolume_Cancelled_ClosesChannelAndDisposesSection_SourceObservesCancellation()
    {
        var scanning = new TestGate();
        var sourceCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ScanVolume = (_, _, _, _, _, cancellationToken) => WaitForCancellation(scanning, sourceCancelled, cancellationToken, TestContext.CancellationToken)
        }));
        using var cancellation = new CancellationTokenSource();

        var scan = broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
            null, cancellation.Token);
        await scanning.Entered.WaitAsync(TestContext.CancellationToken);
        await cancellation.CancelAsync();

        await AssertCancelledAsync(scan);
        await sourceCancelled.Task.WaitAsync(TestContext.CancellationToken);
        AssertSectionReleased(broker.Sections.Single());
    }

    [TestMethod]
    public async Task ScanVolume_CancelOne_OtherVolumeCompletes()
    {
        var scanning = new TestGate();
        var sourceCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ScanVolume = (volume, _, _, _, _, cancellationToken) =>
                volume == 'C'
                    ? WaitForCancellation(scanning, sourceCancelled, cancellationToken, TestContext.CancellationToken)
                    : [[BrokerHostFactory.Record(5, ".", 3)], [BrokerHostFactory.Record(20, "file.txt")]]
        }));
        using var cancellation = new CancellationTokenSource();

        var cancelled = broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
            null, cancellation.Token);
        await scanning.Entered.WaitAsync(TestContext.CancellationToken);
        await cancellation.CancelAsync();
        await AssertCancelledAsync(cancelled);
        await sourceCancelled.Task.WaitAsync(TestContext.CancellationToken);
        var other = await broker.Process.ScanVolumeAsync(TestBlockSections.Target() with { Volume = 'D' }, new MftScanOptions(),
            null, CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        using var block = other.Block;

        Assert.IsGreaterThan(0u, block.Header.RowCount);
        Assert.IsFalse(broker.Process.Ended.IsCompleted);
    }

    [TestMethod]
    public async Task ScanVolume_TwoVolumesConcurrently_BothComplete()
    {
        var gates = new Dictionary<VolumeKey, TestGate> { ['C'] = new(), ['D'] = new() };
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ScanVolume = (volume, _, _, _, _, _) =>
            {
                gates[volume].MarkEntered();
                gates[volume].WaitForRelease(TestContext.CancellationToken);
                // Volume D scans one more record than volume C, so each block's row count says which volume made it.
                return volume == 'D'
                    ? [[BrokerHostFactory.Record(5, ".", 3)], [BrokerHostFactory.Record(20, "D.txt")], [BrokerHostFactory.Record(21, "D2.txt")]]
                    : [[BrokerHostFactory.Record(5, ".", 3)], [BrokerHostFactory.Record(20, "C.txt")]];
            }
        }));

        var scanC = broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
            null, CancellationToken.None);
        var scanD = broker.Process.ScanVolumeAsync(TestBlockSections.Target() with { Volume = 'D' }, new MftScanOptions(),
            null, CancellationToken.None);
        await Task.WhenAll(gates['C'].Entered, gates['D'].Entered).WaitAsync(TestContext.CancellationToken);
        gates['C'].Release();
        gates['D'].Release();
        var results = await Task.WhenAll(scanC, scanD).WaitAsync(TestContext.CancellationToken);

        using var blockC = results[0].Block;
        using var blockD = results[1].Block;
        Assert.IsGreaterThan(0u, blockC.Header.RowCount);
        Assert.AreEqual(blockC.Header.RowCount + 1, blockD.Header.RowCount, "Each task returns the block of the volume it scanned.");
    }

    [TestMethod]
    public async Task Producer_ReportsProgressToRequest()
    {
        var indexReports = new List<IndexScanProgress>();
        await using var broker = new InProcessBroker(BrokerHostFactory.Create());
        var process = broker.Process;
        var producer = new BrokerMftBlockProducer(_ => Task.FromResult(process), new MftScanOptions())
            .CreateIndexSource().Producer;
        var target = TestBlockSections.Target();

        var produced = await producer(new MftBlockProduceRequest
        {
            Volume = 'C',
            VolumeSerial = target.VolumeSerial,
            BlockPath = target.BlockPath,
            Store = target.Store,
            DeleteOnClose = true,
            Progress = new SynchronousProgress<IndexScanProgress>(indexReports.Add)
        }, CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        produced.Block.Dispose();

        Assert.IsNull(produced.CatchUpLoss);
        Assert.IsNotEmpty(indexReports);
        Assert.IsTrue(indexReports.All(report => report.Root == new VolumeKey('C')));
        Assert.AreEqual(IndexScanPhase.Indexing, indexReports[^1].Phase);
        Assert.IsNull(indexReports[^1].ExpectedRowCount);
    }

    [TestMethod]
    public async Task ScanVolume_ProcessEndsBeforeChannelOpens_FailsNamingVolume()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var scan = broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
            null, CancellationToken.None);
        Assert.AreEqual(BrokerFrameKind.QueryVolume, (await broker.ReadRequestAsync()).Kind);

        await broker.CloseControlAsync();

        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => scan.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual('C', lost.Volume);
    }

    // Blocks the host's scan until its channel is cancelled, then reports that it saw the cancellation.
    // The test token is an independent escape: when it wins, the scan fails as a timeout without reporting cancellation.
    static IEnumerable<IReadOnlyList<MftRecord>> WaitForCancellation(TestGate scanning, TaskCompletionSource cancelled,
        CancellationToken cancellationToken, CancellationToken testToken)
    {
        scanning.MarkEntered();
        if (WaitHandle.WaitAny([cancellationToken.WaitHandle, testToken.WaitHandle]) != 0)
        {
            throw new TimeoutException("The scan was never cancelled.");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            cancelled.TrySetResult();
        }

        cancellationToken.ThrowIfCancellationRequested();
        return [];
    }

    // The distinct case of EOF exactly at the frame boundary, after the length prefix and before any body byte.
    // The host dying mid-frame is a lost channel: a frame that never finishes is not an end of scan.
    // A length prefix claiming ten bytes is followed by EOF partway through the body, or exactly
    // at the frame boundary before any body byte.
    [TestMethod]
    [DataRow(new byte[] { 10, 0, 0, 0, 1, 2, 3 }, DisplayName = "TruncatedFrame")]
    [DataRow(new byte[] { 10, 0, 0, 0 }, DisplayName = "HeaderOnlyThenEof")]
    public async Task ScanVolume_FrameCutShortByEof_IsChannelLost(byte[] rawBytes)
    {
        var lost = await ScanScriptedAsync(pipe => WriteRawAsync(pipe, rawBytes));

        Assert.AreEqual('C', lost.Volume);
        Assert.Contains("Truncated", lost.Message);
    }

    [TestMethod]
    public async Task ScanVolume_SendsSectionAndIncludeFreed()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var scan = broker.Process.ScanVolumeAsync(TestBlockSections.Target(),
            new MftScanOptions(), null, CancellationToken.None);
        await broker.AnswerQueryVolumeAsync(Volume);
        await using (var pipe = await broker.AcceptChannelAsync())
        {
            var request = await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);
            Assert.AreEqual(BrokerFrameKind.ArmAndScan, request?.Kind);
            Assert.IsNotNull(request);
            Assert.IsNotNull(request.Value.SectionName);
            Assert.IsFalse(request.Value.IncludeFreed);
        }

        await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => scan.WaitAsync(TestContext.CancellationToken));
        AssertSectionReleased(broker.Sections.Single());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ScanVolume_SendsTheBlocksDeleteOnCloseMode(bool deleteOnClose)
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        using var blockDirectory = new MemoryBlockDirectory("broker-process-block");
        var target = TestBlockSections.Target() with
        {
            BlockPath = Path.Combine(blockDirectory.Path, "block.bin"),
            Store = blockDirectory.Store,
            DeleteOnClose = deleteOnClose
        };
        var scan = broker.Process.ScanVolumeAsync(target,
            new MftScanOptions(), null, CancellationToken.None);
        await broker.AnswerQueryVolumeAsync(Volume);
        await using (var pipe = await broker.AcceptChannelAsync())
        {
            var request = await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);
            Assert.IsNotNull(request);
            Assert.AreEqual(deleteOnClose, request.Value.DeleteOnClose);
        }

        await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => scan.WaitAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task Producer_ConnectsExactlyOnce()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create());
        var process = broker.Process;
        var connections = new System.Collections.Concurrent.ConcurrentQueue<CancellationToken>();
        var producer = new BrokerMftBlockProducer(connectToken =>
        {
            connections.Enqueue(connectToken);
            return Task.FromResult(process);
        }).CreateIndexSource().Producer;
        var target = TestBlockSections.Target();

        var produced = await producer(new MftBlockProduceRequest
        {
            Volume = 'C',
            VolumeSerial = target.VolumeSerial,
            BlockPath = target.BlockPath,
            Store = target.Store,
            DeleteOnClose = true
        }, CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        produced.Block.Dispose();

        Assert.HasCount(1, connections);
    }

    // Runs one scan against a scripted volume pipe that writes the given frames and closes.
    async Task<BrokerChannelLostException> ScanScriptedAsync(params Func<Stream, Task>[] frames)
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var scan = broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
            null, CancellationToken.None);
        await broker.AnswerQueryVolumeAsync(Volume);
        await using (var pipe = await broker.AcceptChannelAsync())
        {
            Assert.AreEqual(BrokerFrameKind.ArmAndScan, (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe))?.Kind);
            foreach (var frame in frames)
            {
                await frame(pipe);
            }
        }

        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => scan);
        AssertSectionReleased(broker.Sections.Single());
        return lost;
    }

    static async Task WriteRawAsync(Stream pipe, byte[] bytes)
    {
        await pipe.WriteAsync(bytes).AsTask();
        await pipe.FlushAsync();
    }

    internal static Func<BrokerChannelConnector, BrokerChannelConnector> RecordHostEnd(
        TaskCompletionSource<DisposalRecordingStream> hostEnd)
    {
        return connect => async (pipeName, cancellationToken) =>
        {
            var recording = new DisposalRecordingStream(await connect(pipeName, cancellationToken));
            hostEnd.TrySetResult(recording);
            return recording;
        };
    }

    static BrokerCatchUpLoss TrimmedLoss()
    {
        return new BrokerCatchUpLoss(JournalCheckpointLossCause.CheckpointTrimmed, Armed.NextUsn, 5000, 9000, 4096, 32768, 4000, 12288);
    }

    internal static void AssertSectionReleased((string SectionName, BlockFile Block, RecordingLifetime Lifetime) section)
    {
        Assert.IsTrue(section.Lifetime.IsDisposed, "The section's name must be released.");
        BlockFileAssertions.IsDisposed(section.Block);
    }
}
