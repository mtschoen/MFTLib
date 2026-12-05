using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.BrokerProcessTests;

namespace MFTLib.Tests;

// The broker process cases that install the process-wide journal override or BrokerDiagnostics.Dependencies.
[TestClass]
[DoNotParallelize]
public sealed class BrokerProcessHookTests
{
    // Puts the armed cursor (7, 1000) below the journal's first USN: a proven trim.
    static readonly SyntheticJournalWindow TrimmedWindow = new(7, 5000, 9000, 4096, 32768);

    // Still holds the armed cursor: a catch-up failure the journal does not prove.
    static readonly SyntheticJournalWindow RetainedWindow = new(7, 500, 9000, 4096, 32768);

    [TestMethod]
    public async Task ScanVolume_CatchUpLost_ReturnsBlockWithLossAndArmedCursor()
    {
        using var journal = JournalIsolation.OverrideJournalWindow(_ => TrimmedWindow);
        var hostEnd = new TaskCompletionSource<DisposalRecordingStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var broker = new InProcessBroker(
            BrokerHostFactory.Create(new() { ReadJournal = (_, _, _) => throw new IOException("catch-up read failed") }),
            wrapConnector: RecordHostEnd(hostEnd));

        var (producedBlock, _, armedCursor, loss) = await broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
            null, CancellationToken.None).WaitAsync(HangGuard, TestContext.CancellationToken);
        using var block = producedBlock;

        Assert.AreEqual(Armed, armedCursor);
        Assert.IsNotNull(loss);
        Assert.AreEqual('C', loss.Volume);
        Assert.AreEqual(JournalCheckpointLossDetection.ScanCatchUp, loss.DetectedDuring);
        Assert.AreEqual(JournalCheckpointLossCause.CheckpointTrimmed, loss.Cause);
        Assert.AreEqual(Armed.NextUsn, loss.CheckpointUsn);
        Assert.AreEqual(5000L, loss.FirstUsn);
        Assert.AreEqual(12288L, loss.SizeThatWouldHaveRetained);
        Assert.IsGreaterThan(0u, block.Header.RowCount, "The section stays alive for the caller.");
        await (await hostEnd.Task.WaitAsync(HangGuard, TestContext.CancellationToken)).Disposed.WaitAsync(HangGuard, TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task ScanVolume_ErrorAfterScanReady_DisposesSectionAndReturnsNoBlock()
    {
        using var journal = JournalIsolation.OverrideJournalWindow(_ => RetainedWindow);
        await using var broker = new InProcessBroker(
            BrokerHostFactory.Create(new() { ReadJournal = (_, _, _) => throw new IOException("catch-up read failed") }));

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
                null, CancellationToken.None).WaitAsync(HangGuard, TestContext.CancellationToken));

        Assert.AreEqual("catch-up read failed", exception.Message);
        AssertSectionReleased(broker.Sections.Single());
    }

    [TestMethod]
    public async Task Producer_CatchUpLost_CopiesLossToProduceResult()
    {
        using var journal = JournalIsolation.OverrideJournalWindow(_ => TrimmedWindow);
        await using var broker = new InProcessBroker(
            BrokerHostFactory.Create(new() { ReadJournal = (_, _, _) => throw new IOException("catch-up read failed") }));
        var process = broker.Process;
        var producer = new BrokerMftBlockProducer(_ => Task.FromResult(process)).CreateIndexSource().Producer;
        var target = TestBlockSections.Target();

        var produced = await producer(new MftBlockProduceRequest
        {
            Volume = 'C',
            VolumeSerial = target.VolumeSerial,
            BlockPath = target.BlockPath,
            DeleteOnClose = true
        }, CancellationToken.None).WaitAsync(HangGuard, TestContext.CancellationToken);
        using var block = produced.Block;

        Assert.IsNotNull(produced.CatchUpLoss);
        Assert.AreEqual(JournalCheckpointLossDetection.ScanCatchUp, produced.CatchUpLoss.DetectedDuring);
        Assert.AreEqual(5000L, produced.CatchUpLoss.FirstUsn);
        Assert.AreEqual(Armed.JournalIdentifier, block.Header.UsnJournalIdentifier);
        Assert.AreEqual(Armed.NextUsn, block.Header.UsnNextUsn);
        Assert.IsGreaterThan(0u, block.Header.RowCount);
    }

    [TestMethod]
    public async Task HostFault_ExceptionMessageIsWrittenToDiagnosticsLog()
    {
        using var diagnosticsDirectory = new TempDirectory("broker-diagnostics");
        var lines = new List<string>();
        BrokerDiagnostics.Enable("client", diagnosticsDirectory.Path);
        BrokerDiagnostics.Dependencies.InstallWriter(new BrokerDiagnosticsWriter(line =>
        {
            lock (lines)
            {
                lines.Add(line);
            }
        }));
        try
        {
            var corrupt = new CorruptFrameWrite(corruptWriteNumber: 1);
            await using (var broker = new InProcessBroker(BrokerHostFactory.Create(), wrapClientStream: ControlOnly(corrupt)))
            {
                await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
                    broker.Process.QueryVolumeAsync('C', CancellationToken.None).WaitAsync(HangGuard, TestContext.CancellationToken));
            }

            await BrokerDiagnostics.FlushAsync(CancellationToken.None).WaitAsync(HangGuard, TestContext.CancellationToken);
            lock (lines)
            {
                Assert.Contains(line =>
                        line.Contains($":{BrokerDiagnostics.ControlChannel}]", StringComparison.Ordinal) &&
                        line.Contains("Unknown frame kind: 200", StringComparison.Ordinal), lines,
                    "The host session's failure must reach the log on the control channel.");
            }
        }
        finally
        {
            try
            {
                await BrokerDiagnosticsTestSupport.DrainAsync();
            }
            finally
            {
                BrokerDiagnostics.Dependencies.ResetToDefaults();
            }
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
