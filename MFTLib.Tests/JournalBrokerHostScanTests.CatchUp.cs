using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class JournalBrokerHostScanTests
{
    [TestMethod]
    public async Task ScanChannel_EmitsCursorProgressReadyAndCatchUpInOrderThenCloses()
    {
        using var sectionWriter = new RecordingBlockSectionWriter(new FakeTimeProvider());
        var capturedBlock = sectionWriter.Block;
        var cursorArmed = false;
        UsnJournalCursor? caughtUpFrom = null;
        var host = BrokerHostFactory.Create(new()
        {
            QueryCursor = _ =>
            {
                cursorArmed = true;
                return Armed;
            },
            ScanVolume = (volume, _, reporting, _, _, _) =>
            {
                Assert.IsTrue(cursorArmed);
                Assert.AreEqual(new VolumeKey('C'), volume);
                reporting.Operation!.Processing("MFT parse");
                reporting.Progress?.Report(BlockWriteProgress.Scanning(2, 2));
                return [[BrokerHostFactory.Record(5, ".", 3)], [BrokerHostFactory.Record(20, "file.txt")]];
            },
            ReadJournal = (_, since, maximumBufferReads) =>
            {
                Assert.IsTrue(capturedBlock.Header.IsComplete);
                Assert.AreEqual(256, maximumBufferReads);
                caughtUpFrom ??= since;
                var tip = new UsnJournalCursor(7, 1500);
                return since == tip ? ([], since) : ([JournalEntries.Create(20, 1200, "file.txt")], tip);
            },
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: sectionWriter);
        var sectionName = NamedBlockSection.BuildSectionName('C');

        var pipe = await harness.OpenScanChannelAsync('C', sectionName);
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        var cursorFrame = (CursorFrame)frames[0];
        Assert.AreEqual(Armed, cursorFrame.Cursor);
        Assert.IsTrue(frames.Skip(1).Take(frames.Count - 3).All(frame => frame.Kind == BrokerFrameKind.ScanProgress));
        Assert.IsGreaterThan(3, frames.Count, "At least the Indexing sample precedes ScanReady.");
        var finalProgress = ((ScanProgressFrame)frames[^3]).Progress;
        Assert.AreEqual(BlockWriteProgress.Indexing, finalProgress);
        var scanReady = frames.OfType<ScanReadyFrame>().Single();
        Assert.AreSame(scanReady, frames[^2]);
        Assert.AreEqual(21u, sectionWriter.Block.Header.RowCount);
        Assert.AreEqual(2, InUseRowCount(sectionWriter));
        Assert.AreEqual(9u, sectionWriter.Block.Header.NamePoolUsed);
        Assert.IsTrue(sectionWriter.Block.Header.IsComplete);
        Assert.AreEqual(ProducerKind.Mft, sectionWriter.Block.Header.ProducerKind);
        Assert.AreEqual(5u, sectionWriter.Block.Header.RootRow);
        Assert.AreEqual(Armed.JournalIdentifier, sectionWriter.Block.Header.UsnJournalIdentifier);
        Assert.AreEqual(Armed.NextUsn, sectionWriter.Block.Header.UsnNextUsn);
        Assert.AreEqual("file.txt", NamePool.ReadRowName(sectionWriter.Block, 20).ToString());
        Assert.AreEqual(0L, scanReady.SkippedRecordCount);
        Assert.ContainsSingle(frame => frame.Kind == BrokerFrameKind.ScanCompleted, frames);
        Assert.AreEqual(BrokerFrameKind.ScanCompleted, frames[^1].Kind);
        Assert.AreEqual(Armed, caughtUpFrom);
        Assert.AreEqual(sectionName, sectionWriter.LastSectionName);
        Assert.StartsWith("mftlib-block-C-", sectionWriter.LastSectionName);
        Assert.DoesNotContain(frame => frame.Kind == BrokerFrameKind.Error, frames);
    }

    [TestMethod]
    public async Task ScanChannel_CatchUpFailsAndJournalProvesLoss_EmitsScanReadyThenCatchUpLostAndCloses()
    {
        var cursorQueries = 0;
        using var journal = JournalIsolation.OverrideJournalWindow(_ => new SyntheticJournalWindow(7, 5000, 9000, 4096, 32768));
        var frames = await ScanWithFailedCatchUpAsync(new IOException("catch-up read failed"),
            () => Interlocked.Increment(ref cursorQueries));

        AssertScanReadyThen(frames, BrokerFrameKind.CatchUpLost);
        var loss = ((CatchUpLostFrame)frames[^1]).ToCheckpointLoss('C');
        Assert.AreEqual('C', loss.Volume);
        Assert.AreEqual(JournalCheckpointLossDetection.ScanCatchUp, loss.DetectedDuring);
        Assert.AreEqual(JournalCheckpointLossCause.CheckpointTrimmed, loss.Cause);
        Assert.AreEqual(Armed.NextUsn, loss.CheckpointUsn);
        Assert.AreEqual(5000L, loss.FirstUsn);
        Assert.AreEqual(9000L, loss.NextUsn);
        Assert.AreEqual(4096L, loss.JournalSettings.AllocationDelta);
        Assert.AreEqual(32768L, loss.JournalSettings.MaximumSize);
        Assert.AreEqual(4000L, loss.BytesBehind);
        Assert.AreEqual(12288L, loss.SizeThatWouldHaveRetained);
        Assert.AreEqual(2, cursorQueries, "One query arms the scan and one sets the catch-up target; none follows the failure.");
    }

    [TestMethod]
    public async Task ScanChannel_CatchUpFailsAndCursorStillRetained_EmitsErrorAfterScanReady()
    {
        using var journal = JournalIsolation.OverrideJournalWindow(_ => new SyntheticJournalWindow(7, 500, 9000, 4096, 32768));
        var frames = await ScanWithFailedCatchUpAsync(new IOException("catch-up read failed"));

        AssertScanReadyThen(frames, BrokerFrameKind.Error);
        Assert.AreEqual("catch-up read failed", ((ErrorFrame)frames[^1]).Message);
    }

    [TestMethod]
    public async Task ScanChannel_CatchUpFailsAndJournalCannotAnswer_EmitsErrorAfterScanReady()
    {
        using var journal = JournalIsolation.OverrideJournalWindow(_ => null);
        var frames = await ScanWithFailedCatchUpAsync(new IOException("catch-up read failed"));

        AssertScanReadyThen(frames, BrokerFrameKind.Error);
        Assert.AreEqual("catch-up read failed", ((ErrorFrame)frames[^1]).Message);
    }

    [TestMethod]
    public async Task ScanChannel_CatchUpFailsAndJournalRecreated_CatchUpLostHasNoSize()
    {
        using var journal = JournalIsolation.OverrideJournalWindow(_ => new SyntheticJournalWindow(8, 5000, 9000, 4096, 32768));
        var frames = await ScanWithFailedCatchUpAsync(new IOException("catch-up read failed"));

        AssertScanReadyThen(frames, BrokerFrameKind.CatchUpLost);
        var loss = ((CatchUpLostFrame)frames[^1]).ToCheckpointLoss('C');
        Assert.AreEqual(JournalCheckpointLossCause.JournalRecreated, loss.Cause);
        Assert.IsNull(loss.BytesBehind);
        Assert.IsNull(loss.SizeThatWouldHaveRetained);
    }

    [TestMethod]
    public async Task ScanChannel_CatchUpCancelled_WritesNoCatchUpLost()
    {
        using var journal = JournalIsolation.OverrideJournalWindow(_ => new SyntheticJournalWindow(7, 5000, 9000, 4096, 32768));
        var frames = await ScanWithFailedCatchUpAsync(new OperationCanceledException());

        Assert.AreEqual(BrokerFrameKind.ScanReady, frames[^1].Kind);
        Assert.DoesNotContain(frame => frame.Kind is BrokerFrameKind.CatchUpLost or BrokerFrameKind.Error
            or BrokerFrameKind.ScanCompleted, frames);
    }

    [TestMethod]
    public async Task ScanChannel_AllowanceReachesSource()
    {
        int? allowance = null;
        var host = BrokerHostFactory.Create(new()
        {
            ProcessorCount = 8,
            ScanVolume = (_, parseThreads, _, _, _, _) =>
            {
                allowance = parseThreads.Count;
                return [[BrokerHostFactory.Record(5, ".", 3)]];
            },
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: new CountingBlockSectionWriter());

        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: await harness.OpenScanChannelAsync('C'));

        Assert.AreEqual(BrokerFrameKind.ScanCompleted, frames[^1].Kind);
        Assert.AreEqual(8, allowance);
    }

    [TestMethod]
    public async Task ScanChannel_CatchUpReturnsEntriesWithoutAdvancing_WritesErrorAndNoDuplicateBatch()
    {
        using var journal = JournalIsolation.OverrideJournalWindow(_ => null);
        var tip = new UsnJournalCursor(7, 1500);
        var cursorQueries = 0;
        var host = BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => Interlocked.Increment(ref cursorQueries) == 1 ? Armed : tip with { NextUsn = 1600 },
            ScanVolume = (_, _, _, _, _, _) => [[BrokerHostFactory.Record(5, ".", 3)]],
            ReadJournal = (_, _, _) => ([JournalEntries.Create(20, 1200, "file.txt")], tip),
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: new CountingBlockSectionWriter());

        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: await harness.OpenScanChannelAsync('C'));

        // The source broke its contract: a read from the tip returned entries again. Shipping them
        // would duplicate the first read's entries, so the scan fails loudly instead.
        AssertScanReadyThen(frames, BrokerFrameKind.Error);
        Assert.Contains("without advancing", ((ErrorFrame)frames[^1]).Message);
    }

    [TestMethod]
    public async Task CatchUpThrows_EmitsErrorAfterScanReady_OtherVolumeUnaffected()
    {
        using var journal = JournalIsolation.OverrideJournalWindow(_ => null);
        var host = BrokerHostFactory.Create(new()
        {
            QueryCursor = volume => volume == 'C' ? new UsnJournalCursor(1UL, 100L) : new UsnJournalCursor(2UL, 200L),
            ScanVolume = (_, _, _, _, _, _) => [[ScanRecord(5, ".", 3)]],
            ReadJournal = (volume, since, _) => volume == 'C'
                ? throw new InvalidOperationException("journal wrapped")
                : (Array.Empty<UsnJournalEntry>(), since),
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: new CountingBlockSectionWriter());

        var failing = await harness.OpenScanChannelAsync('C');
        var healthy = await harness.OpenScanChannelAsync('D');
        var failingFrames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: failing);
        var healthyFrames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: healthy);

        Assert.AreEqual(BrokerFrameKind.Cursor, failingFrames[0].Kind);
        Assert.AreEqual(BrokerFrameKind.ScanReady, failingFrames[^2].Kind);
        Assert.AreEqual("journal wrapped", ((ErrorFrame)failingFrames[^1]).Message);
        Assert.DoesNotContain(f => f.Kind == BrokerFrameKind.ScanCompleted, failingFrames,
            "A failed catch-up ships no batch that would let the client treat the scan as caught up.");

        Assert.AreEqual(BrokerFrameKind.ScanCompleted, healthyFrames[^1].Kind);
        Assert.AreEqual(new UsnJournalCursor(2UL, 200L), ((CursorFrame)healthyFrames[0]).Cursor);
        Assert.DoesNotContain(f => f.Kind == BrokerFrameKind.Error, healthyFrames);
    }

    async Task<List<BrokerFrame>> ScanWithFailedCatchUpAsync(Exception failure, Action? onCursorQuery = null)
    {
        var host = BrokerHostFactory.Create(new()
        {
            ScanVolume = (_, _, _, _, _, _) => [[BrokerHostFactory.Record(5, ".", 3)]],
            QueryCursor = _ =>
            {
                onCursorQuery?.Invoke();
                return Armed;
            },
            ReadJournal = (_, _, _) => throw failure,
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: new CountingBlockSectionWriter());
        return await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: await harness.OpenScanChannelAsync('C'));
    }

    static void AssertScanReadyThen(List<BrokerFrame> frames, BrokerFrameKind terminal)
    {
        Assert.AreEqual(BrokerFrameKind.Cursor, frames[0].Kind);
        Assert.AreEqual(BrokerFrameKind.ScanReady, frames[^2].Kind);
        Assert.AreEqual(terminal, frames[^1].Kind);
        Assert.DoesNotContain(frame => frame.Kind == BrokerFrameKind.ScanCompleted, frames);
    }
}
