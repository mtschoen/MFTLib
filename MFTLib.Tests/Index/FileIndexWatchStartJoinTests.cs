using System.Reflection;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A start joins a pending attempt only until that attempt is decided. An attempt whose watch is running is
///     parked before it reports to its caller, the watch faults, and a start made then runs an attempt of its own.
///     The attempt is parked by holding the view's delivery lock, so its delivery contends and stops at the
///     contention hook with the lifecycle gate held; no clock.
/// </summary>
[TestClass]
public sealed class FileIndexWatchStartJoinTests
{
    public TestContext TestContext { get; set; } = null!;
    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task Start_AfterTheAttemptItCouldJoinPublishedAndFaulted_RunsItsOwnAttempt()
    {
        using var harness = new WatchHarness('T');
        var recorder = new WatchStateRecorder(harness.Index);
        var starting = harness.TrackGate();
        harness.Source.HoldStartFor('T', starting);
        var first = harness.Index.StartWatchingAsync(Token);
        await starting.Entered.WaitAsync(Token);

        var parked = await ParkDecidedAttemptAsync(harness, starting.Release);

        await AssertStartAfterTheFaultRestartsAsync(harness, recorder, first, parked);
    }

    [TestMethod]
    public async Task Start_AfterTheAttemptItCouldJoinFoundARunningWatchThatFaulted_RunsItsOwnAttempt()
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var recorder = new WatchStateRecorder(harness.Index);
        harness.Source.WatchFor('T').LoseChannel(new IOException("the first channel closed"));
        await recorder.WaitForFaultAsync(WatchFaultKind.Channel, 'T').WaitAsync(Token);
        var production = harness.HoldNextProduction('T');
        var rescan = harness.Index.RescanAsync(Token);
        await production.Entered.WaitAsync(Token);

        // The lifecycle gate goes from the rescan to this test, then to the start, which finds the watch the
        // rescan restarted.
        var lifecycleGate = ViewOf(harness.Index).Scan.LifecycleGate;
        var gateTaken = lifecycleGate.WaitAsync(Token);
        var first = harness.Index.StartWatchingAsync(Token);
        production.Release();
        await gateTaken;
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await rescan.WaitAsync(Token)).Outcome);

        var parked = await ParkDecidedAttemptAsync(harness, () => lifecycleGate.Release());

        await AssertStartAfterTheFaultRestartsAsync(harness, recorder, first, parked);
    }

    /// <summary>
    ///     Holds the view's delivery lock, lets the attempt go on, and returns the gate that keeps it parked in its
    ///     contended delivery once the lock is free again.
    /// </summary>
    async Task<TestGate> ParkDecidedAttemptAsync(WatchHarness harness, Action letTheAttemptRun)
    {
        var parked = harness.TrackGate();
        var contentions = 0;
        harness.Index.Hooks.WatchStateDeliveryContended = () =>
        {
            if (Interlocked.Increment(ref contentions) == 1)
            {
                parked.MarkEntered();
                parked.WaitForRelease(Token);
            }
        };
        var view = ViewOf(harness.Index);
        var deliveryLock = (Lock)typeof(FileIndex.IndexView)
            .GetProperty("DeliveryLock", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(view)!;
        var delivering = harness.TrackGate();
        var delivery = Task.Run(() =>
        {
            lock (deliveryLock)
            {
                delivering.MarkEntered();
                delivering.WaitForRelease(Token);
            }
        }, Token);
        await delivering.Entered.WaitAsync(Token);
        letTheAttemptRun();
        await parked.Entered.WaitAsync(Token);
        delivering.Release();
        await delivery;
        return parked;
    }

    async Task AssertStartAfterTheFaultRestartsAsync(WatchHarness harness, WatchStateRecorder recorder,
        Task<RootOperationResult> first, TestGate parked)
    {
        var startsBefore = harness.Source.Starts.Count;
        var versionBefore = harness.RootFor('T').Watch.StateVersion;
        harness.Source.WatchFor('T').LoseChannel(new IOException("the running channel closed"));
        await recorder.WaitForStateAsync('T', change =>
            change.Watch.State == WatchState.Faulted && change.Watch.StateVersion > versionBefore).WaitAsync(Token);
        Assert.IsFalse(first.IsCompleted, "the attempt has not reported to its caller yet");

        var second = harness.Index.StartWatchingAsync(Token);
        parked.Release();

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await first.WaitAsync(Token)).Outcome,
            "the first call reports the readiness its attempt reached");
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await second.WaitAsync(Token)).Outcome);
        Assert.AreEqual(startsBefore + 1, harness.Source.Starts.Count, "the later start ran its own attempt");
        Assert.AreEqual(WatchState.CatchingUp, harness.RootFor('T').Watch.State);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await harness.Index.StopWatchingAsync(Token)).Outcome);
    }

    static FileIndex.IndexView ViewOf(FileIndex index) => (FileIndex.IndexView)typeof(FileIndex)
        .GetField("_view", BindingFlags.NonPublic | BindingFlags.Instance)!
        .GetValue(index)!;
}
