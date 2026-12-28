using System.Reflection;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.Index.FileIndexWatchChangedTests;

namespace MFTLib.Tests.Index;

/// <summary>The state-change case that writes the process-wide journal override.</summary>
[TestClass]
[DoNotParallelize]
public sealed class FileIndexWatchChangedJournalTests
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
            var view = typeof(FileIndex).GetField("_view", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(harness.Index)!;
            var deliveryLock = (Lock)typeof(FileIndex.IndexView)
                .GetProperty("DeliveryLock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(view)!;
            var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Index.Hooks.WatchChangeDeliveryContended = () => prepared.TrySetResult();
            Task<RootOperationResult> start;
            lock (deliveryLock)
            {
                start = harness.Index.StartWatchingAsync(Token);
                TestGate.WaitSynchronously(prepared.Task, Token);
            }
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

    static Task ParkAsync(TestGate gate, CancellationToken token)
    {
        gate.MarkEntered();
        return gate.WaitForReleaseAsync(token);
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
