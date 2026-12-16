using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

public partial class FileIndexPerRootWatchTests
{
    /// <summary>
    ///     A rescan that begins while a stopped watch is still tearing down publishes its block
    ///     before awaiting that teardown, so the retiring pump's last batch can never land on the block the rescan
    ///     replaces it with.
    /// </summary>
    [TestMethod]
    public async Task Rescan_WhileAStoppedWatchIsStillRetiring_PublishesBeforeItDrains()
    {
        using var harness = new WatchHarness();
        var index = harness.Index;
        await index.StartWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);
        var oldHandle = harness.Source.WatchFor('T');
        var applying = harness.HoldFirstApply('T', TestContext.CancellationToken);
        _ = oldHandle.Queue(WatchHarness.Batch(9, "held.txt", nextUsn: 700));
        await applying.Entered.WaitAsync(TestContext.CancellationToken);
        using var alreadyCancelled = new CancellationTokenSource();
        await alreadyCancelled.CancelAsync().WaitAsync(TestContext.CancellationToken);
        var stopToken = alreadyCancelled.Token;
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => index.StopWatchingAsync(stopToken)).WaitAsync(TestContext.CancellationToken);
        var producedBefore = harness.ProductionCount('T');

        var publication = IndexPublication.ObserveNextAsync(index, TestContext.CancellationToken);
        var rescan = index.RescanAsync(Token);

        await publication;
        Assert.IsFalse(rescan.IsCompleted, "the rescan waits for the retiring instance");
        Assert.AreEqual(producedBefore + 1, harness.ProductionCount('T'), "production precedes the drain");
        applying.Release();
        await rescan.WaitAsync(TestContext.CancellationToken);
        Assert.AreEqual(producedBefore + 1, harness.ProductionCount('T'));
        Assert.AreEqual(1, oldHandle.DisposeCount, "the retiring pump disposed its handle");
        Assert.HasCount(1, harness.Source.TargetsFor('T'), "the stopped watch is not restarted");
    }

    [TestMethod]
    public async Task Stop_AfterAnotherStopWithdrewTheRequest_WaitsForTheRetiringWatch()
    {
        using var harness = new WatchHarness();
        var index = harness.Index;
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.StartWatchingAsync(Token)).Outcome);
        var watch = harness.Source.WatchFor('T');
        var applying = harness.HoldFirstApply('T', Token);
        var batch = watch.Queue(WatchHarness.Batch(9, "held.txt", nextUsn: 700));
        Task<RootOperationResult> firstStop;
        Task<RootOperationResult> secondStop;
        try
        {
            await applying.Entered.WaitAsync(Token);
            firstStop = index.StopWatchingAsync(Token);
            Assert.IsFalse(index.Status.Watch.IsRequested);

            secondStop = index.StopWatchingAsync(Token);

            Assert.IsFalse(secondStop.IsCompleted, "the outstanding watch teardown belongs to both stops");
        }
        finally
        {
            applying.Release();
        }

        await batch.WaitAsync(Token);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await firstStop.WaitAsync(Token)).Outcome);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await secondStop.WaitAsync(Token)).Outcome);
        Assert.AreEqual(1, watch.DisposeCount);
    }
}
