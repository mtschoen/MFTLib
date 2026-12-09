using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class JournalBrokerHostTests
{
    [TestMethod]
    public async Task StartWatch_StreamsBatches_UntilCancelled()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batches = new[]
        {
            (new[] { WatchEntry() }, new UsnJournalCursor(7UL, 110L)),
            ([WatchEntry()], new UsnJournalCursor(7UL, 120L))
        };
        var host = CreateWatchHost(
            watchVolume: (_, _, _, cancellationToken) =>
            {
                cancellationToken.Register(() => cancelled.TrySetResult());
                return LiveWatch(batches, cancellationToken);
            });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);

        var pipe = await harness.OpenWatchChannelAsync('C', new UsnJournalCursor(7UL, 100L));
        var first = await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);
        var second = await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.AreEqual(BrokerFrameKind.JournalBatch, first?.Kind);
        Assert.AreEqual(BrokerFrameKind.JournalBatch, second?.Kind);
        Assert.AreEqual(new UsnJournalCursor(7UL, 110L), first?.Cursor);
        Assert.AreEqual(new UsnJournalCursor(7UL, 120L), second?.Cursor);
        Assert.IsFalse(cancelled.Task.IsCompleted, "The watch stays open while its pipe is open.");

        await pipe.DisposeAsync();
        await cancelled.Task.WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task StartWatch_ZeroCursor_QueriesCurrentCursorBeforeWatching()
    {
        UsnJournalCursor watchedFrom = default;
        var host = CreateWatchHost(
            queryCursor: _ => new UsnJournalCursor(9UL, 500L),
            watchVolume: (_, since, _, _) =>
            {
                watchedFrom = since;
                return FiniteWatch([([WatchEntry()], new UsnJournalCursor(9UL, 510L))]);
            });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);

        var pipe = await harness.OpenWatchChannelAsync('C', default);
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.AreSequenceEqual([BrokerFrameKind.CaughtUp, BrokerFrameKind.JournalBatch], [.. frames.Select(frame => frame.Kind)]);
        Assert.AreEqual(new UsnJournalCursor(9UL, 500L), watchedFrom);
    }

    [TestMethod]
    [DataRow(false, 7UL, 100L)]
    [DataRow(true, 7UL, 100L)]
    public async Task StartWatch_UnsupportedOperation_EmitsOnlyErrorFrame(
        bool explicitFailure, ulong journalIdentifier, long nextUsn)
    {
        var host = CreateWatchHost(
            queryCursor: _ => new UsnJournalCursor(7, 100),
            watchVolume: explicitFailure
                ? (_, _, _, _) => throw new NotSupportedException("Broker has no watch source")
                : null);
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);
        var pipe = await harness.OpenWatchChannelAsync('C',
            new UsnJournalCursor(journalIdentifier, nextUsn));
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);
        Assert.HasCount(1, frames);
        Assert.AreEqual(BrokerFrameKind.Error, frames[0].Kind);
        Assert.AreEqual("Broker has no watch source", frames[0].Message);
        await AssertControlStillServesAsync(harness);
    }

    [TestMethod]
    public async Task WatchChannel_SourceCompletesNaturally_ClosesWithoutError()
    {
        var host = CreateWatchHost(
            watchVolume: (_, _, _, _) => FiniteWatch([([WatchEntry()], new UsnJournalCursor(7UL, 110L))]));
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);

        var pipe = await harness.OpenWatchChannelAsync('C', new UsnJournalCursor(7UL, 100L));
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.AreSequenceEqual([BrokerFrameKind.JournalBatch], [.. frames.Select(frame => frame.Kind)], "Natural completion is not a fault: no Error frame is sent before the channel closes.");
        await AssertControlStillServesAsync(harness);
    }

    [TestMethod]
    public async Task WatchChannel_BatchWriteHitsBrokenPipe_EndsQuietly()
    {
        var secondBatchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = new UsnJournalCursor(7UL, 100L);
        var host = CreateWatchHost(
            queryCursor: _ => armed,
            watchVolume: (volume, _, _, cancellationToken) => GatedWatch(
                ([WatchEntry()], new UsnJournalCursor(7UL, 110L)),
                volume == 'C' ? secondBatchGate.Task : siblingGate.Task,
                ([WatchEntry()], new UsnJournalCursor(7UL, 120L)),
                cancellationToken));
        var volumePipe = new BreakableVolumePipe('C');
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, connectChannel: volumePipe.ConnectAsync);
        volumePipe.Harness = harness;

        // The watch is live over the healthy pipe: the leading CaughtUp (the armed cursor equals
        // the journal tip) and one batch arrive on each channel.
        var pipe = await harness.OpenWatchChannelAsync('C', armed);
        var sibling = await harness.OpenWatchChannelAsync('D', armed);
        Assert.AreEqual(BrokerFrameKind.CaughtUp, (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe))?.Kind);
        Assert.AreEqual(BrokerFrameKind.JournalBatch, (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe))?.Kind);
        Assert.AreEqual(BrokerFrameKind.CaughtUp, (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: sibling))?.Kind);
        Assert.AreEqual(BrokerFrameKind.JournalBatch, (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: sibling))?.Kind);

        // The client goes away while its watch is still armed. Breaking the pipe and only then
        // releasing the pending batch keeps the disconnect deterministic.
        var brokenHostEnd = await volumePipe.Connected.WaitAsync(TestContext.CancellationToken);
        brokenHostEnd.BreakPipe();
        secondBatchGate.SetResult();
        await brokenHostEnd.WriteFailureObserved.WaitAsync(TestContext.CancellationToken);

        await AssertOnlyThatChannelEndedAsync(harness, pipe, sibling, siblingGate);
    }

    [TestMethod]
    public async Task WatchChannel_FaultWithBrokenPipe_ErrorFrameUnsendable_EndsQuietly()
    {
        var faultGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = new UsnJournalCursor(7UL, 100L);
        var host = CreateWatchHost(
            queryCursor: _ => armed,
            watchVolume: (volume, _, _, cancellationToken) => volume == 'C'
                ? FaultingAfterGate(([WatchEntry()], new UsnJournalCursor(7UL, 110L)), faultGate.Task,
                    cancellationToken)
                : GatedWatch(([WatchEntry()], new UsnJournalCursor(7UL, 110L)), siblingGate.Task,
                    ([WatchEntry()], new UsnJournalCursor(7UL, 120L)), cancellationToken));
        var volumePipe = new BreakableVolumePipe('C');
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, connectChannel: volumePipe.ConnectAsync);
        volumePipe.Harness = harness;

        var pipe = await harness.OpenWatchChannelAsync('C', armed);
        var sibling = await harness.OpenWatchChannelAsync('D', armed);
        Assert.AreEqual(BrokerFrameKind.CaughtUp, (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe))?.Kind);
        Assert.AreEqual(BrokerFrameKind.JournalBatch, (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe))?.Kind);
        Assert.AreEqual(BrokerFrameKind.CaughtUp, (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: sibling))?.Kind);
        Assert.AreEqual(BrokerFrameKind.JournalBatch, (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: sibling))?.Kind);

        // The pipe dies, then the watch faults for real: the Error frame that reports the fault
        // has no one left to receive it, and its write fails too.
        var brokenHostEnd = await volumePipe.Connected.WaitAsync(TestContext.CancellationToken);
        brokenHostEnd.BreakPipe();
        faultGate.SetResult();
        await brokenHostEnd.WriteFailureObserved.WaitAsync(TestContext.CancellationToken);

        await AssertOnlyThatChannelEndedAsync(harness, pipe, sibling, siblingGate);
    }

    [TestMethod]
    public async Task WatchChannel_LeadingCaughtUpWriteHitsBrokenPipe_EndsQuietly()
    {
        var siblingGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = new UsnJournalCursor(7UL, 100L);
        var host = CreateWatchHost(
            queryCursor: _ => armed,
            watchVolume: (volume, _, _, cancellationToken) => volume == 'C'
                ? LiveWatch([([WatchEntry()], new UsnJournalCursor(7UL, 110L))], cancellationToken)
                : GatedWatch(([WatchEntry()], new UsnJournalCursor(7UL, 110L)), siblingGate.Task,
                    ([WatchEntry()], new UsnJournalCursor(7UL, 120L)), cancellationToken));
        // The pipe is already gone by the time the watch arms, so the leading CaughtUp for a
        // cursor that sits at the journal tip is the first frame to land on the dead client.
        var volumePipe = new BreakableVolumePipe('C', brokenOnConnect: true);
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, connectChannel: volumePipe.ConnectAsync);
        volumePipe.Harness = harness;

        var sibling = await harness.OpenWatchChannelAsync('D', armed);
        Assert.AreEqual(BrokerFrameKind.CaughtUp, (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: sibling))?.Kind);
        Assert.AreEqual(BrokerFrameKind.JournalBatch, (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: sibling))?.Kind);
        var pipe = await harness.OpenWatchChannelAsync('C', armed);
        var brokenHostEnd = await volumePipe.Connected.WaitAsync(TestContext.CancellationToken);
        await brokenHostEnd.WriteFailureObserved.WaitAsync(TestContext.CancellationToken);

        await AssertOnlyThatChannelEndedAsync(harness, pipe, sibling, siblingGate);
    }

    [TestMethod]
    public void ReadInlineContent_WithoutASource_ReportsNotSupported()
    {
        var access = new MFTLibTestExtensions.ScriptedVolumeAccess();

        var failure = Assert.ThrowsExactly<NotSupportedException>(() =>
            access.ReadInlineContent('C', 0, default, static (_, _, _) => { }, CancellationToken.None));

        Assert.AreEqual("Broker has no inline content source", failure.Message);
    }

    // The failed channel ended without ending the session: a sibling channel still delivers a batch
    // released after the failure, and the control pipe still answers.
    async Task AssertOnlyThatChannelEndedAsync(HostChannelHarness harness, Stream failed, Stream sibling,
        TaskCompletionSource siblingGate)
    {
        Assert.IsNull(await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: failed), "The host closes the failed channel.");
        siblingGate.SetResult();
        var batch = await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: sibling);
        Assert.AreEqual(BrokerFrameKind.JournalBatch, batch?.Kind);
        Assert.AreEqual(120L, batch?.Cursor.NextUsn);
        await AssertControlStillServesAsync(harness);
    }
}
