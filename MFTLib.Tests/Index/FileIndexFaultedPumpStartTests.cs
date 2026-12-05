using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A watch whose pump ended with a fault is not a running watch: its catch-up slot is the one record of
///     that fault, so a consumer start, a second start and a catch-up wait read the slot rather than taking
///     the faulted instance for a healthy one. Faults are injected through the scripted handle; no clock.
/// </summary>
[TestClass]
public sealed class FileIndexFaultedPumpStartTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task Start_AfterThePumpFaulted_StartsAFreshWatchInsteadOfJoiningTheDeadOne()
    {
        using var harness = new WatchHarness('T');
        var index = harness.IndexFor('T');
        await index.StartWatchingAsync(Token);
        var faulted = harness.Source.WatchFor('T');
        faulted.LoseChannel(new IOException("the channel dropped"));
        await harness.WaitForFaultAsync(WatchFaultKind.Channel, 'T');
        await faulted.Disposed.WaitAsync(HangGuard, Token);
        Assert.AreEqual(WatchState.Faulted, harness.RootFor('T').Watch.State);

        var restarted = await index.StartWatchingAsync(Token);

        Assert.AreEqual(RootOperationOutcome.Succeeded, restarted.Outcome);
        Assert.HasCount(2, harness.Source.TargetsFor('T'), "the start reached the source again");
        Assert.AreNotSame(faulted, harness.Source.WatchFor('T'));
        Assert.AreEqual(WatchState.CatchingUp, harness.RootFor('T').Watch.State);
        Assert.IsNull(harness.RootFor('T').Watch.FailureMessage);

        var second = await index.StartWatchingAsync(Token);
        Assert.AreEqual(RootOperationOutcome.Succeeded, second.Outcome);
        Assert.HasCount(2, harness.Source.TargetsFor('T'), "a start over the healthy replacement joins it");

        var caughtUp = index.WaitForCatchUpAsync(Token);
        await harness.Source.WatchFor('T').Publish(new VolumeCaughtUp());
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await caughtUp.WaitAsync(HangGuard, Token)).Outcome);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.StopWatchingAsync(Token)).Outcome);
    }
}
