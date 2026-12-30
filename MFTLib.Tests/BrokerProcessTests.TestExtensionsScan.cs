using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BrokerProcessTests
{
    public enum ScanRecordingCase
    {
        Success,
        SynchronousSourceFailure,
        CursorQueryFailure,
        FirstCallbackHeld
    }

    [TestMethod]
    [DataRow(ScanRecordingCase.Success)]
    [DataRow(ScanRecordingCase.SynchronousSourceFailure)]
    [DataRow(ScanRecordingCase.CursorQueryFailure)]
    [DataRow(ScanRecordingCase.FirstCallbackHeld)]
    public async Task ScriptedScan_WritesTheBatchesThroughTheRealWriterAndRecordsTheRequest(ScanRecordingCase recordingCase)
    {
        var options = new MftScanOptions();
        var target = TestBlockSections.Target();

        if (recordingCase == ScanRecordingCase.FirstCallbackHeld)
        {
            var firstCallbackEntered = new TestGate();
            var firstCallbackRelease = new TestGate();
            await using var handle = BrokerTestHarness.StartInProcess(new ScriptedBrokerVolumes
            {
                QueryJournalCursor = _ => ArmedSynthetic,
                ScanVolume = scan =>
                {
                    if (scan.Volume == 'C')
                    {
                        firstCallbackEntered.MarkEntered();
                        firstCallbackRelease.WaitForRelease(TestContext.CancellationToken);
                    }

                    return [[SyntheticRecord(5, ".", 3)]];
                }
            }, new FakeTimeProvider(), parseThreadBudget: 2); // D is admitted while C holds its slot.

            var scanC = handle.Process.ScanVolumeAsync(target with { Volume = 'c' }, options, null, CancellationToken.None);
            await firstCallbackEntered.Entered.WaitAsync(TestContext.CancellationToken);

            using var resultD = (await handle.Process.ScanVolumeAsync(TestBlockSections.Target() with { Volume = 'd' }, options, null, CancellationToken.None).WaitAsync(TestContext.CancellationToken)).Block;

            Assert.HasCount(2, handle.Scans);
            Assert.AreEqual('C', handle.Scans[0].Volume);
            Assert.AreEqual('D', handle.Scans[1].Volume);

            firstCallbackRelease.Release();
            using var resultC = (await scanC.WaitAsync(TestContext.CancellationToken)).Block;
            Assert.HasCount(2, handle.Scans);
            Assert.AreEqual('C', handle.Scans[0].Volume);
            Assert.AreEqual('D', handle.Scans[1].Volume);
            return;
        }

        Func<VolumeKey, SyntheticJournalCursor> queryCursor = recordingCase == ScanRecordingCase.CursorQueryFailure
            ? _ => throw new InvalidOperationException("scripted cursor failure")
            : _ => ArmedSynthetic;

        Func<ScriptedScan, IEnumerable<IReadOnlyList<SyntheticScanRecord>>> scanVolume = recordingCase switch
        {
            ScanRecordingCase.SynchronousSourceFailure => _ => throw new InvalidOperationException("scripted scan failure"),
            _ => _ => [[SyntheticRecord(5, ".", 3)], [SyntheticRecord(20, "file.txt")]]
        };

        var volumes = new ScriptedBrokerVolumes
        {
            QueryJournalCursor = queryCursor,
            ScanVolume = scanVolume
        };

        var clock = new TimerSignalingClock();
        clock.Advance(TimeSpan.FromDays(1));
        await using var singleHandle = BrokerTestHarness.StartInProcess(volumes, clock);

        if (recordingCase is ScanRecordingCase.SynchronousSourceFailure or ScanRecordingCase.CursorQueryFailure)
        {
            var expectedMessage = recordingCase == ScanRecordingCase.SynchronousSourceFailure
                ? "scripted scan failure"
                : "scripted cursor failure";
            var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                singleHandle.Process.ScanVolumeAsync(target with { Volume = 'c' }, options, null, CancellationToken.None)
                    .WaitAsync(TestContext.CancellationToken));
            Assert.Contains(expectedMessage, failure.Message);

            var recorded = singleHandle.Scans.Single();
            Assert.AreEqual('C', recorded.Volume);
            return;
        }

        var scanTask = singleHandle.Process.ScanVolumeAsync(target with { Volume = 'c' }, options,
            null, CancellationToken.None);
        await clock.TimerCreated(BrokerLiveness.HeartbeatInterval)
            .WaitAsync(TestContext.CancellationToken);
        await clock.TimerCreated(BrokerLiveness.ControlReplyTimeout, occurrence: 2)
            .WaitAsync(TestContext.CancellationToken);
        var result = await scanTask.WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual(Armed, result.ArmedCursor);
        Assert.IsNull(result.CatchUpLoss);
        Assert.IsGreaterThan(0u, result.Block.Header.RowCount);
        Assert.AreEqual(clock.GetUtcNow().UtcDateTime, result.Block.Header.ScanTimestampUtc);
        var scan = singleHandle.Scans.Single();
        Assert.AreEqual('C', scan.Volume);
    }

    [TestMethod]
    public async Task ScriptedScan_ReportParsedReachesTheClientAsAParsingProgressFrame()
    {
        // The host throttles progress, so the scan waits until the client has seen the parse frame; the first
        // frame the host emits is never throttled, and the parse report is the first it is given.
        var parsedSeen = new TaskCompletionSource<BlockWriteProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<(VolumeKey Volume, int ParseThreads, bool Cancelled)>();
        await using var handle = BrokerTestHarness.StartInProcess(ScriptedVolumes(scan =>
        {
            seen.Add((scan.Volume, scan.ParseThreads.Count, scan.CancellationToken.IsCancellationRequested));
            scan.ReportParsed(2, 2);
            parsedSeen.Task.Wait(TestContext.CancellationToken);
            return [[SyntheticRecord(5, ".", 3)], [SyntheticRecord(20, "file.txt")]];
        }), new FakeTimeProvider());
        var progressSink = new SynchronousProgress<BlockWriteProgress>(report =>
        {
            if (report.Phase == BlockScanPhase.Scanning)
            {
                parsedSeen.TrySetResult(report);
            }
        });

        await handle.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(), progressSink, CancellationToken.None)
            .WaitAsync(TestContext.CancellationToken);

        Assert.HasCount(1, seen);
        Assert.AreEqual('C', seen[0].Volume);
        Assert.IsGreaterThanOrEqualTo(1, seen[0].ParseThreads);
        Assert.IsFalse(seen[0].Cancelled);
        Assert.IsTrue(parsedSeen.Task.IsCompletedSuccessfully);
        Assert.AreEqual(2L, (await parsedSeen.Task).TotalRecords);
    }

    sealed class CountingOperationReporter : ISourceOperationReporter
    {
        public int ProcessingSteps { get; private set; }

        public void WaitingOnVolume()
        {
        }

        public void Processing(string stepName) => ProcessingSteps++;
    }

    [TestMethod]
    [DataRow(true, DisplayName = "operation reporter marks processing")]
    [DataRow(false, DisplayName = "#598-scripted-scan-without-operation-reporter")]
    public void ScriptedScan_ReportParsedWithoutAProgressSinkStillMarksProcessing(bool hasReporter)
    {
        var operation = hasReporter ? new CountingOperationReporter() : null;
        var scan = new ScriptedScan('C', new ParseThreadAllowance(1), new BlockWriteReporting(null, operation),
            CancellationToken.None);

        scan.ReportParsed(1, null);

        Assert.AreEqual(hasReporter ? 1 : 0, operation?.ProcessingSteps ?? 0);
    }

    [TestMethod]
    public void TestBlockSections_ResolveAnUnknownSectionNameToNull()
    {
        using var sections = new TestBlockSections();

        Assert.IsNull(sections.Resolve("section-unknown"));
    }
}
