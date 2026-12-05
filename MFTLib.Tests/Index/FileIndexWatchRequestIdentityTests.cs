using System.Reflection;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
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
    [TestMethod]
    [DataRow("replaced")]
    [DataRow("withdrawn")]
    public async Task CancelledStart_LeavesAReplacementAtOnce_AndAWithdrawnRequestSettlesAfterItsDrain(string mode)
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume));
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
            await gate.Entered.WaitAsync(HangGuard);
            stop = volume.StopWatchingAsync(CancellationToken.None);
            if (mode == "replaced")
            {
                replacement = volume.StartWatchingAsync(CancellationToken.None);
            }

            await cancellation.CancelAsync();
            if (mode == "replaced")
            {
                // The view's request is the replacement's, so the older call withdraws nothing and does not wait.
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => first.WaitAsync(HangGuard));
                Assert.IsEmpty(await handlesWhenTheCancelledCallEnded.WaitAsync(HangGuard),
                    "the replaced call returned while the source was still held");
            }
        }
        finally
        {
            gate.Release();
        }

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => first.WaitAsync(HangGuard));
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await stop.WaitAsync(HangGuard)).Outcome);
        if (replacement is null)
        {
            Assert.AreSequenceEqual(new[] { 1 }, await handlesWhenTheCancelledCallEnded.WaitAsync(HangGuard),
                "the withdrawn call settled only after the withdrawal drained the held start's handle");
            Assert.IsFalse(volume.Status.Watch.IsRequested);
            Assert.AreEqual(WatchState.NotStarted, volume.Status.Watch.State);
            return;
        }

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await replacement.WaitAsync(HangGuard)).Outcome);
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
        await using var volume = await fixture.OpenAsync(fixture.Volume);
        var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath));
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
}
