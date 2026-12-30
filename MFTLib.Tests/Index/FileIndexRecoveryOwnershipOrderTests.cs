using System.Reflection;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Orderings of one scan's recovery, manual rescan, watch fault and closing, each fixed by a hook, a gate or an
///     execution-context value the test owns; no clock.
/// </summary>
[TestClass]
public sealed class FileIndexRecoveryOwnershipOrderTests
{
    public TestContext TestContext { get; set; } = null!;
    CancellationToken Token => TestContext.CancellationToken;

    /// <summary>
    ///     Interleaving: recovery A is queued, a rescan supersedes it, the restarted watch faults and queues recovery
    ///     B, and only then does A end. A's end leaves B installed and the root recovering.
    /// </summary>
    [TestMethod]
    public async Task SupersededRecoveryEndsAfterANewerOneIsQueued_TheNewerOneStaysInstalled()
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var index = harness.Index;
        TestGate[] recoveries = [harness.TrackGate(), harness.TrackGate()];
        var started = 0;
        index.Hooks.RecoveryBeforeLifecycleGate = cancellationToken =>
        {
            var gate = recoveries[Interlocked.Increment(ref started) - 1];
            gate.MarkEntered();
            return gate.WaitForReleaseAsync(cancellationToken);
        };
        harness.Source.WatchFor('T').FailVolume(new IOException("the first watch failed"));
        await recoveries[0].Entered.WaitAsync(Token);
        var superseded = harness.WaitForRecoveryAsync('T');
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.RescanAsync(Token).WaitAsync(Token)).Outcome);
        harness.Source.WatchFor('T').FailVolume(new IOException("the restarted watch failed"));
        await recoveries[1].Entered.WaitAsync(Token);
        var newer = harness.WaitForRecoveryAsync('T');
        Assert.AreNotSame(superseded, newer);

        recoveries[0].Release();
        await superseded.WaitAsync(Token);

        Assert.AreEqual(WatchState.Recovering, harness.RootFor('T').Watch.State,
            "the superseded recovery's end leaves the newer recovery's state");
        Assert.IsTrue(index.TryGetRecoveryCompletionForTest(out var installed), "the newer recovery is still installed");
        Assert.AreSame(newer, installed);
        recoveries[1].Release();
        await newer.WaitAsync(Token);
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp()).WaitAsync(Token);
        Assert.AreEqual(WatchState.CaughtUp, harness.RootFor('T').Watch.State);
    }

    /// <summary>
    ///     Interleaving: a rescan and then a recovery wait for the lifecycle gate, both past every earlier check. The
    ///     rescan supersedes the recovery and fails in production, so the faulted watch and its block are still the
    ///     ones the recovery was queued for. The recovery takes the gate next and must not scan.
    /// </summary>
    [TestMethod]
    public async Task RecoveryWaitingForTheGateBehindAFailedRescan_DoesNotScan()
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var index = harness.Index;
        var recoveryQueued = new SuspensionSignal();
        index.Hooks.RecoveryBeforeLifecycleGate = _ =>
        {
            recoveryQueued.MarkCurrentWork();
            return Task.CompletedTask;
        };
        var lifecycleGate = ScanOf(index).LifecycleGate;
        await lifecycleGate.WaitAsync(Token);
        var producedBefore = harness.ProductionCount('T');
        Task<RootOperationResult> rescan;
        try
        {
            harness.FailNextProduction('T', new IOException("the rescan failed"));
            var rescanQueued = new SuspensionSignal();
            rescan = rescanQueued.MarkQueuedWork(() => index.RescanAsync(Token));
            await rescanQueued.Suspended.WaitAsync(Token);
            harness.Source.WatchFor('T').FailVolume(new IOException("the watch failed"));
            await recoveryQueued.Suspended.WaitAsync(Token);
        }
        finally
        {
            lifecycleGate.Release();
        }

        Assert.AreEqual(RootOperationOutcome.Failed, (await rescan.WaitAsync(Token)).Outcome);
        await harness.WaitForRecoveryAsync('T').WaitAsync(Token);

        Assert.AreEqual(1, harness.ProductionCount('T') - producedBefore, "only the failed rescan produced");
        Assert.AreEqual(WatchState.Faulted, harness.RootFor('T').Watch.State);
        Assert.HasCount(1, harness.Source.TargetsFor('T'), "the superseded recovery restarts no watch");
    }

    /// <summary>
    ///     Interleaving: a volume fault is delivered to its handler, and the recovery it queued starts. The recovery
    ///     inherits the execution context of the code that started it, so it sees the value the handler sets as it
    ///     returns only when it was started after the handler. A held handler therefore holds the recovery back.
    /// </summary>
    [TestMethod]
    public async Task RecoveryOfAVolumeFault_StartsOnlyAfterTheFaultHandlerReturned()
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var index = harness.Index;
        var handlerReturned = new AsyncLocal<bool>();
        index.OnWatchFault(fault =>
        {
            if (fault.Kind == WatchFaultKind.Volume)
            {
                handlerReturned.Value = true;
            }
        });
        bool? startedAfterTheHandler = null;
        index.Hooks.RecoveryBeforeLifecycleGate = _ =>
        {
            startedAfterTheHandler = handlerReturned.Value;
            return Task.CompletedTask;
        };

        harness.Source.WatchFor('T').FailVolume(new IOException("the watch failed"));
        await harness.WaitForFaultAsync(WatchFaultKind.Volume, 'T').WaitAsync(Token);
        await harness.WaitForRecoveryAsync('T').WaitAsync(Token);

        Assert.IsNotNull(startedAfterTheHandler, "the fault's recovery ran");
        Assert.IsTrue(startedAfterTheHandler.Value, "the recovery was started before the fault's handler returned");
        Assert.AreEqual(1, harness.RecoveryCount('T'));
    }

    /// <summary>
    ///     Interleaving: the last view is marked closing, the watch loses its channel and its fault settles, and only
    ///     then does disposal cancel the pump. Disposal delivers every noted event before it ends, so a fault that
    ///     was recorded would have been seen.
    /// </summary>
    [TestMethod]
    public async Task WatchFaultSettlingAfterTheLastViewBeganClosing_ReportsNothing()
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var index = harness.Index;
        var recorder = new WatchStateRecorder(index);
        var settled = harness.TrackGate();
        index.Hooks.PumpFaultSettlementWrapper = settle =>
        {
            settle();
            settled.MarkEntered();
        };
        var watch = harness.Source.WatchFor('T');
        index.Hooks.DisposedFlagSet = () =>
        {
            watch.LoseChannel(new IOException("the channel closed during disposal"));
            settled.Entered.Wait(Token);
        };

        await index.DisposeAsync().AsTask().WaitAsync(Token);

        Assert.IsTrue(settled.Entered.IsCompletedSuccessfully, "the fault reached settlement while the scan was closing");
        Assert.IsEmpty(recorder.FaultsFor('T'));
        Assert.DoesNotContain(WatchState.Faulted, recorder.StatesFor('T').Select(change => change.Watch.State));
    }

    /// <summary>
    ///     Interleaving: a rescan has published over a faulted watch and has not yet decided on the restart. The
    ///     faulted watch is still current, so its failure message stays until the replacement registers.
    /// </summary>
    [TestMethod]
    public async Task RescanPublishedOverAFaultedWatch_KeepsTheFailureMessageUntilTheReplacementRegisters()
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var index = harness.Index;
        harness.Source.WatchFor('T').LoseChannel(new IOException("the channel closed"));
        await harness.WaitForFaultAsync(WatchFaultKind.Channel, 'T').WaitAsync(Token);
        var faultedBlock = index.CurrentBlock;
        RootWatchStatus? beforeRestart = null;
        RootBlock? blockBeforeRestart = null;
        index.Hooks.BeforeRestartDecision = () =>
        {
            beforeRestart = index.Status.Watch;
            blockBeforeRestart = index.CurrentBlock;
        };

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.RescanAsync(Token).WaitAsync(Token)).Outcome);

        Assert.IsNotNull(beforeRestart);
        Assert.AreNotSame(faultedBlock, blockBeforeRestart, "the replacement was published before the restart decision");
        Assert.AreEqual(WatchState.Faulted, beforeRestart.State);
        Assert.AreEqual("the channel closed", beforeRestart.FailureMessage);
        Assert.AreEqual(WatchState.CatchingUp, index.Status.Watch.State);
        Assert.IsNull(index.Status.Watch.FailureMessage);
    }

    static FileIndex.VolumeScan ScanOf(FileIndex index) => ((FileIndex.IndexView)typeof(FileIndex)
        .GetField("_view", BindingFlags.NonPublic | BindingFlags.Instance)!
        .GetValue(index)!).Scan;
}
