using System.Reflection;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     The scan's request map is the one store of watch-request membership, and the request object it holds is
///     what a start's cancellation cleanup compares: a request replaced on the same view is left alone, while a
///     request already withdrawn still settles through the withdrawal's drain. Starts are held at the scripted
///     source with <see cref="TestGate" />s; no clock.
/// </summary>
[TestClass]
public sealed class FileIndexWatchRequestIdentityTests
{
    public TestContext TestContext { get; set; } = null!;
    [TestMethod]
    [DataRow("replaced")]
    [DataRow("withdrawn")]
    public async Task CancelledStart_LeavesAReplacementAtOnce_AndAWithdrawnRequestSettlesAfterItsDrain(string mode)
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume, CancellationToken.None));
        var gate = new TestGate();
        watches.HoldStart(gate, observeToken: false);
        using var cancellation = new CancellationTokenSource();
        var first = volume.StartWatchingAsync(cancellation.Token);
        var handlesWhenTheCancelledCallEnded = first.ContinueWith(
            _ => watches.Watches.Select(watch => watch.DisposeCount).ToArray(),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        Task<RootOperationResult> stop;
        Task<RootOperationResult>? replacement = null;
        try
        {
            await gate.Entered;
            stop = volume.StopWatchingAsync(CancellationToken.None);
            if (mode == "replaced")
            {
                replacement = volume.StartWatchingAsync(CancellationToken.None);
            }

            await cancellation.CancelAsync();
            if (mode == "replaced")
            {
                // The view's request is the replacement's, so the older call withdraws nothing and does not wait.
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => first);
                Assert.IsEmpty(await handlesWhenTheCancelledCallEnded,
                    "the replaced call returned while the source was still held");
            }
        }
        finally
        {
            gate.Release();
        }

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => first);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await stop).Outcome);
        if (replacement is null)
        {
            Assert.AreSequenceEqual(new[] { 1 }, await handlesWhenTheCancelledCallEnded,
                "the withdrawn call settled only after the withdrawal drained the held start's handle");
            Assert.IsFalse(volume.Status.Watch.IsRequested);
            Assert.AreEqual(WatchState.NotStarted, volume.Status.Watch.State);
            return;
        }

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await replacement).Outcome);
        Assert.IsTrue(volume.Status.Watch.IsRequested, "the older call's cleanup left the replacement requested");
        var live = watches.Watches.Single(watch => watch.DisposeCount == 0);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await volume.StopWatchingAsync(CancellationToken.None)).Outcome);
        Assert.AreEqual(1, live.DisposeCount);
    }

    [TestMethod]
    public async Task Start_AdmittedBeforeASiblingViewsDisposal_IsCancelledAndTheLastRequestStillStopsTheWatch()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, CancellationToken.None);
        var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None);
        await volume.StartWatchingAsync(CancellationToken.None);
        var sourceView = (FileIndex.IndexView)typeof(FileIndex)
            .GetField("_view", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(source)!;
        var scan = sourceView.Scan;

        // The source view passed admission, then its disposal finished withdrawal while a sibling kept the
        // watch running; only now does its start reach the locked insertion.
        await source.DisposeAsync();
        Assert.ThrowsExactly<OperationCanceledException>(
            () => scan.StartRootWatchingAsync(sourceView, CancellationToken.None));

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await volume.StopWatchingAsync(CancellationToken.None)).Outcome);
        Assert.AreEqual(1, watches.Watches.Single().DisposeCount, "the sibling's request was the last one");
        Assert.AreEqual(WatchState.NotStarted, volume.Status.Watch.State);
    }

    [TestMethod]
    [DataRow("first")]
    [DataRow("second")]
    public async Task ConcurrentStartsOnOneView_CancellingOneStart_KeepsRequestAndSiblingReachesReadiness(string cancelWhich)
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var cleanup = new IndexDisposalScope();
        var options = fixture.Options(fixture.Volume) with { TimeProvider = new FakeTimeProvider() };
        var volume = cleanup.Add(await FileIndex.OpenAsync(options, TestContext.CancellationToken));
        var gate = new TestGate();
        watches.HoldStart(gate);
        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();

        var first = volume.StartWatchingAsync(firstCancellation.Token);
        Task<RootOperationResult> second;
        try
        {
            await gate.Entered.WaitAsync(TestContext.CancellationToken);
            second = volume.StartWatchingAsync(secondCancellation.Token);
            var (toCancel, cancelledTask, survivingTask) = cancelWhich == "first"
                ? (firstCancellation, first, second)
                : (secondCancellation, second, first);

            await toCancel.CancelAsync();
            var cancelled = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                () => cancelledTask.WaitAsync(TestContext.CancellationToken));
            Assert.AreEqual(toCancel.Token, cancelled.CancellationToken);
            Assert.IsTrue(volume.Status.Watch.IsRequested,
                "cancelling one concurrent start leaves the view's watch request for its sibling");
            Assert.IsFalse(survivingTask.IsCompleted,
                "the sibling start still waits for source readiness");
        }
        finally
        {
            gate.Release();
        }

        var survivor = cancelWhich == "first" ? second : first;
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await survivor.WaitAsync(TestContext.CancellationToken)).Outcome);
        Assert.IsTrue(volume.Status.Watch.IsRequested);
        Assert.HasCount(1, watches.Starts);
        var live = watches.Watches.Single();
        Assert.AreEqual(0, live.DisposeCount);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await volume.StopWatchingAsync(TestContext.CancellationToken)).Outcome);
        Assert.AreEqual(1, live.DisposeCount);
    }

    [TestMethod]
    public async Task ConcurrentStartsOnOneView_CancellingBothStarts_WithdrawsRequest()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var cleanup = new IndexDisposalScope();
        var options = fixture.Options(fixture.Volume) with { TimeProvider = new FakeTimeProvider() };
        var volume = cleanup.Add(await FileIndex.OpenAsync(options, TestContext.CancellationToken));
        var gate = new TestGate();
        watches.HoldStart(gate);
        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();

        var first = volume.StartWatchingAsync(firstCancellation.Token);
        Task<RootOperationResult> second;
        try
        {
            await gate.Entered.WaitAsync(TestContext.CancellationToken);
            second = volume.StartWatchingAsync(secondCancellation.Token);

            await firstCancellation.CancelAsync();
            var firstCancelled = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                () => first.WaitAsync(TestContext.CancellationToken));
            Assert.AreEqual(firstCancellation.Token, firstCancelled.CancellationToken);
            Assert.IsTrue(volume.Status.Watch.IsRequested,
                "the second start still holds the view's watch request");

            await secondCancellation.CancelAsync();
            var secondCancelled = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                () => second.WaitAsync(TestContext.CancellationToken));
            Assert.AreEqual(secondCancellation.Token, secondCancelled.CancellationToken);
        }
        finally
        {
            gate.Release();
        }

        Assert.IsFalse(volume.Status.Watch.IsRequested);
        Assert.AreEqual(WatchState.NotStarted, volume.Status.Watch.State);
        Assert.IsEmpty(watches.Watches);
    }

    [TestMethod]
    public async Task ConcurrentStartsOnOneView_StopWhileHeld_CancelsBothAndWithdrawsRequest()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var cleanup = new IndexDisposalScope();
        var options = fixture.Options(fixture.Volume) with { TimeProvider = new FakeTimeProvider() };
        var volume = cleanup.Add(await FileIndex.OpenAsync(options, TestContext.CancellationToken));
        var gate = new TestGate();
        watches.HoldStart(gate, observeToken: false);

        var first = volume.StartWatchingAsync(TestContext.CancellationToken);
        Task<RootOperationResult> second;
        Task<RootOperationResult> stop;
        try
        {
            await gate.Entered.WaitAsync(TestContext.CancellationToken);
            second = volume.StartWatchingAsync(TestContext.CancellationToken);
            stop = volume.StopWatchingAsync(TestContext.CancellationToken);
        }
        finally
        {
            gate.Release();
        }

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await stop.WaitAsync(TestContext.CancellationToken)).Outcome);
        var firstResult = await first.WaitAsync(TestContext.CancellationToken);
        var secondResult = await second.WaitAsync(TestContext.CancellationToken);
        Assert.AreEqual(RootOperationOutcome.Failed, firstResult.Outcome);
        Assert.IsInstanceOfType<OperationCanceledException>(firstResult.Exception);
        Assert.AreEqual(RootOperationOutcome.Failed, secondResult.Outcome);
        Assert.IsInstanceOfType<OperationCanceledException>(secondResult.Exception);
        Assert.IsFalse(volume.Status.Watch.IsRequested);
        Assert.AreEqual(WatchState.NotStarted, volume.Status.Watch.State);
    }
}
