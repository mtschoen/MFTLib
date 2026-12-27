using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     The remaining paths that change a root's watch state, and the delivery guarantee a concurrent
///     settlement could break: a fault's event is delivered once, complete, even when another thread
///     took it from the queue.
/// </summary>
public partial class FileIndexWatchChangedTests
{
    /// <summary>
    ///     A stop lands between the pump settling a root fault and the pump delivering it, takes the
    ///     queued fault event with its own NotStarted, and is held inside the first handler. The pump
    ///     must wait for that delivery to finish and deliver nothing itself.
    /// </summary>
    [TestMethod]
    public async Task FaultEventTakenByAConcurrentStop_IsDeliveredOnceInOrder()
    {
        using var harness = new WatchHarness('T');
        var index = harness.Index;
        var stopDelivering = harness.TrackGate();
        index.WatchChanged += state =>
        {
            if (state.Fault is not null)
            {
                stopDelivering.MarkEntered();
                stopDelivering.WaitForRelease(TestContext.CancellationToken);
            }
        };
        var recorder = new WatchStateRecorder(index);
        await index.StartWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());
        Task<RootOperationResult>? stop = null;
        index.Hooks.PumpFaultSettlementWrapper = settle =>
        {
            settle();
            stop = Task.Run(() => index.StopWatchingAsync(CancellationToken.None), Token);
            stopDelivering.Entered.Wait(TestContext.CancellationToken);
        };
        var pumpContended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        index.Hooks.WatchChangeDeliveryContended = () => pumpContended.TrySetResult();

        harness.Source.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        await stopDelivering.Entered.WaitAsync(TestContext.CancellationToken);
        await pumpContended.Task.WaitAsync(TestContext.CancellationToken);
        stopDelivering.Release();
        await RootResultAssertions.FailureAsync<VolumeWatchFaultException>(() => stop!.WaitAsync(TestContext.CancellationToken));

        AssertHistory(recorder, 'T', "CatchingUp:1", "CaughtUp:2", "Recovering:3:Volume", "NotStarted:4");
    }

    /// <summary>
    ///     A consumer that wants no recovery scan holds a fault's handler until its stop has withdrawn the
    ///     request. The stop's own event waits behind that handler, so the stop must return its task first.
    /// </summary>
    [TestMethod]
    public async Task StopWhileAFaultHandlerIsHeld_ReturnsItsTaskWithTheRequestWithdrawn_AndNothingIsRescanned()
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var index = harness.Index;
        var producedBefore = harness.ProductionCount('T');
        var faultHandler = harness.TrackGate();
        index.OnWatchFault(_ =>
        {
            faultHandler.MarkEntered();
            faultHandler.WaitForRelease(Token);
        });
        var recorder = new WatchStateRecorder(index);
        harness.Source.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        await faultHandler.Entered.WaitAsync(Token);
        var recovery = harness.WaitForRecoveryAsync('T');

        var stop = Task.Run(() =>
        {
            var pending = index.StopWatchingAsync(CancellationToken.None);
            var isRequested = index.Status.Watch.IsRequested;
            faultHandler.Release();
            return (Pending: pending, IsRequested: isRequested);
        }, Token);
        var stopped = await stop.WaitAsync(Token);

        Assert.IsFalse(stopped.IsRequested);
        await RootResultAssertions.FailureAsync<VolumeWatchFaultException>(() => stopped.Pending.WaitAsync(Token));
        await recovery.WaitAsync(Token);
        Assert.AreEqual(producedBefore, harness.ProductionCount('T'));
        AssertHistory(recorder, 'T', "Recovering:2:Volume", "NotStarted:3");
    }

    /// <summary>
    ///     A failed recovery restart is reported by the restart itself, so its handler runs with the lifecycle gate
    ///     held and must queue a start or rescan rather than wait for it.
    /// </summary>
    [TestMethod]
    public async Task FailedRecoveryRestart_RaisesItsFaultWithTheLifecycleGateHeld()
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var index = harness.Index;
        var gatesFree = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        index.OnWatchFault(fault =>
        {
            if (fault.Kind == WatchFaultKind.Recovery)
            {
                gatesFree.TrySetResult(index.AreRootGatesFreeForTest());
            }
        });
        harness.Source.FailNextStartFor('T', new IOException("the recovery restart failed"));

        harness.Source.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));

        Assert.IsFalse(await gatesFree.Task.WaitAsync(Token));
        await harness.WaitForRecoveryAsync('T');
    }

    [TestMethod]
    public async Task ConsumerStartSupersedingAQueuedRecovery_RaisesFaultedThenCatchingUp()
    {
        using var harness = new WatchHarness('T');
        var index = harness.Index;
        var recorder = new WatchStateRecorder(index);
        var recoveryHeld = harness.TrackGate();
        index.Hooks.RecoveryBeforeLifecycleGate = async token =>
        {
            recoveryHeld.MarkEntered();
            await recoveryHeld.WaitForReleaseAsync(token);
        };
        await index.StartWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);
        harness.Source.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        await recorder.WaitForFaultAsync(WatchFaultKind.Volume, 'T');
        await recoveryHeld.Entered.WaitAsync(TestContext.CancellationToken);

        await index.StartWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);
        recoveryHeld.Release();
        await harness.WaitForRecoveryAsync('T');

        AssertHistory(recorder, 'T', "CatchingUp:1", "Recovering:2:Volume", "Faulted:3", "CatchingUp:4");
        AssertStatusMatchesLastEvent(harness, recorder, 'T');
        await index.StopWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task StopBetweenARescansRetireAndRestart_RaisesNotStarted()
    {
        using var harness = new WatchHarness('T');
        var index = harness.Index;
        var recorder = new WatchStateRecorder(index);
        await index.StartWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());
        Task? stop = null;
        index.Hooks.BeforeRestartDecision = () => stop ??= index.StopWatchingAsync(CancellationToken.None);

        await index.RescanAsync(Token).WaitAsync(TestContext.CancellationToken);
        await stop!.WaitAsync(TestContext.CancellationToken);

        AssertHistory(recorder, 'T', "CatchingUp:1", "CaughtUp:2", "CatchingUp:3", "NotStarted:4");
        AssertStatusMatchesLastEvent(harness, recorder, 'T');
    }

    [TestMethod]
    public async Task ChannelLost_RaisesFaultedWithTheChannelFaultAndNoRecovery()
    {
        using var harness = new WatchHarness('T');
        var recorder = new WatchStateRecorder(harness.Index);
        await harness.IndexFor('T').StartWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);

        harness.Source.WatchFor('T').LoseChannel(new IOException("the pipe broke"));
        await recorder.WaitForFaultAsync(WatchFaultKind.Channel, 'T');

        AssertHistory(recorder, 'T', "CatchingUp:1", "Faulted:2:Channel");
        await RootResultAssertions.FailureAsync<IOException>(() => harness.IndexFor('T').StopWatchingAsync(Token));
        AssertHistory(recorder, 'T', "CatchingUp:1", "Faulted:2:Channel", "NotStarted:3");
    }

    [TestMethod]
    public async Task ApplyFault_RaisesRecoveringWithTheApplyFault()
    {
        using var harness = new WatchHarness('T');
        var recorder = new WatchStateRecorder(harness.Index);
        await harness.IndexFor('T').StartWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);

        await harness.Source.WatchFor('T').Queue(new JournalBatch(null!, new UsnJournalCursor(WatchHarness.JournalIdentifier, 5000), []));
        await recorder.WaitForFaultAsync(WatchFaultKind.Apply, 'T');
        await harness.WaitForRecoveryAsync('T');

        AssertHistory(recorder, 'T', "CatchingUp:1", "Recovering:2:Apply", "CatchingUp:3");
        await harness.IndexFor('T').StopWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);
    }
}
