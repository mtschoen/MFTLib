using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed partial class FileIndexSharedWatchTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task VolumeFault_ReachesEveryRequestingView_AndOneRecoveryRuns()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        await using var work = await fixture.OpenAsync(RootKey.FromDirectory(fixture.WorkPath), TestContext.CancellationToken);
        var probe = new VolumeFaultDiagnostics(watches, fixture.Volume, volume, source, work, TestContext);
        await volume.StartWatchingAsync(CancellationToken.None);
        await source.StartWatchingAsync(CancellationToken.None);

        watches.Watches.Single().FailVolume(new IOException("synthetic volume failure"));
        await probe.WaitForReplacementHandoutAsync(TestContext.CancellationToken);
        await probe.WaitForReplacementCatchUpAsync(TestContext.CancellationToken);

        var volumeFaults = probe.VolumeFaults.ToArray();
        var sourceFaults = probe.SourceFaults.ToArray();
        Assert.AreEqual(2, fixture.ProductionCount);
        Assert.HasCount(1, volumeFaults);
        Assert.HasCount(1, sourceFaults);
        Assert.AreEqual(WatchFaultKind.Volume, sourceFaults[0].Kind);
        Assert.AreEqual(WatchFaultKind.Volume, probe.WorkFaults.Single().Kind, "a view that requested no watch still sees the event");
    }

    [TestMethod]
    public async Task VolumeFault_ReplacementHandoutTimeout_ReportsStageAndPreHandoutState_Issue1039()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        await using var work = await fixture.OpenAsync(RootKey.FromDirectory(fixture.WorkPath), TestContext.CancellationToken);
        var probe = new VolumeFaultDiagnostics(watches, fixture.Volume, volume, source, work, TestContext);
        await volume.StartWatchingAsync(CancellationToken.None);
        await source.StartWatchingAsync(CancellationToken.None);

        var hold = new TestGate();
        watches.HoldStart(hold, observeToken: false);
        OperationCanceledException abandoned;
        try
        {
            watches.Watches.Single().FailVolume(new IOException("synthetic volume failure"));
            await hold.Entered;
            abandoned = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
                probe.WaitForReplacementHandoutAsync(new CancellationToken(canceled: true)));
        }
        finally
        {
            hold.Release();
        }

        await probe.WaitForReplacementHandoutAsync(TestContext.CancellationToken);
        await probe.WaitForReplacementCatchUpAsync(TestContext.CancellationToken);

        Assert.AreEqual(
            "Gave up waiting for 'replacement watch #2 handed out' (wait=WaitingForActivation): " +
            "faultDelivered(volume=true (1: Volume), source=true (1: Volume)), recoveryBeforeLifecycleGateReached=true, " +
            "starts=2, handouts=1, watch #2 handed out=false, " +
            "volumeWatch=CatchingUp, sourceWatch=CatchingUp, catchUp=CatchingUp (wait not started).",
            abandoned.Message);
        Assert.IsInstanceOfType<OperationCanceledException>(abandoned.InnerException);
    }

    [TestMethod]
    public async Task VolumeFault_ReplacementCatchUpTimeout_ReportsStageAndSecondHandoutState_Issue1039()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = false };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        await using var work = await fixture.OpenAsync(RootKey.FromDirectory(fixture.WorkPath), TestContext.CancellationToken);
        var probe = new VolumeFaultDiagnostics(watches, fixture.Volume, volume, source, work, TestContext);
        await volume.StartWatchingAsync(CancellationToken.None);
        await source.StartWatchingAsync(CancellationToken.None);
        await watches.WatchFor(fixture.Volume).PublishCaughtUpAsync(TestContext.CancellationToken);

        watches.Watches.Single().FailVolume(new IOException("synthetic volume failure"));
        var replacement = await probe.WaitForReplacementHandoutAsync(TestContext.CancellationToken);
        var abandoned = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            probe.WaitForReplacementCatchUpAsync(new CancellationToken(canceled: true)));
        await replacement.PublishCaughtUpAsync(TestContext.CancellationToken);
        await probe.WaitForReplacementCatchUpAsync(TestContext.CancellationToken);

        Assert.AreEqual(
            "Gave up waiting for 'replacement catch-up' (wait=WaitingForActivation): " +
            "faultDelivered(volume=true (1: Volume), source=true (1: Volume)), recoveryBeforeLifecycleGateReached=true, " +
            "starts=2, handouts=2, watch #2 handed out=true, " +
            "volumeWatch=CatchingUp, sourceWatch=CatchingUp, catchUp=CatchingUp (wait WaitingForActivation).",
            abandoned.Message);
        Assert.IsInstanceOfType<OperationCanceledException>(abandoned.InnerException);
    }

    [TestMethod]
    public async Task RescanRestartFault_ReachesEveryRequestingView()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        await volume.StartWatchingAsync(CancellationToken.None);
        await source.StartWatchingAsync(CancellationToken.None);
        var first = new List<WatchFault>();
        var second = new List<WatchFault>();
        volume.OnWatchFault(first.Add);
        source.OnWatchFault(second.Add);
        watches.StartFailure = _ => new IOException("replacement start refused");

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await volume.RescanAsync(CancellationToken.None)).Outcome);

        Assert.HasCount(1, first);
        Assert.HasCount(1, second);
        Assert.AreEqual(WatchFaultKind.RescanRestart, first[0].Kind);
        Assert.AreSame(first[0].Exception, second[0].Exception);
    }

    [TestMethod]
    public async Task Stop_OfTheLastRequesterDuringARescan_PreventsTheRestart()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        await volume.StartWatchingAsync(CancellationToken.None);
        await source.StartWatchingAsync(CancellationToken.None);
        var gate = fixture.HoldProduction();
        var rescan = volume.RescanAsync(CancellationToken.None);
        try
        {
            await gate.Entered;
            await volume.StopWatchingAsync(CancellationToken.None);
            await source.StopWatchingAsync(CancellationToken.None);
        }
        finally
        {
            gate.Release();
        }
        await rescan;
        Assert.HasCount(1, watches.Starts);
        Assert.AreEqual(WatchState.NotStarted, source.Status.Watch.State);
    }

    [TestMethod]
    public async Task WatchChanged_ReachesEveryAttachedView_InVersionOrder()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        var first = new List<long>();
        var second = new List<long>();
        volume.WatchChanged += change => first.Add(change.Watch.Version);
        source.WatchChanged += change => second.Add(change.Watch.Version);

        await volume.StartWatchingAsync(CancellationToken.None);
        await source.WaitForCatchUpAsync(CancellationToken.None);
        await volume.StopWatchingAsync(CancellationToken.None);

        Assert.AreSequenceEqual(new long[] { 1, 2, 3 }, first);
        Assert.AreSequenceEqual(first, second);
    }

    [TestMethod]
    [DataRow("ready")]
    [DataRow("stop")]
    [DataRow("cancel")]
    [DataRow("dispose")]
    public async Task SecondStart_WhileReady_ReturnsWithoutASecondWatch(string mode)
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken));
        var source = cleanup.Add(await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken));
        if (mode == "ready")
        {
            await volume.StartWatchingAsync(CancellationToken.None);
            await source.StartWatchingAsync(CancellationToken.None);

            Assert.HasCount(1, watches.Starts);
            Assert.IsTrue(volume.Status.Watch.IsRequested);
            Assert.IsTrue(source.Status.Watch.IsRequested);
            return;
        }

        var gate = new TestGate();
        watches.HoldStart(gate, observeToken: false);
        using var cancellation = new CancellationTokenSource();
        var notStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.WatchChanged += change =>
        {
            if (change.Watch.State == WatchState.NotStarted)
            {
                notStarted.TrySetResult();
            }
        };
        var first = volume.StartWatchingAsync(cancellation.Token);
        Task withdrawal;
        Task<RootOperationResult> second;
        try
        {
            await gate.Entered;
            if (mode == "stop")
            {
                withdrawal = volume.StopWatchingAsync(CancellationToken.None);
            }
            else if (mode == "cancel")
            {
                await cancellation.CancelAsync();
                withdrawal = Assert.ThrowsExactlyAsync<OperationCanceledException>(() => first);
            }
            else
            {
                withdrawal = volume.DisposeAsync().AsTask();
            }

            await notStarted.Task;
            second = source.StartWatchingAsync(CancellationToken.None);
        }
        finally
        {
            gate.Release();
        }

        await withdrawal;
        if (mode != "cancel")
        {
            Assert.AreEqual(RootOperationOutcome.Failed, (await first).Outcome);
        }

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await second).Outcome);
        Assert.HasCount(2, watches.Starts);
        Assert.HasCount(1, watches.Watches.Where(watch => watch.DisposeCount == 0));
        Assert.IsTrue(source.Status.Watch.IsRequested);
    }

    [TestMethod]
    [DataRow("alone")]
    [DataRow("sibling-after-stop")]
    [DataRow("sibling-before-stop")]
    public async Task SecondStart_AfterRestartingTheSameView_SurvivesTheOlderCallsCancellation(string mode)
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken));
        var source = cleanup.Add(await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken));
        var gate = new TestGate();
        watches.HoldStart(gate, observeToken: false);
        using var cancellation = new CancellationTokenSource();
        var first = volume.StartWatchingAsync(cancellation.Token);
        Task<RootOperationResult>? sibling = null;
        Task<RootOperationResult> stop;
        Task<RootOperationResult> second;
        try
        {
            await gate.Entered;
            if (mode == "sibling-before-stop")
            {
                sibling = source.StartWatchingAsync(CancellationToken.None);
            }

            stop = volume.StopWatchingAsync(CancellationToken.None);
            if (mode == "sibling-after-stop")
            {
                sibling = source.StartWatchingAsync(CancellationToken.None);
            }

            second = volume.StartWatchingAsync(CancellationToken.None);
            await cancellation.CancelAsync();
        }
        finally
        {
            gate.Release();
        }

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => first);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await stop).Outcome);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await second).Outcome);
        Assert.IsTrue(volume.Status.Watch.IsRequested, "the replacement request survives the older call's cleanup");
        if (sibling is not null)
        {
            Assert.AreEqual(RootOperationOutcome.Succeeded, (await sibling).Outcome);
            Assert.AreEqual(RootOperationOutcome.Succeeded, (await source.StopWatchingAsync(CancellationToken.None)).Outcome);
        }

        Assert.AreEqual(mode == "sibling-before-stop" ? 1 : 2, watches.Starts.Count);
        var live = watches.Watches.Single(watch => watch.DisposeCount == 0);
        Assert.AreNotEqual(WatchState.NotStarted, volume.Status.Watch.State);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await volume.StopWatchingAsync(CancellationToken.None)).Outcome);
        Assert.AreEqual(1, live.DisposeCount);
    }

    [TestMethod]
    public async Task Start_StoppedWhileASiblingKeepsTheStart_ReportsItsWithdrawal()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken));
        var source = cleanup.Add(await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken));
        var gate = new TestGate();
        watches.HoldStart(gate, observeToken: false);
        var first = volume.StartWatchingAsync(CancellationToken.None);
        Task<RootOperationResult> sibling;
        try
        {
            await gate.Entered;
            sibling = source.StartWatchingAsync(CancellationToken.None);
            Assert.AreEqual(RootOperationOutcome.Succeeded, (await volume.StopWatchingAsync(CancellationToken.None)).Outcome);
        }
        finally
        {
            gate.Release();
        }

        var withdrawn = await first;
        Assert.AreEqual(RootOperationOutcome.Failed, withdrawn.Outcome);
        Assert.IsInstanceOfType<OperationCanceledException>(withdrawn.Exception);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await sibling).Outcome);
        Assert.IsFalse(volume.Status.Watch.IsRequested);
        Assert.IsTrue(source.Status.Watch.IsRequested);
    }

    [TestMethod]
    public async Task NonRequestingView_ReportsTheScansStateWithIsRequestedFalse()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        await volume.StartWatchingAsync(CancellationToken.None);
        await source.WaitForCatchUpAsync(CancellationToken.None);

        Assert.AreEqual(WatchState.CaughtUp, source.Status.Watch.State);
        Assert.IsFalse(source.Status.Watch.IsRequested);
        Assert.AreEqual(volume.Status.Watch.Version, source.Status.Watch.Version);
    }

    [TestMethod]
    public async Task Stop_WithAnotherRequest_KeepsTheWatch()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        await volume.StartWatchingAsync(CancellationToken.None);
        await source.StartWatchingAsync(CancellationToken.None);
        await source.WaitForCatchUpAsync(CancellationToken.None);

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await volume.StopWatchingAsync(CancellationToken.None)).Outcome);
        Assert.AreEqual(0, watches.Watches.Single().DisposeCount);
        Assert.AreEqual(WatchState.CaughtUp, source.Status.Watch.State);
        Assert.IsFalse(volume.Status.Watch.IsRequested);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await source.StopWatchingAsync(CancellationToken.None)).Outcome);
        Assert.AreEqual(1, watches.Watches.Single().DisposeCount);
        Assert.AreEqual(WatchState.NotStarted, source.Status.Watch.State);
    }

    [TestMethod]
    public async Task Stop_OfANonRequestingView_IsNotApplicableWhileAnotherWatches()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        await volume.StartWatchingAsync(CancellationToken.None);

        Assert.AreEqual(RootOperationOutcome.NotApplicable, (await source.StopWatchingAsync(CancellationToken.None)).Outcome);
        Assert.AreEqual(0, watches.Watches.Single().DisposeCount);
    }

    [TestMethod]
    public async Task OutstandingFault_IsReturnedOncePerRequestingView()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        await using var work = await fixture.OpenAsync(RootKey.FromDirectory(fixture.WorkPath), TestContext.CancellationToken);
        await volume.StartWatchingAsync(CancellationToken.None);
        await source.StartWatchingAsync(CancellationToken.None);
        var firstFault = new TaskCompletionSource<WatchFault>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFault = new TaskCompletionSource<WatchFault>(TaskCreationOptions.RunContinuationsAsynchronously);
        var unrequestedFault = new TaskCompletionSource<WatchFault>(TaskCreationOptions.RunContinuationsAsynchronously);
        volume.OnWatchFault(fault => firstFault.TrySetResult(fault));
        source.OnWatchFault(fault => secondFault.TrySetResult(fault));
        work.OnWatchFault(fault => unrequestedFault.TrySetResult(fault));
        var failure = new IOException("synthetic channel failure");

        watches.Watches.Single().LoseChannel(failure);
        await Task.WhenAll(firstFault.Task, secondFault.Task, unrequestedFault.Task);

        Assert.AreSame(failure, (await volume.StopWatchingAsync(CancellationToken.None)).Exception);
        Assert.AreSame(failure, (await source.StopWatchingAsync(CancellationToken.None)).Exception);
        Assert.AreSame(failure, (await unrequestedFault.Task).Exception, "every attached view sees the event");
        Assert.AreEqual(RootOperationOutcome.NotApplicable, (await work.StopWatchingAsync(CancellationToken.None)).Outcome,
            "a view that never requested the watch holds no outstanding fault");
        Assert.AreEqual(RootOperationOutcome.NotApplicable, (await volume.StopWatchingAsync(CancellationToken.None)).Outcome);
        Assert.AreEqual(RootOperationOutcome.NotApplicable, (await source.StopWatchingAsync(CancellationToken.None)).Outcome);
    }

    [TestMethod]
    public async Task SubscriberFault_StaysOnTheThrowingView()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        await volume.StartWatchingAsync(CancellationToken.None);
        await source.StartWatchingAsync(CancellationToken.None);
        var ownFault = new TaskCompletionSource<WatchFault>(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherFaults = 0;
        var changes = 0;
        var failure = new InvalidOperationException("synthetic subscriber failure");
        source.Changed += _ => throw failure;
        source.OnWatchFault(fault => ownFault.TrySetResult(fault));
        volume.OnWatchFault(_ => Interlocked.Increment(ref otherFaults));
        volume.Changed += _ => Interlocked.Increment(ref changes);

        await watches.Watches.Single().Queue(new JournalBatch(
            [SharedScanFixture.Record(40, 30, "new.txt", UsnReason.FileCreate)], new UsnJournalCursor(7, 5001), []));
        Assert.AreEqual(WatchFaultKind.Subscriber, (await ownFault.Task).Kind);
        Assert.AreEqual(0, otherFaults);
        Assert.AreEqual(1, changes);
        Assert.AreSame(failure, (await source.StopWatchingAsync(CancellationToken.None)).Exception);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await volume.StopWatchingAsync(CancellationToken.None)).Outcome);
    }

}
