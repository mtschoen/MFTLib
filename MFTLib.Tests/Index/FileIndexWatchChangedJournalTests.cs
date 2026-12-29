using System.Reflection;
using System.Runtime.CompilerServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.Index.FileIndexWatchChangedTests;

namespace MFTLib.Tests.Index;

/// <summary>Watch state-change cases that use the process-wide journal override.</summary>
[TestClass]
[DoNotParallelize]
public sealed partial class FileIndexWatchChangedJournalTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    /// <summary>Holds the journal check of a watch whose pump read a fault, which the root's status does not show yet.</summary>
    async Task WhileTheCheckOfAnEndedWatchIsHeldAsync(WatchHarness harness, bool loseChannel, Func<Action, Task> act)
    {
        var check = harness.TrackGate();
        using var journal = JournalIsolation.OverrideJournalWindow(_ =>
        {
            check.MarkEntered();
            check.WaitForRelease(Token);
            return null;
        });
        await harness.Index.StartWatchingAsync(Token).WaitAsync(Token);
        try
        {
            if (loseChannel)
            {
                harness.Source.WatchFor('T').LoseChannel(new IOException("the pipe broke"));
            }
            else
            {
                harness.Source.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
            }

            await check.Entered.WaitAsync(Token);
            await act(check.Release);
        }
        finally
        {
            check.Release();
        }
    }

    /// <summary>A start does not join a watch whose pump has ended: it runs its own attempt once that watch is torn down.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StartDuringTheJournalCheck_StartsAFreshWatch(bool loseChannel)
    {
        using var harness = new WatchHarness('T');
        await WhileTheCheckOfAnEndedWatchIsHeldAsync(harness, loseChannel, async release =>
        {
            var producedBefore = harness.ProductionCount('T');
            var start = harness.Index.StartWatchingAsync(Token);
            Assert.IsFalse(start.IsCompleted, "the ended watch is not joined");
            release();

            Assert.AreEqual(RootOperationOutcome.Succeeded, (await start.WaitAsync(Token)).Outcome);
            Assert.AreEqual(WatchState.CatchingUp, harness.RootFor('T').Watch.State);
            Assert.HasCount(2, harness.Source.TargetsFor('T'));
            Assert.AreEqual(producedBefore, harness.ProductionCount('T'), "the start superseded any recovery");
            Assert.AreEqual(RootOperationOutcome.Succeeded, (await harness.Index.StopWatchingAsync(Token)).Outcome);
        });
    }

    [TestMethod]
    public async Task StartDuringTheJournalCheck_WhenRecoveryReachesGateFirst_YieldsAndStartsWithoutRescan()
    {
        using var harness = new WatchHarness('T');
        var startBeforeGate = harness.TrackGate();
        var yielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Index.Hooks.RecoveryYieldedToConsumerStart = () => yielded.TrySetResult();
        await WhileTheCheckOfAnEndedWatchIsHeldAsync(harness, loseChannel: false, async release =>
        {
            var producedBefore = harness.ProductionCount('T');
            harness.Index.Hooks.ConsumerStartBeforeLifecycleGate = token => ParkAsync(startBeforeGate, token);
            var start = harness.Index.StartWatchingAsync(Token);
            await startBeforeGate.Entered.WaitAsync(Token);
            release();
            await harness.WaitForFaultAsync(WatchFaultKind.Volume, 'T').WaitAsync(Token);
            var recovery = harness.WaitForRecoveryAsync('T');
            // A recovery that fails to yield can finish while the start is still parked.
            await Task.WhenAny(yielded.Task, recovery).WaitAsync(Token);
            startBeforeGate.Release();

            Assert.AreEqual(RootOperationOutcome.Succeeded, (await start.WaitAsync(Token)).Outcome);
            await recovery.WaitAsync(Token);
            Assert.AreEqual(producedBefore, harness.ProductionCount('T'));
            Assert.IsTrue(yielded.Task.IsCompleted);
            Assert.AreEqual(WatchState.CatchingUp, harness.RootFor('T').Watch.State);
            Assert.HasCount(2, harness.Source.TargetsFor('T'));
            Assert.IsFalse(harness.Index.TryGetRecoveryCompletionForTest(out _));
            Assert.AreEqual(RootOperationOutcome.Succeeded, (await harness.Index.StopWatchingAsync(Token)).Outcome);
        });
    }

    [TestMethod]
    public async Task StartDuringTheJournalCheck_CancelledAfterRecoveryYielded_LetsRecoveryRestoreWatch()
    {
        using var harness = new WatchHarness('T');
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var startBeforeGate = harness.TrackGate();
        var yielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Index.Hooks.RecoveryYieldedToConsumerStart = () => yielded.TrySetResult();
        await WhileTheCheckOfAnEndedWatchIsHeldAsync(harness, loseChannel: false, async release =>
        {
            var producedBefore = harness.ProductionCount('T');
            harness.Index.Hooks.ConsumerStartBeforeLifecycleGate = token => ParkAsync(startBeforeGate, token);
            var start = harness.Index.StartWatchingAsync(cancellation.Token);
            await startBeforeGate.Entered.WaitAsync(Token);
            release();
            await yielded.Task.WaitAsync(Token);

            await cancellation.CancelAsync();
            startBeforeGate.Release();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => start.WaitAsync(Token));
            await harness.WaitForRecoveryAsync('T').WaitAsync(Token);
            Assert.AreEqual(producedBefore + 1, harness.ProductionCount('T'));
            Assert.AreEqual(WatchState.CatchingUp, harness.RootFor('T').Watch.State);
            Assert.HasCount(2, harness.Source.TargetsFor('T'));
            await RootResultAssertions.FailureAsync<VolumeWatchFaultException>(() => harness.Index.StopWatchingAsync(Token));
        });
    }

    [TestMethod]
    public async Task StartDuringTheJournalCheck_WhenPrepareRunsBeforeSettlement_ClearsRecoveryAtRegistration()
    {
        using var harness = new WatchHarness('T');
        var recoveryBeforeGate = harness.TrackGate();
        harness.Index.Hooks.RecoveryBeforeLifecycleGate = token => ParkAsync(recoveryBeforeGate, token);
        await WhileTheCheckOfAnEndedWatchIsHeldAsync(harness, loseChannel: false, async release =>
        {
            var producedBefore = harness.ProductionCount('T');
            var start = StartAndWaitForPreparation(harness.Index);
            release();

            await recoveryBeforeGate.Entered.WaitAsync(Token);
            Assert.AreEqual(RootOperationOutcome.Succeeded, (await start.WaitAsync(Token)).Outcome);
            Assert.IsFalse(harness.Index.TryGetRecoveryCompletionForTest(out _));
            Assert.AreEqual(WatchState.CatchingUp, harness.RootFor('T').Watch.State);
            Assert.HasCount(2, harness.Source.TargetsFor('T'));
            recoveryBeforeGate.Release();
            await harness.WaitForRecoveryAsync('T').WaitAsync(Token);
            Assert.AreEqual(producedBefore, harness.ProductionCount('T'));
            Assert.AreEqual(RootOperationOutcome.Succeeded, (await harness.Index.StopWatchingAsync(Token)).Outcome);
        });
    }

    Task<RootOperationResult> StartAndWaitForPreparation(FileIndex index)
    {
        var view = typeof(FileIndex).GetField("_view", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(index)!;
        var deliveryLock = (Lock)typeof(FileIndex.IndexView)
            .GetProperty("DeliveryLock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(view)!;
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        index.Hooks.WatchChangeDeliveryContended = () => prepared.TrySetResult();
        lock (deliveryLock)
        {
            var start = index.StartWatchingAsync(Token);
            TestGate.WaitSynchronously(prepared.Task, Token);
            return start;
        }
    }

    static Task ParkAsync(TestGate gate, CancellationToken token)
    {
        gate.MarkEntered();
        return gate.WaitForReleaseAsync(token);
    }

    [TestMethod]
    public async Task StartDuringProvenLiveWatchLoss_RecoversWithoutRearmingLostCursor()
    {
        const long firstUsn = 5000;
        var source = new TrimmingWatchSource(firstUsn);
        var check = new TestGate();
        using var journal = JournalIsolation.OverrideJournalWindow(_ =>
        {
            check.MarkEntered();
            check.WaitForRelease(Token);
            return new SyntheticJournalWindow(WatchHarness.JournalIdentifier, firstUsn, NextUsn: 8000,
                AllocationDelta: 64, MaximumSize: 128L * 1024 * 1024);
        });
        using var harness = new WatchHarness(source, 'T');
        var recorder = new WatchStateRecorder(harness.Index);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await harness.Index.StartWatchingAsync(Token)).Outcome);
        var producedBefore = harness.ProductionCount('T');
        SetRecoveryCursorAtPublication(harness.Index, harness.SetNextProducedCursor);
        var startBeforeGate = harness.TrackGate();
        var yielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Index.Hooks.RecoveryYieldedToConsumerStart = () => yielded.TrySetResult();
        harness.Index.Hooks.ConsumerStartBeforeLifecycleGate = token => ParkAsync(startBeforeGate, token);

        source.Script.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        Task<RootOperationResult> start;
        try
        {
            await check.Entered.WaitAsync(Token);
            start = harness.Index.StartWatchingAsync(Token);
            await startBeforeGate.Entered.WaitAsync(Token);
        }
        finally
        {
            check.Release();
        }

        var fault = await recorder.WaitForStateAsync('T', change => change.Fault?.Kind == WatchFaultKind.Volume)
            .WaitAsync(Token);
        Assert.AreEqual(JournalCheckpointLossDetection.LiveWatch, fault.Watch.CheckpointLoss?.DetectedDuring);
        var recovery = harness.WaitForRecoveryAsync('T');
        await Task.WhenAny(yielded.Task, recovery).WaitAsync(Token);
        startBeforeGate.Release();
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await start.WaitAsync(Token)).Outcome);
        await recovery.WaitAsync(Token);

        // If the start replayed the trimmed cursor, wait for the resulting fault before counting.
        if (source.Script.TargetsFor('T').Skip(1).Any(target => target.Cursor.NextUsn < firstUsn))
        {
            await recorder.WaitForStateAsync('T', change =>
                change.Watch.Version > fault.Watch.Version && change.Fault?.Kind == WatchFaultKind.Volume).WaitAsync(Token);
        }
        Assert.AreEqual(1, recorder.FaultsFor('T').Count(item => item.Kind == WatchFaultKind.Volume));
        Assert.IsFalse(yielded.Task.IsCompleted);
        Assert.AreEqual(producedBefore + 1, harness.ProductionCount('T'));
        Assert.AreSequenceEqual(
            [new UsnJournalCursor(WatchHarness.JournalIdentifier, 100), new UsnJournalCursor(WatchHarness.JournalIdentifier, 9500)],
            source.Script.TargetsFor('T').Select(target => target.Cursor));
        Assert.AreEqual(JournalCheckpointLossDetection.LiveWatch, harness.RootFor('T').Watch.CheckpointLoss?.DetectedDuring);
        await source.Script.WatchFor('T').PublishCaughtUpAsync(Token);
        Assert.AreEqual(WatchState.CaughtUp, harness.RootFor('T').Watch.State);
    }

    [TestMethod]
    public async Task ArrivalRevivalAfterProvenLiveWatchLoss_RecoversWithoutRearmingLostCursor()
    {
        const long firstUsn = 5000;
        var source = new TrimmingWatchSource(firstUsn);
        using var journal = JournalIsolation.OverrideJournalWindow(_ =>
            new SyntheticJournalWindow(WatchHarness.JournalIdentifier, firstUsn, NextUsn: 8000,
                AllocationDelta: 64, MaximumSize: 128L * 1024 * 1024));
        using var harness = new WatchHarness(source, 'T');
        var recorder = new WatchStateRecorder(harness.Index);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await harness.Index.StartWatchingAsync(Token)).Outcome);
        var delays = FileIndex.VolumeScan.RecoveryRetryDelays;
        harness.ScriptScans('T', [.. Enumerable.Range(0, delays.Length + 1).Select(attempt =>
            new WatchHarnessScan(Failure: new IOException($"T was detached (scan {attempt})")))]);
        harness.SetVolumeAbsent('T', absent: true);

        source.Script.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        var fault = await recorder.WaitForStateAsync('T', change => change.Fault?.Kind == WatchFaultKind.Volume)
            .WaitAsync(Token);
        Assert.AreEqual(JournalCheckpointLossDetection.LiveWatch, fault.Watch.CheckpointLoss?.DetectedDuring);
        foreach (var delay in delays)
        {
            await harness.Clock.WaitForPauseAsync(Token).WaitAsync(Token);
            harness.Clock.Advance(delay);
        }

        await recorder.WaitForFaultAsync(WatchFaultKind.Recovery, 'T').WaitAsync(Token);
        await harness.WaitForRecoveryAsync('T').WaitAsync(Token);
        Assert.AreEqual(WatchState.Faulted, harness.RootFor('T').Watch.State);
        Assert.IsTrue(harness.ArrivalRegistration.IsHeld);

        var producedBefore = harness.ProductionCount('T');
        SetRecoveryCursorAtPublication(harness.Index, harness.SetNextProducedCursor);
        var startBeforeGate = harness.TrackGate();
        var yielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Index.Hooks.RecoveryYieldedToConsumerStart = () => yielded.TrySetResult();
        harness.Index.Hooks.ConsumerStartBeforeLifecycleGate = token => ParkAsync(startBeforeGate, token);

        var start = harness.Index.StartWatchingAsync(Token);
        Task recovery;
        try
        {
            await startBeforeGate.Entered.WaitAsync(Token);
            harness.SetVolumeAbsent('T', absent: false);
            harness.RaiseVolumeArrival();
            recovery = harness.WaitForRecoveryAsync('T');
            await Task.WhenAny(yielded.Task, recovery).WaitAsync(Token);
        }
        finally
        {
            startBeforeGate.Release();
        }

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await start.WaitAsync(Token)).Outcome);
        await recovery.WaitAsync(Token);

        // If the start replayed the trimmed cursor, wait for the resulting fault before counting.
        if (source.Script.TargetsFor('T').Skip(1).Any(target => target.Cursor.NextUsn < firstUsn))
        {
            await recorder.WaitForStateAsync('T', change =>
                change.Watch.Version > fault.Watch.Version && change.Fault?.Kind == WatchFaultKind.Volume).WaitAsync(Token);
        }

        Assert.AreEqual(1, recorder.FaultsFor('T').Count(item => item.Kind == WatchFaultKind.Volume));
        Assert.IsFalse(yielded.Task.IsCompleted);
        Assert.AreEqual(2, harness.RecoveryCount('T'));
        Assert.AreEqual(producedBefore + 1, harness.ProductionCount('T'));
        Assert.AreSequenceEqual(
            [new UsnJournalCursor(WatchHarness.JournalIdentifier, 100), new UsnJournalCursor(WatchHarness.JournalIdentifier, 9500)],
            source.Script.TargetsFor('T').Select(target => target.Cursor));
        Assert.AreEqual(JournalCheckpointLossDetection.LiveWatch, harness.RootFor('T').Watch.CheckpointLoss?.DetectedDuring);
        await source.Script.WatchFor('T').PublishCaughtUpAsync(Token);
        Assert.AreEqual(WatchState.CaughtUp, harness.RootFor('T').Watch.State);
    }

    sealed class TrimmingWatchSource(long firstUsn) : IIndexWatchSource
    {
        public ScriptedWatchSource Script { get; } = new();

        public async Task<IIndexVolumeWatch> StartAsync(IndexWatchTarget target, CancellationToken cancellationToken)
        {
            var watch = await Script.StartAsync(target, cancellationToken);
            if (Script.TargetsFor(target.Volume.Letter).Count > 1 && target.Cursor.NextUsn < firstUsn)
            {
                watch.FailVolume(new IOException("The broker cannot read the trimmed cursor."));
            }
            return watch.IndexWatch;
        }
    }

    static void SetRecoveryCursorAtPublication(FileIndex index, Action<char, ulong, long> setCursor)
    {
        // The harness's blocks share their backing bytes, so leave the old cursor intact until publication.
        index.Hooks.PublishInsideWriteGate = () => setCursor('T', WatchHarness.JournalIdentifier, 9500);
    }

    [TestMethod]
    public async Task RetainedLiveWatchLoss_DoesNotPreventYieldForLaterUnrelatedFault()
    {
        var laterCheck = new TestGate();
        var firstFault = new StrongBox<bool>(true);
        using var journal = JournalIsolation.OverrideJournalWindow(_ =>
        {
            if (Volatile.Read(ref firstFault.Value))
            {
                return new SyntheticJournalWindow(WatchHarness.JournalIdentifier, FirstUsn: 5000, NextUsn: 8000,
                    AllocationDelta: 64, MaximumSize: 128L * 1024 * 1024);
            }
            laterCheck.MarkEntered();
            laterCheck.WaitForRelease(Token);
            return null;
        });
        using var harness = new WatchHarness('T');
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await harness.Index.StartWatchingAsync(Token)).Outcome);
        SetRecoveryCursorAtPublication(harness.Index, harness.SetNextProducedCursor);
        harness.Source.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        await harness.WaitForFaultAsync(WatchFaultKind.Volume, 'T').WaitAsync(Token);
        await harness.WaitForRecoveryAsync('T').WaitAsync(Token);
        await harness.Source.WatchFor('T').PublishCaughtUpAsync(Token);
        Assert.AreEqual(WatchState.CaughtUp, harness.RootFor('T').Watch.State);
        Assert.AreEqual(JournalCheckpointLossDetection.LiveWatch, harness.RootFor('T').Watch.CheckpointLoss?.DetectedDuring);

        Volatile.Write(ref firstFault.Value, false);
        var producedBefore = harness.ProductionCount('T');
        var startBeforeGate = harness.TrackGate();
        var yielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Index.Hooks.RecoveryYieldedToConsumerStart = () => yielded.TrySetResult();
        harness.Index.Hooks.ConsumerStartBeforeLifecycleGate = token => ParkAsync(startBeforeGate, token);
        var recorder = new WatchStateRecorder(harness.Index);
        harness.Source.WatchFor('T').FailVolume(new IOException("Transient read failure"));
        Task<RootOperationResult> start;
        try
        {
            await laterCheck.Entered.WaitAsync(Token);
            start = harness.Index.StartWatchingAsync(Token);
            await startBeforeGate.Entered.WaitAsync(Token);
        }
        finally
        {
            laterCheck.Release();
        }
        await recorder.WaitForFaultAsync(WatchFaultKind.Volume, 'T').WaitAsync(Token);
        var recovery = harness.WaitForRecoveryAsync('T');
        await Task.WhenAny(yielded.Task, recovery).WaitAsync(Token);
        Assert.IsTrue(yielded.Task.IsCompleted);
        startBeforeGate.Release();
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await start.WaitAsync(Token)).Outcome);
        await recovery.WaitAsync(Token);
        Assert.AreEqual(producedBefore, harness.ProductionCount('T'));
    }

    [TestMethod]
    public async Task StopWhileRecoveryWaitsForAStart_SupersedesRecoveryBeforeStartResumes()
    {
        using var harness = new WatchHarness('T');
        await WhileRecoveryWaitsForAStartAsync(harness, async (start, gate, recovery) =>
        {
            await RootResultAssertions.FailureAsync<VolumeWatchFaultException>(
                () => harness.Index.StopWatchingAsync(Token).WaitAsync(Token));
            await recovery.WaitAsync(Token);
            Assert.AreEqual(WatchState.NotStarted, harness.RootFor('T').Watch.State);
            Assert.IsFalse(harness.RootFor('T').Watch.IsRequested);
            Assert.IsFalse(gate.IsReleased);
            gate.Release();
            await RootResultAssertions.FailureAsync<OperationCanceledException>(() => start.WaitAsync(Token));
        });
    }

    [TestMethod]
    public async Task DisposeWhileRecoveryWaitsForAStart_DrainsRecoveryBeforeStartResumes()
    {
        using var harness = new WatchHarness('T');
        await WhileRecoveryWaitsForAStartAsync(harness, async (start, gate, recovery) =>
        {
            await harness.Index.DisposeAsync().AsTask().WaitAsync(Token);
            Assert.IsTrue(recovery.IsCompletedSuccessfully);
            Assert.IsFalse(gate.IsReleased);
            await RootResultAssertions.FailureAsync<OperationCanceledException>(() => start.WaitAsync(Token));
        });
    }

    Task WhileRecoveryWaitsForAStartAsync(WatchHarness harness, Func<Task<RootOperationResult>, TestGate, Task, Task> act)
    {
        var startBeforeGate = harness.TrackGate();
        var yielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Index.Hooks.RecoveryYieldedToConsumerStart = () => yielded.TrySetResult();
        return WhileTheCheckOfAnEndedWatchIsHeldAsync(harness, loseChannel: false, async release =>
        {
            // Keep the competing start parked across index disposal.
            harness.Index.Hooks.ConsumerStartBeforeLifecycleGate = _ => ParkAsync(startBeforeGate, Token);
            var producedBefore = harness.ProductionCount('T');
            var start = harness.Index.StartWatchingAsync(Token);
            try
            {
                await startBeforeGate.Entered.WaitAsync(Token);
                release();
                await harness.WaitForFaultAsync(WatchFaultKind.Volume, 'T').WaitAsync(Token);
                var recovery = harness.WaitForRecoveryAsync('T');
                await Task.WhenAny(yielded.Task, recovery).WaitAsync(Token);
                Assert.IsTrue(yielded.Task.IsCompleted);
                await act(start, startBeforeGate, recovery);
                Assert.AreEqual(producedBefore, harness.ProductionCount('T'));
                Assert.HasCount(1, harness.Source.TargetsFor('T'));
                Assert.IsFalse(harness.Faults.Any(fault => fault.Kind == WatchFaultKind.Recovery));
            }
            finally
            {
                startBeforeGate.Release();
            }
        });
    }

    /// <summary>A stop that lands before the fault is settled wins: the fault is dropped with the watch.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StopDuringTheJournalCheck_WinsAndDropsTheFault(bool loseChannel)
    {
        using var harness = new WatchHarness('T');
        var recorder = new WatchStateRecorder(harness.Index);
        await WhileTheCheckOfAnEndedWatchIsHeldAsync(harness, loseChannel, async release =>
        {
            var stop = harness.Index.StopWatchingAsync(Token);
            Assert.IsFalse(harness.RootFor('T').Watch.IsRequested);
            release();

            Assert.AreEqual(RootOperationOutcome.Succeeded, (await stop.WaitAsync(Token)).Outcome);
            AssertHistory(recorder, 'T', "CatchingUp:1", "NotStarted:2");
            Assert.IsNull(harness.RootFor('T').Watch.FailureMessage);
        });
    }

    [TestMethod]
    public async Task CheckpointCheckThrowingForAFault_StillDeliversTheFaultAndRecovers()
    {
        using var journal = JournalIsolation.OverrideJournalWindow(
            _ => throw new IOException("the journal query failed"));
        using var harness = new WatchHarness('T');
        var recorder = new WatchStateRecorder(harness.Index);
        await harness.IndexFor('T').StartWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);

        harness.Source.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        await recorder.WaitForFaultAsync(WatchFaultKind.Volume, 'T');
        await harness.WaitForRecoveryAsync('T');

        AssertHistory(recorder, 'T', "CatchingUp:1", "Recovering:2:Volume", "CatchingUp:3");
        AssertStatusMatchesLastEvent(harness, recorder, 'T');
        await RootResultAssertions.FailureAsync<VolumeWatchFaultException>(() => harness.IndexFor('T').StopWatchingAsync(Token));
    }
}
