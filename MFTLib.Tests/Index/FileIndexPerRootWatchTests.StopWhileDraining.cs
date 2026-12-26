using System.Reflection;
using System.Runtime.CompilerServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Stops, starts and a disposal that arrive while a stopped watch is still draining (docs/watch-lifetime.md): the
///     retiring pump is held inside its apply, so its teardown cannot finish until the test releases it.
/// </summary>
public partial class FileIndexPerRootWatchTests
{
    /// <summary>
    ///     Starts the watch on <c>T</c>, parks its pump inside an apply and stops it with a cancelled token, so the stop
    ///     returns at once and the watch stays retiring until the returned gate is released.
    /// </summary>
    async Task<(ScriptedVolumeWatch Handle, TestGate Applying)> StopWhilePumpIsHeldAsync(WatchHarness harness)
    {
        var index = harness.IndexFor('T');
        await index.StartWatchingAsync(Token);
        var handle = harness.Source.WatchFor('T');
        var applying = harness.HoldFirstApply('T', Token);
        _ = handle.Queue(WatchHarness.Batch(9, "held.txt", nextUsn: 700));
        await applying.Entered.WaitAsync(Token);
        using var alreadyCancelled = new CancellationTokenSource();
        await alreadyCancelled.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => index.StopWatchingAsync(alreadyCancelled.Token));
        return (handle, applying);
    }

    /// <summary>A root whose only watch is retiring still has a watch to stop: the second stop waits for its drain.</summary>
    [TestMethod]
    public async Task Stop_WhileAnEarlierStopsWatchDrains_WaitsForThatDrainAndSucceeds()
    {
        using var harness = new WatchHarness();
        var (handle, applying) = await StopWhilePumpIsHeldAsync(harness);

        var stop = harness.IndexFor('T').StopWatchingAsync(Token);

        Assert.IsFalse(stop.IsCompleted, "the second stop waits for the retiring watch");
        applying.Release();
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await stop.WaitAsync(Token)).Outcome);
        Assert.AreEqual(1, handle.DisposeCount);
        Assert.AreEqual(RootOperationOutcome.NotApplicable,
            (await harness.IndexFor('T').StopWatchingAsync(Token)).Outcome, "nothing is left to stop once it drained");
    }

    /// <summary>
    ///     The loser of two racing stops passed the public admission check while the winner still had a watch to stop,
    ///     then reached the locked decision after the winner's drain finished. No seam can force that interleaving, so
    ///     the decision is called directly on a root whose watch is already gone: it reports that nothing was stopped
    ///     instead of failing.
    /// </summary>
    [TestMethod]
    public async Task Stop_TheLockedDecisionFindsNoWatch_ReportsNothingStopped()
    {
        using var harness = new WatchHarness();
        var index = harness.IndexFor('T');
        await index.StartWatchingAsync(Token);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.StopWatchingAsync(Token)).Outcome);
        var view = (FileIndex.IndexView)typeof(FileIndex)
            .GetField("_view", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(index)!;

        var stopped = await view.Scan.StopRootWatchingAsync(view, Token);

        Assert.IsFalse(stopped);
    }

    /// <summary>
    ///     A start that waits for a retiring watch's drain is withdrawn by a stop before it registers: it ends cancelled
    ///     and starts nothing, even when a later start requests the watch again. The later start makes the one source
    ///     start, so a refusal from the source reaches it as Failed and is not retried by the withdrawn start.
    /// </summary>
    [TestMethod]
    [DataRow(false, DisplayName = "no request remains")]
    [DataRow(true, DisplayName = "a later start requests again")]
    public async Task Start_WithdrawnWhileItWaitsForADrain_EndsCancelledBeforeRegistration(bool requestedAgain)
    {
        using var harness = new WatchHarness();
        var index = harness.IndexFor('T');
        var (_, applying) = await StopWhilePumpIsHeldAsync(harness);
        var withdrawn = index.StartWatchingAsync(Token);
        var stop = index.StopWatchingAsync(Token);
        var refusal = new IOException("the watch source refused the start");
        if (requestedAgain)
        {
            harness.Source.FailNextStartFor(new VolumeKey('T'), refusal);
        }

        var later = requestedAgain ? index.StartWatchingAsync(Token) : null;

        applying.Release();

        var withdrawnResult = await withdrawn.WaitAsync(Token);
        Assert.AreEqual(RootOperationOutcome.Failed, withdrawnResult.Outcome);
        Assert.IsInstanceOfType<OperationCanceledException>(withdrawnResult.Exception);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await stop.WaitAsync(Token)).Outcome);
        if (later is null)
        {
            Assert.HasCount(1, harness.Source.TargetsFor(new VolumeKey('T')), "the withdrawn start never reached the source");
            Assert.IsFalse(index.Status.Watch.IsRequested);
            Assert.AreEqual(WatchState.NotStarted, index.Status.Watch.State);
            return;
        }

        var laterResult = await later.WaitAsync(Token);
        Assert.AreEqual(RootOperationOutcome.Failed, laterResult.Outcome);
        Assert.AreSame(refusal, laterResult.Exception);
        Assert.HasCount(2, harness.Source.TargetsFor(new VolumeKey('T')), "only the later start reached the source");
        Assert.IsTrue(index.Status.Watch.IsRequested, "a failed start retains its request");
    }

    /// <summary>Disposal waits for a stopped watch that is still draining, and its handle is disposed once.</summary>
    [TestMethod]
    public async Task Dispose_WhileAStoppedWatchDrains_WaitsForThatDrain()
    {
        using var harness = new WatchHarness();
        var (handle, applying) = await StopWhilePumpIsHeldAsync(harness);

        var disposal = harness.IndexFor('T').DisposeAsync().AsTask();

        Assert.IsFalse(disposal.IsCompleted, "disposal waits for the retiring watch");
        applying.Release();
        await disposal.WaitAsync(Token);
        Assert.AreEqual(1, handle.DisposeCount);
        Assert.IsEmpty(harness.Changes, "the retiring pump's batch never reached the block");
    }

    /// <summary>
    ///     A batch that reaches the write gate after a stop retired its watch, but before the stop cancelled the pump,
    ///     is dropped: the retired watch's records never reach the block. The stop's state-change delivery, which runs
    ///     between the two, lets the held batch through and waits for the pump to finish with it.
    /// </summary>
    [TestMethod]
    public async Task ABatchThatReachesTheWriteGateAfterItsWatchRetired_IsDropped()
    {
        using var harness = new WatchHarness();
        var index = harness.IndexFor('T');
        await index.StartWatchingAsync(Token);
        var generationBefore = harness.BlockFor('T').Header.Generation;
        var applying = harness.HoldFirstApply('T', Token);
        var consumed = harness.Source.WatchFor('T').Queue(WatchHarness.Batch(9, "held.txt", nextUsn: 700));
        await applying.Entered.WaitAsync(Token);
        // 0 before the stop, 1 once it is called, 2 once its state-change delivery let the batch through.
        var stopping = new StrongBox<int>();
        index.WatchStateChanged += _ =>
        {
            if (Interlocked.CompareExchange(ref stopping.Value, 2, 1) == 1)
            {
                applying.Release();
                consumed.Wait(Token);
            }
        };

        Volatile.Write(ref stopping.Value, 1);
        var stop = await index.StopWatchingAsync(Token);

        Assert.AreEqual(RootOperationOutcome.Succeeded, stop.Outcome);
        Assert.AreEqual(2, Volatile.Read(ref stopping.Value), "the batch was let through while the stop was under way");
        Assert.IsTrue(consumed.IsCompletedSuccessfully, "the pump finished with the batch before the stop cancelled it");
        var header = harness.BlockFor('T').Header;
        Assert.AreEqual(generationBefore, header.Generation, "the retired watch's batch never reached the block");
        Assert.AreEqual(WatchHarness.NextUsn, header.UsnNextUsn);
        Assert.IsEmpty(harness.Changes);
    }
}
