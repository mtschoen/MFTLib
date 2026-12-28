using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public class FileIndexWatchCatchUpTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task RootFailure_FaultsTheRootsCatchUp()
    {
        using var harness = new WatchHarness();
        harness.HoldEveryRecovery();
        await harness.IndexFor('T').StartWatchingAsync(Token);

        harness.Source.WatchFor('T').FailVolume(new IOException("journal wrapped"));
        await harness.WaitForFaultAsync(WatchFaultKind.Volume, 'T');

        Assert.AreEqual(WatchState.Recovering, harness.RootFor('T').Watch.State);
    }

    [TestMethod]
    public async Task StopWatchingAsync_ResetsCatchUpToNotStarted()
    {
        using var harness = new WatchHarness();
        await harness.IndexFor('T').StartWatchingAsync(Token);
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());

        await harness.IndexFor('T').StopWatchingAsync(Token);

        Assert.AreEqual(WatchState.NotStarted, harness.RootFor('T').Watch.State);
    }

    [TestMethod]
    public async Task RescanAsync_ReArmResetsTheRootToCatchingUp()
    {
        using var harness = new WatchHarness('T', 'U');
        await harness.IndexFor('T').StartWatchingAsync(Token);
        await harness.IndexFor('U').StartWatchingAsync(Token);
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());
        Assert.AreEqual(WatchState.CaughtUp, harness.RootFor('T').Watch.State);

        harness.SetNextProducedCursor('T', journalIdentifier: 13, nextUsn: 9000);
        await harness.IndexFor('T').RescanAsync(Token);

        Assert.AreEqual(WatchState.CatchingUp, harness.RootFor('T').Watch.State);
        Assert.AreEqual(WatchState.CatchingUp, harness.RootFor('U').Watch.State);
    }

    [TestMethod]
    public async Task CatchUpFraction_BelongsToTheCurrentWatchAcrossRescanAndStop()
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var index = harness.Index;
        var changes = new List<WatchChange>();
        index.WatchChanged += changes.Add;
        var original = harness.Source.WatchFor('T');
        await original.Queue(new VolumeCatchUpProgress(0.5)).WaitAsync(Token);
        Assert.AreEqual(0.5, index.Status.Watch.CatchUpFraction);
        var progressVersion = index.Status.Watch.Version;

        await original.Queue(new VolumeCatchUpProgress(0.5)).WaitAsync(Token);
        await original.Queue(new VolumeCatchUpProgress(0.25)).WaitAsync(Token);
        await original.Queue(new VolumeCatchUpProgress(double.NaN)).WaitAsync(Token);
        Assert.AreEqual(progressVersion, index.Status.Watch.Version);

        harness.FailNextProduction('T', new IOException("production failed"));
        await RootResultAssertions.FailureAsync<InvalidOperationException>(() => index.RescanAsync(Token));
        Assert.AreEqual(0.5, index.Status.Watch.CatchUpFraction);
        Assert.AreEqual(progressVersion, index.Status.Watch.Version);

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.RescanAsync(Token)).Outcome);
        var replacement = index.Status.Watch;
        Assert.AreEqual(WatchState.CatchingUp, replacement.State);
        Assert.IsNull(replacement.CatchUpFraction);
        Assert.AreEqual(progressVersion + 1, replacement.Version);
        Assert.AreEqual(replacement, changes[^1].Watch);

        await harness.Source.WatchFor('T').Queue(new VolumeCatchUpProgress(0.25)).WaitAsync(Token);
        Assert.AreEqual(0.25, index.Status.Watch.CatchUpFraction);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.StopWatchingAsync(Token)).Outcome);
        Assert.IsNull(index.Status.Watch.CatchUpFraction);
        Assert.IsNull(changes[^1].Watch.CatchUpFraction);

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.StartWatchingAsync(Token)).Outcome);
        Assert.AreEqual(WatchState.CatchingUp, index.Status.Watch.State);
        Assert.IsNull(index.Status.Watch.CatchUpFraction);
    }

    [TestMethod]
    public async Task WaitForCatchUpAsync_CompletesOnlyAfterTheBacklogIsApplied()
    {
        using var harness = new WatchHarness();
        await harness.IndexFor('T').StartWatchingAsync(Token);
        var handle = harness.Source.WatchFor('T');

        var wait = harness.IndexFor('T').WaitForCatchUpAsync(Token);
        await handle.Queue(WatchHarness.Batch(recordNumber: 9, "new.txt"));
        Assert.IsFalse(wait.IsCompleted);

        await handle.Queue(new VolumeCaughtUp());
        await wait.WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task WaitForCatchUpAsync_CompletesImmediatelyWhenAlreadyCaughtUp()
    {
        using var harness = new WatchHarness();
        await harness.IndexFor('T').StartWatchingAsync(Token);
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());

        var wait = harness.IndexFor('T').WaitForCatchUpAsync(Token);

        Assert.IsTrue(wait.IsCompleted);
    }

    [TestMethod]
    public async Task WaitForCatchUpAsync_ReportsFailureWhenTheRootsWatchFaults()
    {
        using var harness = new WatchHarness();
        await harness.IndexFor('T').StartWatchingAsync(Token);
        var watchFailure = new IOException("journal wrapped");
        var wait = harness.IndexFor('T').WaitForCatchUpAsync(Token);

        harness.Source.WatchFor('T').FailVolume(watchFailure);

        var failure = await RootResultAssertions.FailureAsync<VolumeWatchFaultException>(() => wait);
        Assert.AreSame(watchFailure, failure.InnerException);
    }

    [TestMethod]
    public async Task WaitForCatchUpAsync_OnAnAlreadyFaultedRoot_ReturnsFailedResult()
    {
        using var harness = new WatchHarness();
        harness.HoldEveryRecovery();
        await harness.IndexFor('T').StartWatchingAsync(Token);
        var watchFailure = new IOException("journal wrapped");
        harness.Source.WatchFor('T').FailVolume(watchFailure);
        await harness.WaitForFaultAsync(WatchFaultKind.Volume, 'T');

        var wait = harness.IndexFor('T').WaitForCatchUpAsync(Token);

        var failure = await RootResultAssertions.FailureAsync<VolumeWatchFaultException>(() => wait);
        Assert.AreSame(watchFailure, failure.InnerException);
    }

    [TestMethod]
    public async Task WaitForCatchUpAsync_AfterARescanReArm_CompletesAfterTheReArmedCatchUp()
    {
        using var harness = new WatchHarness();
        await harness.IndexFor('T').StartWatchingAsync(Token);
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());

        harness.SetNextProducedCursor('T', journalIdentifier: 13, nextUsn: 9000);
        await harness.IndexFor('T').RescanAsync(Token);
        var wait = harness.IndexFor('T').WaitForCatchUpAsync(Token);
        Assert.IsFalse(wait.IsCompleted);

        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());
        await wait.WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task WaitForCatchUpAsync_PendingAcrossARescanReArm_IsCancelledWithTheSupersededArm()
    {
        using var harness = new WatchHarness();
        await harness.IndexFor('T').StartWatchingAsync(Token);
        var wait = harness.IndexFor('T').WaitForCatchUpAsync(Token);

        await harness.IndexFor('T').RescanAsync(Token);

        await RootResultAssertions.FailureAsync<TaskCanceledException>(() => wait);
    }

    [TestMethod]
    public async Task WaitForCatchUpAsync_DisposingTheIndexCancelsAPendingWait()
    {
        var harness = new WatchHarness();
        await harness.IndexFor('T').StartWatchingAsync(Token);
        var wait = harness.IndexFor('T').WaitForCatchUpAsync(Token);

        await harness.Index.DisposeAsync();

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => wait);
        harness.Dispose();
    }

    [TestMethod]
    public async Task WaitForCatchUpAsync_CallerCancellationEndsTheWaitButNotTheCatchUp()
    {
        using var harness = new WatchHarness();
        await harness.IndexFor('T').StartWatchingAsync(Token);
        using var caller = new CancellationTokenSource();
        var wait = harness.IndexFor('T').WaitForCatchUpAsync(caller.Token);

        await caller.CancelAsync();

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => wait);
        Assert.AreEqual(WatchState.CatchingUp, harness.RootFor('T').Watch.State);

        var replacementWait = harness.IndexFor('T').WaitForCatchUpAsync(Token);
        Assert.IsFalse(replacementWait.IsCompleted, "the replacement wait remains pending until the root catches up");
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());
        await replacementWait.WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task WaitForCatchUpAsync_ReportsNotApplicableWhenTheRootIsNotWatched()
    {
        using var harness = new WatchHarness();

        await RootResultAssertions.NotApplicableAsync(
            () => harness.IndexFor('T').WaitForCatchUpAsync(Token));
    }

    [TestMethod]
    public async Task WaitForCatchUpAsync_ChannelLoss_SettlesPendingWaitWithFailedResult()
    {
        using var harness = new WatchHarness();
        await harness.IndexFor('T').StartWatchingAsync(Token);
        var wait = harness.IndexFor('T').WaitForCatchUpAsync(Token);

        var channelFailure = new IOException("stream died");
        harness.Source.WatchFor('T').LoseChannel(channelFailure);

        var failure = await RootResultAssertions.FailureAsync<IOException>(() => wait);
        Assert.AreSame(channelFailure, failure);
    }

    [TestMethod]
    public async Task WaitForCatchUpAsync_RootFaultsAfterCatchUp_ReturnsFailedResult()
    {
        using var harness = new WatchHarness();
        harness.HoldEveryRecovery();
        await harness.IndexFor('T').StartWatchingAsync(Token);
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());

        var caughtUpWait = harness.IndexFor('T').WaitForCatchUpAsync(Token);
        Assert.IsTrue(caughtUpWait.IsCompletedSuccessfully);

        var watchFailure = new IOException("journal wrapped");
        harness.Source.WatchFor('T').FailVolume(watchFailure);
        await harness.WaitForFaultAsync(WatchFaultKind.Volume, 'T');

        var singleWait = harness.IndexFor('T').WaitForCatchUpAsync(Token);
        var failure = await RootResultAssertions.FailureAsync<VolumeWatchFaultException>(() => singleWait);
        Assert.AreSame(watchFailure, failure.InnerException);
    }

    [TestMethod]
    public async Task RootCaughtUpItem_Repeated_LeavesTheRootCaughtUpWithoutAFault()
    {
        using var harness = new WatchHarness();
        await harness.IndexFor('T').StartWatchingAsync(Token);
        var handle = harness.Source.WatchFor('T');
        await handle.Queue(new VolumeCaughtUp());

        await handle.Queue(new VolumeCaughtUp());

        Assert.AreEqual(WatchState.CaughtUp, harness.RootFor('T').Watch.State);
        Assert.IsEmpty(harness.Faults);
        await harness.IndexFor('T').WaitForCatchUpAsync(Token).WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task WaitForCatchUpAsync_TokenAlreadyCancelled_ReturnsACancelledTaskAndLeavesTheWatch()
    {
        using var harness = new WatchHarness();
        await harness.IndexFor('T').StartWatchingAsync(Token);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var wait = harness.IndexFor('T').WaitForCatchUpAsync(cancellation.Token);

        Assert.IsTrue(wait.IsCanceled);
        Assert.AreEqual(WatchState.CatchingUp, harness.RootFor('T').Watch.State);
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());
        Assert.AreEqual(WatchState.CaughtUp, harness.RootFor('T').Watch.State);
    }
}
