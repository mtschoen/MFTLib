using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

public sealed partial class FileIndexWatchChangedJournalTests
{
    const long TrimmedFirstUsn = 5000;

    [TestMethod]
    public async Task ConsumerStartDuringLiveWatchLossRetryPause_RefusesAndRecoveryRestarts()
    {
        var source = new TrimmingWatchSource(TrimmedFirstUsn);
        using var journal = JournalIsolation.OverrideJournalWindow(_ => TrimmedJournal());
        using var harness = new WatchHarness(source, 'T');
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await harness.Index.StartWatchingAsync(Token)).Outcome);
        var scansBefore = harness.ProductionCount('T');
        SetRecoveryCursorAtPublication(harness.Index, harness.SetNextProducedCursor);
        harness.SetVolumeAbsent('T', absent: true);
        harness.ScriptScans('T', new WatchHarnessScan(Failure: new IOException("T was detached")));

        source.Script.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        await harness.Clock.WaitForPauseAsync(Token).WaitAsync(Token);
        var recovery = harness.WaitForRecoveryAsync('T');

        var result = await harness.Index.StartWatchingAsync(Token).WaitAsync(Token);
        AssertRefusedStart(harness, source, recovery, result);

        harness.SetVolumeAbsent('T', absent: false);
        harness.Clock.Advance(FileIndex.VolumeScan.RecoveryRetryDelays[0]);
        await AssertRecoveredWatchAsync(harness, source, recovery, scansBefore + 2);
    }

    [TestMethod]
    public async Task ConsumerStartPreparedBeforeLiveWatchLossSettlement_RefusesAndRecoveryRestarts()
    {
        var source = new TrimmingWatchSource(TrimmedFirstUsn);
        var check = new TestGate();
        using var journal = JournalIsolation.OverrideJournalWindow(_ =>
        {
            check.MarkEntered();
            check.WaitForRelease(Token);
            return TrimmedJournal();
        });
        using var harness = new WatchHarness(source, 'T');
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await harness.Index.StartWatchingAsync(Token)).Outcome);
        var scansBefore = harness.ProductionCount('T');
        SetRecoveryCursorAtPublication(harness.Index, harness.SetNextProducedCursor);
        var recoveryBeforeGate = harness.TrackGate();
        harness.Index.Hooks.RecoveryBeforeLifecycleGate = token => ParkAsync(recoveryBeforeGate, token);

        Task recovery;
        try
        {
            source.Script.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
            await check.Entered.WaitAsync(Token);
            var start = StartAndWaitForPreparation(harness.Index);
            check.Release();

            await recoveryBeforeGate.Entered.WaitAsync(Token);
            recovery = harness.WaitForRecoveryAsync('T');
            var result = await start.WaitAsync(Token);
            AssertRefusedStart(harness, source, recovery, result);
        }
        finally
        {
            check.Release();
            recoveryBeforeGate.Release();
        }

        await AssertRecoveredWatchAsync(harness, source, recovery, scansBefore + 1);
    }

    [TestMethod]
    public async Task StopDuringLiveWatchLossRetryPause_RefusesStartUntilRescanRestartsWatch()
    {
        var source = new TrimmingWatchSource(TrimmedFirstUsn);
        using var journal = JournalIsolation.OverrideJournalWindow(_ => TrimmedJournal());
        using var harness = new WatchHarness(source, 'T');
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await harness.Index.StartWatchingAsync(Token)).Outcome);
        var scansBefore = harness.ProductionCount('T');
        SetRecoveryCursorAtPublication(harness.Index, harness.SetNextProducedCursor);
        harness.SetVolumeAbsent('T', absent: true);
        harness.ScriptScans('T', new WatchHarnessScan(Failure: new IOException("T was detached")));

        source.Script.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        await harness.Clock.WaitForPauseAsync(Token).WaitAsync(Token);
        var recovery = harness.WaitForRecoveryAsync('T');

        Assert.AreEqual(RootOperationOutcome.Failed, (await harness.Index.StopWatchingAsync(Token).WaitAsync(Token)).Outcome);
        await recovery.WaitAsync(Token);
        Assert.IsFalse(harness.Index.TryGetRecoveryCompletionForTest(out _));

        var refused = await harness.Index.StartWatchingAsync(Token).WaitAsync(Token);
        var cursors = source.Script.TargetsFor('T').Select(target => target.Cursor).ToArray();
        Assert.AreEqual(RootOperationOutcome.Failed, refused.Outcome,
            $"Start saw cursors [{string.Join(", ", cursors.Select(cursor => cursor.NextUsn))}].");
        var failure = refused.Exception;
        Assert.IsInstanceOfType<JournalCheckpointUnresumableException>(failure);
        Assert.Contains("live-watch checkpoint", failure.Message);
        Assert.DoesNotContain("automatic recovery", failure.Message);
        Assert.Contains("RescanAsync", failure.Message);
        Assert.AreSequenceEqual([new UsnJournalCursor(WatchHarness.JournalIdentifier, 100)], cursors);
        Assert.IsFalse(harness.Index.TryGetRecoveryCompletionForTest(out _));
        var watch = harness.Index.Status.Watch;
        Assert.AreEqual(WatchState.Faulted, watch.State);
        Assert.IsTrue(watch.IsRequested);
        Assert.AreEqual(0, watch.ConsecutiveLostCatchUps);
        Assert.IsFalse(watch.IsRecoveryStopped);

        harness.SetVolumeAbsent('T', absent: false);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await harness.Index.RescanAsync(Token).WaitAsync(Token)).Outcome);
        Assert.AreEqual(scansBefore + 2, harness.ProductionCount('T'));
        Assert.AreSequenceEqual(
            [new UsnJournalCursor(WatchHarness.JournalIdentifier, 100), new UsnJournalCursor(WatchHarness.JournalIdentifier, 9500)],
            source.Script.TargetsFor('T').Select(target => target.Cursor));
        await source.Script.WatchFor('T').PublishCaughtUpAsync(Token).WaitAsync(Token);
        Assert.AreEqual(RootOperationOutcome.Succeeded,
            (await harness.Index.WaitForCatchUpAsync(Token).WaitAsync(Token)).Outcome);
        Assert.AreEqual(WatchState.CaughtUp, harness.Index.Status.Watch.State);
    }

    [TestMethod]
    public async Task StartWatchingAsync_SourceFailureAfterRecoveredLoss_IsNotUnresumable()
    {
        var source = new TrimmingWatchSource(TrimmedFirstUsn);
        using var journal = JournalIsolation.OverrideJournalWindow(_ => TrimmedJournal());
        using var harness = new WatchHarness(source, 'T');
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await harness.Index.StartWatchingAsync(Token)).Outcome);
        var scansBefore = harness.ProductionCount('T');
        SetRecoveryCursorAtPublication(harness.Index, harness.SetNextProducedCursor);
        var recorder = new WatchStateRecorder(harness.Index);

        source.Script.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        var fault = await recorder.WaitForStateAsync('T', change => change.Fault?.Kind == WatchFaultKind.Volume)
            .WaitAsync(Token);
        var loss = fault.Watch.CheckpointLoss;
        Assert.IsNotNull(loss);
        await AssertRecoveredWatchAsync(harness, source, harness.WaitForRecoveryAsync('T'), scansBefore + 1);
        await harness.Index.StopWatchingAsync(Token);

        var sourceFailure = new IOException("the watch channel could not connect");
        source.Script.FailNextStart(sourceFailure);
        var failure = await RootResultAssertions.FailureAsync<IOException>(() => harness.Index.StartWatchingAsync(Token));

        var watch = harness.Index.Status.Watch;
        Assert.AreEqual(WatchState.Faulted, watch.State);
        Assert.AreSame(loss, watch.CheckpointLoss);
        Assert.AreSame(sourceFailure, failure);
    }

    [TestMethod]
    public async Task StartWatchingAsync_PlainInvalidOperationFromSource_IsNotUnresumable()
    {
        using var harness = new WatchHarness('T');
        var sourceFailure = new InvalidOperationException("the watch source could not start");
        harness.Source.FailNextStart(sourceFailure);

        var failure = await RootResultAssertions.FailureAsync<InvalidOperationException>(
            () => harness.Index.StartWatchingAsync(Token));

        Assert.AreSame(sourceFailure, failure);
    }

    static SyntheticJournalWindow TrimmedJournal() =>
        new(WatchHarness.JournalIdentifier, FirstUsn: TrimmedFirstUsn, NextUsn: 8000,
            AllocationDelta: 64, MaximumSize: 128L * 1024 * 1024);

    static void AssertRefusedStart(WatchHarness harness, TrimmingWatchSource source,
        Task recovery, RootOperationResult result)
    {
        var cursors = source.Script.TargetsFor('T').Select(target => target.Cursor).ToArray();
        Assert.AreEqual(RootOperationOutcome.Failed, result.Outcome,
            $"Start saw cursors [{string.Join(", ", cursors.Select(cursor => cursor.NextUsn))}].");
        var failure = result.Exception;
        Assert.IsInstanceOfType<JournalCheckpointUnresumableException>(failure);
        Assert.Contains("live-watch checkpoint", failure.Message);
        Assert.Contains("automatic recovery", failure.Message);
        Assert.AreSequenceEqual([new UsnJournalCursor(WatchHarness.JournalIdentifier, 100)], cursors);
        Assert.IsTrue(harness.Index.TryGetRecoveryCompletionForTest(out var retained));
        Assert.AreSame(recovery, retained);
        var watch = harness.Index.Status.Watch;
        Assert.AreEqual(WatchState.Recovering, watch.State);
        Assert.IsTrue(watch.IsRequested);
        Assert.AreEqual(0, watch.ConsecutiveLostCatchUps);
        Assert.IsFalse(watch.IsRecoveryStopped);
    }

    async Task AssertRecoveredWatchAsync(WatchHarness harness, TrimmingWatchSource source, Task recovery, int scans)
    {
        await recovery.WaitAsync(Token);
        Assert.AreEqual(scans, harness.ProductionCount('T'));
        Assert.AreSequenceEqual(
            [new UsnJournalCursor(WatchHarness.JournalIdentifier, 100), new UsnJournalCursor(WatchHarness.JournalIdentifier, 9500)],
            source.Script.TargetsFor('T').Select(target => target.Cursor));
        Assert.AreSequenceEqual([WatchFaultKind.Volume], harness.Faults.Select(fault => fault.Kind));
        Assert.AreEqual(JournalCheckpointLossDetection.LiveWatch, harness.Index.Status.Watch.CheckpointLoss?.DetectedDuring);
        await source.Script.WatchFor('T').PublishCaughtUpAsync(Token).WaitAsync(Token);
        Assert.AreEqual(RootOperationOutcome.Succeeded,
            (await harness.Index.WaitForCatchUpAsync(Token).WaitAsync(Token)).Outcome);
        Assert.AreEqual(WatchState.CaughtUp, harness.Index.Status.Watch.State);
    }
}
