using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     <see cref="FileIndexTestAccess.WaitForWatchCondition" />: a synchronous handler waits for state the
///     watch pump records, including while the pump's own delivery of that state is held behind the handler.
/// </summary>
[TestClass]
public class FileIndexWatchConditionTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public void WaitForWatchCondition_ReturnsAtOnceWhenTheConditionAlreadyHolds()
    {
        using var harness = new WatchHarness();
        var evaluations = 0;

        FileIndexTestAccess.WaitForWatchCondition(harness.Index, () => ++evaluations > 0,
            new CancellationToken(canceled: true));

        Assert.AreEqual(1, evaluations, "No pump step was awaited for a condition that already held.");
    }

    [TestMethod]
    public void WaitForWatchCondition_ThrowsWhenCancelledBeforeTheConditionHolds()
    {
        using var harness = new WatchHarness();

        Assert.ThrowsExactly<OperationCanceledException>(() =>
            FileIndexTestAccess.WaitForWatchCondition(harness.Index, () => false,
                new CancellationToken(canceled: true)));
    }

    [TestMethod]
    public async Task WaitForWatchCondition_EndsAPendingWaitWhenItsTokenIsCancelled()
    {
        using var harness = new WatchHarness();
        using var cancellation = new CancellationTokenSource();
        var evaluated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var index = harness.Index;
        var waitToken = cancellation.Token;

        var waiting = Task.Run(() => FileIndexTestAccess.WaitForWatchCondition(index, () =>
        {
            evaluated.TrySetResult();
            return false;
        }, waitToken), Token);
        await evaluated.Task.WaitAsync(Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => waiting);
    }

    [TestMethod]
    public async Task WaitForWatchCondition_SeesAnAppliedBatchWhileItsChangedDeliveryIsHeld()
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var index = harness.IndexFor('T');
        var delivery = harness.TrackGate();
        var deliveryFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        index.Changed += _ =>
        {
            delivery.MarkEntered();
            delivery.WaitForRelease(Token);
            deliveryFinished.TrySetResult();
        };

        var watch = harness.Source.WatchFor('T');
        var callerThreadId = Environment.CurrentManagedThreadId;
        var firstFalseObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = Task.Run(async () =>
        {
            await firstFalseObserved.Task.WaitAsync(Token);
            var consumed = watch.Queue(WatchHarness.Batch(recordNumber: 9, "one.txt"));
            await consumed.WaitAsync(Token);
        }, Token);
        var evaluationThreadIds = new List<int>();

        FileIndexTestAccess.WaitForWatchCondition(index, () =>
        {
            evaluationThreadIds.Add(Environment.CurrentManagedThreadId);
            var found = index.Search(new SearchQuery("one.txt", NameMatchMode.Exact), Token).Count == 1;
            if (!found)
            {
                firstFalseObserved.TrySetResult();
            }

            return found;
        }, Token);

        Assert.IsTrue(evaluationThreadIds.Count >= 2,
            "The first evaluation observed false before the batch was queued, and a later evaluation observed true after the pulse.");
        Assert.IsTrue(evaluationThreadIds.All(id => id == callerThreadId),
            "Every predicate evaluation, including after the pump pulse, ran on the caller thread.");
        Assert.IsFalse(deliveryFinished.Task.IsCompleted, "The batch's Changed delivery is still held.");
        delivery.Release();
        await deliveryFinished.Task.WaitAsync(Token);
        await queued.WaitAsync(Token);
    }

    [TestMethod]
    public async Task WaitForWatchCondition_SeesARecordedFaultWhileItsStateDeliveryIsHeld()
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var index = harness.IndexFor('T');
        var recovery = harness.HoldNextProduction('T');
        var delivery = harness.TrackGate();
        var deliveryFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        index.WatchStateChanged += change =>
        {
            if (change.Watch.State is not (WatchState.Faulted or WatchState.Recovering))
            {
                return;
            }

            delivery.MarkEntered();
            delivery.WaitForRelease(Token);
            deliveryFinished.TrySetResult();
        };

        harness.Source.WatchFor('T').FailVolume(new IOException("T's journal failed"));
        FileIndexTestAccess.WaitForWatchCondition(index,
            () => index.Status.Watch.State == WatchState.Recovering, Token);

        Assert.IsFalse(deliveryFinished.Task.IsCompleted, "The fault's state delivery is still held.");
        delivery.Release();
        await deliveryFinished.Task.WaitAsync(Token);
        await recovery.Entered.WaitAsync(Token);
    }

    [TestMethod]
    public async Task WaitForWatchCondition_SeesStateASubscriberRecordedOnceTheFaultIsDelivered()
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var index = harness.IndexFor('T');
        var recovery = harness.HoldNextProduction('T');
        var subscriberState = (int)WatchState.NotStarted;
        index.WatchStateChanged += change => Volatile.Write(ref subscriberState, (int)change.Watch.State);

        harness.Source.WatchFor('T').FailVolume(new IOException("T's journal failed"));
        FileIndexTestAccess.WaitForWatchCondition(index,
            () => (WatchState)Volatile.Read(ref subscriberState) == WatchState.Recovering, Token);

        await recovery.Entered.WaitAsync(Token);
        Assert.AreEqual(WatchState.Recovering, index.Status.Watch.State,
            "The held recovery scan, not a later pump step, is what the root is waiting on.");
    }

    [TestMethod]
    public async Task WaitForWatchCondition_SeesStateASubscriberRecordedOnceTheCaughtUpMarkerIsDelivered()
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var index = harness.IndexFor('T');
        var subscriberState = (int)WatchState.NotStarted;
        index.WatchStateChanged += change => Volatile.Write(ref subscriberState, (int)change.Watch.State);

        _ = harness.Source.WatchFor('T').QueueCaughtUp();
        FileIndexTestAccess.WaitForWatchCondition(index,
            () => (WatchState)Volatile.Read(ref subscriberState) == WatchState.CaughtUp, Token);

        Assert.AreEqual(WatchState.CaughtUp, index.Status.Watch.State);
    }
}
