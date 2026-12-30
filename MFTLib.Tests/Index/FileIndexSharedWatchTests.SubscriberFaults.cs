using System.Collections.Concurrent;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

public sealed partial class FileIndexSharedWatchTests
{
    [TestMethod]
    public async Task SubscriberFault_BeforeTheViewRequestsTheWatch_IsNotReturnedByItsLaterStop_Issue1774()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var requester = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var passive = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        await requester.StartWatchingAsync(CancellationToken.None);
        var requesterFaults = new ConcurrentQueue<WatchFault>();
        var passiveFaults = new ConcurrentQueue<WatchFault>();
        requester.OnWatchFault(requesterFaults.Enqueue);
        passive.OnWatchFault(passiveFaults.Enqueue);
        var failure = new InvalidOperationException("synthetic passive subscriber failure");
        void FailSubscriber(FileChange _) => throw failure;
        passive.Changed += FailSubscriber;

        await watches.Watches.Single().Queue(CreationBatch(40, 5001));
        passive.Changed -= FailSubscriber;
        Assert.AreSame(failure, passiveFaults.Single().Exception, "the throwing view still hears its own fault");

        await passive.StartWatchingAsync(CancellationToken.None);
        var stopped = await passive.StopWatchingAsync(CancellationToken.None);

        Assert.AreEqual(RootOperationOutcome.Succeeded, stopped.Outcome);
        Assert.IsNull(stopped.Exception);
        Assert.IsTrue(requester.Status.Watch.IsRequested);
        Assert.IsFalse(passive.Status.Watch.IsRequested);
        Assert.HasCount(1, passiveFaults);
        Assert.IsEmpty(requesterFaults);
        Assert.HasCount(1, watches.Watches, "the passive view joined the running watch");
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await requester.StopWatchingAsync(CancellationToken.None)).Outcome);
    }

    [TestMethod]
    public async Task SubscriberFaultsDuringTheLastStopsDrain_AreReturnedOnlyToTheViewThatWithdrew_Issue1774()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var requester = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var passive = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        await requester.StartWatchingAsync(CancellationToken.None);
        var requesterFailure = new InvalidOperationException("synthetic requester failure");
        var passiveFailure = new InvalidOperationException("synthetic passive subscriber failure");
        var passiveFaults = new ConcurrentQueue<WatchFault>();
        requester.Changed += _ => throw requesterFailure;
        passive.Changed += _ => throw passiveFailure;
        passive.OnWatchFault(passiveFaults.Enqueue);
        var delivery = new TestGate();
        requester.Hooks.BeforeWatchChanged = () =>
        {
            delivery.MarkEntered();
            delivery.WaitForRelease(TestContext.CancellationToken);
        };

        Task<RootOperationResult> requesterStop;
        Task<RootOperationResult> passiveStop;
        try
        {
            _ = watches.Watches.Single().Queue(CreationBatch(40, 5001));
            await delivery.Entered.WaitAsync(TestContext.CancellationToken);
            requesterStop = requester.StopWatchingAsync(CancellationToken.None);
            // A stop on a view that never requested waits for the retiring watch without inheriting its handoff.
            passiveStop = passive.StopWatchingAsync(CancellationToken.None);
        }
        finally
        {
            delivery.Release();
        }

        Assert.AreSame(requesterFailure, (await requesterStop).Exception);
        var passiveResult = await passiveStop;
        Assert.AreEqual(RootOperationOutcome.Succeeded, passiveResult.Outcome);
        Assert.IsNull(passiveResult.Exception);
        Assert.AreSame(passiveFailure, passiveFaults.Single().Exception);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SubscriberFault_RaisedAgainAfterJoiningTheSameWatch_IsReturnedByThatRequestsStop_Issue1774(bool requestedBefore)
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var sibling = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var thrower = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        await sibling.StartWatchingAsync(CancellationToken.None);
        var earlier = new InvalidOperationException("synthetic failure before the join");
        var later = new InvalidOperationException("synthetic failure after the join");
        var failures = new ConcurrentQueue<Exception>([earlier, later]);
        var faults = new ConcurrentQueue<WatchFault>();
        thrower.OnWatchFault(faults.Enqueue);
        thrower.Changed += _ => ThrowNext(failures);
        if (requestedBefore)
        {
            await thrower.StartWatchingAsync(CancellationToken.None);
        }

        await watches.Watches.Single().Queue(CreationBatch(40, 5001));
        if (requestedBefore)
        {
            Assert.AreSame(earlier, (await thrower.StopWatchingAsync(CancellationToken.None)).Exception);
        }

        await thrower.StartWatchingAsync(CancellationToken.None);
        await watches.Watches.Single().Queue(CreationBatch(41, 5002));
        var stopped = await thrower.StopWatchingAsync(CancellationToken.None);

        Assert.AreEqual(RootOperationOutcome.Failed, stopped.Outcome);
        Assert.AreSame(later, stopped.Exception);
        Assert.AreSame(earlier, faults.Single().Exception, "the event is still announced once per watch generation");
        await thrower.StartWatchingAsync(CancellationToken.None);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await thrower.StopWatchingAsync(CancellationToken.None)).Outcome,
            "the stop consumed the fault");
        Assert.HasCount(1, watches.Watches, "every request joined the same watch");
        await sibling.StopWatchingAsync(CancellationToken.None);
    }

    [TestMethod]
    public async Task SubscriberFaultsAroundTheLastStop_AreReturnedOnceAndLeaveNoneOutstanding_Issue1774()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var requester = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await requester.StartWatchingAsync(CancellationToken.None);
        var firstFailure = new InvalidOperationException("synthetic failure before the stop");
        var failures = new ConcurrentQueue<Exception>(
            [firstFailure, new InvalidOperationException("synthetic failure during the drain")]);
        requester.Changed += _ => ThrowNext(failures);
        await watches.Watches.Single().Queue(CreationBatch(40, 5001));
        var delivery = new TestGate();
        requester.Hooks.BeforeWatchChanged = () =>
        {
            delivery.MarkEntered();
            delivery.WaitForRelease(TestContext.CancellationToken);
        };

        Task<RootOperationResult> stopping;
        Task<RootOperationResult> overlapping;
        try
        {
            _ = watches.Watches.Single().Queue(CreationBatch(41, 5002));
            await delivery.Entered.WaitAsync(TestContext.CancellationToken);
            stopping = requester.StopWatchingAsync(CancellationToken.None);
            overlapping = requester.StopWatchingAsync(CancellationToken.None);
        }
        finally
        {
            delivery.Release();
        }

        Assert.AreSame(firstFailure, (await stopping).Exception);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await overlapping).Outcome, "the watch's faults are returned once");
        Assert.IsEmpty(failures, "the handler threw again during the drain");
        await requester.StartWatchingAsync(CancellationToken.None);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await requester.StopWatchingAsync(CancellationToken.None)).Outcome);
    }

    static void ThrowNext(ConcurrentQueue<Exception> failures)
    {
        if (failures.TryDequeue(out var failure))
        {
            throw failure;
        }
    }

    static JournalBatch CreationBatch(ulong row, long nextUsn) =>
        new([SharedScanFixture.Record(row, 30, $"new{row}.txt", UsnReason.FileCreate)], new UsnJournalCursor(7, nextUsn), []);
}
