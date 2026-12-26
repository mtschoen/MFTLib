using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.CatchUpLossTestSupport;

namespace MFTLib.Tests.Index;

/// <summary>
///     Once any start on a watch request has settled without cancelling, a failed or refused one included, a
///     later cancelled start leaves the request alone and only a stop or the view's disposal withdraws it. A
///     request whose starts were all cancelled is withdrawn with the last of them. Scans and starts are held with
///     <see cref="TestGate" />s; no clock.
/// </summary>
[TestClass]
public sealed class FileIndexWatchRequestRetentionTests
{
    public TestContext TestContext { get; set; } = null!;
    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task RepeatedStart_CancelledDuringARecovery_KeepsTheRequestAnEarlierStartEstablished()
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var production = harness.HoldNextProduction('T');
        harness.Source.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        await harness.WaitForFaultAsync(WatchFaultKind.Volume, 'T').WaitAsync(Token);
        await production.Entered.WaitAsync(Token);
        var recovery = harness.WaitForRecoveryAsync('T');

        await StartAndCancelAsync(harness.Index);
        Assert.AreEqual(WatchState.Recovering, harness.RootFor('T').Watch.State);
        production.Release();
        await recovery.WaitAsync(Token);

        Assert.IsTrue(harness.RootFor('T').Watch.IsRequested, "the first start had settled on this request");
        Assert.AreEqual(WatchState.CatchingUp, harness.RootFor('T').Watch.State);
        Assert.HasCount(2, harness.Source.TargetsFor('T'), "the recovery restarted the watch");
    }

    [TestMethod]
    public async Task RepeatedStart_CancelledAfterAFailedStart_KeepsTheRequest()
    {
        using var harness = new WatchHarness('T');
        var failure = new IOException("the source refused the first start");
        harness.Source.FailNextStartFor('T', failure);
        Assert.AreSame(failure, await RootResultAssertions.FailureAsync<IOException>(
            () => harness.Index.StartWatchingAsync(Token)));
        var starting = harness.TrackGate();
        harness.Source.HoldStartFor('T', starting);

        await StartAndCancelAsync(harness.Index, starting);

        Assert.IsTrue(harness.RootFor('T').Watch.IsRequested, "the failed start had settled on this request");
        starting.Release();
        await harness.Source.WaitForStartAsync('T', startNumber: 1, Token);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await harness.Index.StartWatchingAsync(Token)).Outcome);
        Assert.HasCount(2, harness.Source.TargetsFor('T'), "the attempt the cancelled call left behind serves the request");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Rescan_AfterARefusedStartAndACancelledRepeat_StartsTheWatchOnlyOnAResumableBlock(bool rescanSucceeds)
    {
        using var harness = new WatchHarness('T');
        harness.ScriptScans('T', Lost('T'), Lost('T'), Lost('T'));
        await RootResultAssertions.FailureAsync<JournalCatchUpLostException>(() => harness.Index.RescanAsync(Token));
        await RootResultAssertions.FailureAsync<InvalidOperationException>(() => harness.Index.StartWatchingAsync(Token));
        var production = harness.TrackGate();
        harness.ScriptScans('T', new WatchHarnessScan(
            Failure: rescanSucceeds ? null : new IOException("the rescan produced no block"), Hold: production));
        var rescan = harness.Index.RescanAsync(Token);
        await production.Entered.WaitAsync(Token);

        await StartAndCancelAsync(harness.Index);
        production.Release();
        var rescanned = await rescan.WaitAsync(Token);

        Assert.IsTrue(harness.RootFor('T').Watch.IsRequested, "the refused start had settled on this request");
        if (rescanSucceeds)
        {
            Assert.AreEqual(RootOperationOutcome.Succeeded, rescanned.Outcome);
            Assert.HasCount(1, harness.Source.TargetsFor('T'), "the rescan started the requested watch");
            Assert.AreEqual(WatchState.CatchingUp, harness.RootFor('T').Watch.State);
            return;
        }

        Assert.AreEqual(RootOperationOutcome.Failed, rescanned.Outcome);
        await RootResultAssertions.FailureAsync<InvalidOperationException>(() => harness.Index.StartWatchingAsync(Token));
        Assert.IsEmpty(harness.Source.TargetsFor('T'), "no start may arm the unresumable cursor");
        Assert.AreEqual(WatchState.Faulted, harness.RootFor('T').Watch.State);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OnlyStartOfARequest_CancelledBeforeItSettles_WithdrawsTheRequest(bool afterAStoppedRequest)
    {
        using var harness = new WatchHarness('T');
        if (afterAStoppedRequest)
        {
            await harness.Index.StartWatchingAsync(Token);
            Assert.AreEqual(RootOperationOutcome.Succeeded, (await harness.Index.StopWatchingAsync(Token)).Outcome);
        }

        var starting = harness.TrackGate();
        harness.Source.HoldStartFor('T', starting);

        await StartAndCancelAsync(harness.Index, starting);

        Assert.IsFalse(harness.RootFor('T').Watch.IsRequested, "no start settled on this request");
        Assert.AreEqual(WatchState.NotStarted, harness.RootFor('T').Watch.State);
    }

    [TestMethod]
    public async Task Stop_WithARepeatedStartPending_WithdrawsARequestAnEarlierStartSettledOn()
    {
        using var harness = new WatchHarness('T');
        harness.Source.FailNextStartFor('T', new IOException("the source refused the first start"));
        await RootResultAssertions.FailureAsync<IOException>(() => harness.Index.StartWatchingAsync(Token));
        var starting = harness.TrackGate();
        harness.Source.HoldStartFor('T', starting);
        var repeated = harness.Index.StartWatchingAsync(Token);
        await starting.Entered.WaitAsync(Token);

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await harness.Index.StopWatchingAsync(Token)).Outcome);

        await RootResultAssertions.FailureAsync<OperationCanceledException>(() => repeated.WaitAsync(Token));
        Assert.IsFalse(harness.RootFor('T').Watch.IsRequested);
        Assert.AreEqual(WatchState.NotStarted, harness.RootFor('T').Watch.State);
        Assert.IsEmpty(harness.Source.Watches);
    }

    [TestMethod]
    public async Task Disposal_WithARepeatedStartPending_WithdrawsARequestAnEarlierStartSettledOn()
    {
        var watches = new ScriptedWatchSource();
        using var fixture = new SharedScanFixture(watches);
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume, Token));
        var sibling = cleanup.Add(await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), Token));
        watches.FailNextStart(new IOException("the source refused the first start"));
        await RootResultAssertions.FailureAsync<IOException>(() => volume.StartWatchingAsync(Token));
        var starting = new TestGate();
        watches.HoldStart(starting);
        try
        {
            var repeated = volume.StartWatchingAsync(Token);
            await starting.Entered.WaitAsync(Token);

            await volume.DisposeAsync().AsTask().WaitAsync(Token);

            await RootResultAssertions.FailureAsync<OperationCanceledException>(() => repeated.WaitAsync(Token));
            Assert.AreEqual(WatchState.NotStarted, sibling.Status.Watch.State, "nobody requests the shared watch");
            Assert.IsEmpty(watches.Watches);
        }
        finally
        {
            starting.Release();
        }
    }

    /// <summary>
    ///     Starts the watch, waits until the start is held at <paramref name="starting" /> when one is given, and
    ///     cancels the call, which must end with its own cancellation while whatever it waits for is still held.
    /// </summary>
    async Task StartAndCancelAsync(FileIndex index, TestGate? starting = null)
    {
        using var cancellation = new CancellationTokenSource();
        var start = index.StartWatchingAsync(cancellation.Token);
        if (starting is not null)
        {
            await starting.Entered.WaitAsync(Token);
        }

        Assert.IsFalse(start.IsCompleted);
        await cancellation.CancelAsync();
        var cancelled = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => start.WaitAsync(Token));
        Assert.AreEqual(cancellation.Token, cancelled.CancellationToken);
    }
}
