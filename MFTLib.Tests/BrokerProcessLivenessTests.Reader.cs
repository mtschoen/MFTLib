using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BrokerProcessLivenessTests
{
    [TestMethod]
    public async Task ReaderSilentPipe_FailsAtStallLimitBoundary_AndClosesPipe()
    {
        var clock = new TimerSignalingClock();
        var (client, host) = new InMemoryPipePair();
        await using var hostPipe = host;
        await using var reader = new BrokerFrameReader(client, 'C', "test", clock);

        var read = reader.ReadAsync(CancellationToken.None).AsTask();
        var stallTimer = await clock.TimerCreated(StallLimit).WaitAsync(TestContext.CancellationToken);
        clock.Advance(StallLimit - OneTick);

        Assert.IsFalse(stallTimer.Fired, "The stall limit must not fire before the limit.");
        Assert.IsFalse(read.IsCompleted);
        clock.Advance(OneTick);

        Assert.IsTrue(stallTimer.Fired);
        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => read.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual('C', lost.Volume);
        Assert.AreEqual(StallMessage, lost.Message);
        Assert.IsNull(await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: hostPipe).WaitAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task ReaderFrame_RestartsStallWindowFromNextRead()
    {
        var clock = new FakeTimeProvider();
        var (client, host) = new InMemoryPipePair();
        await using var hostPipe = host;
        await using var reader = new BrokerFrameReader(client, 'C', "test", clock);
        var first = reader.ReadAsync(CancellationToken.None).AsTask();
        clock.Advance(SendInterval);
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: hostPipe, frame: new HeartbeatFrame()).WaitAsync(TestContext.CancellationToken);
        Assert.AreEqual(BrokerFrameKind.Heartbeat, (await first.WaitAsync(TestContext.CancellationToken))?.Kind);

        var second = reader.ReadAsync(CancellationToken.None).AsTask();
        // The first read's timer comes due 30 seconds in and re-arms for the rest of the second read's window.
        clock.Advance(StallLimit - SendInterval);
        clock.Advance(SendInterval - OneTick);
        Assert.IsFalse(second.IsCompleted, "The window restarted at the second read, 20 seconds in.");
        clock.Advance(OneTick);

        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => second.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual(StallMessage, lost.Message);
    }

    [TestMethod]
    public async Task ReaderFrameLandingAfterStallClaimedTheRead_StallWinsExactlyOnce()
    {
        var clock = new FakeTimeProvider();
        var (client, host) = new InMemoryPipePair();
        await using var hostPipe = host;
        var gate = new TestGate();
        await using var stream = new IgnoreCancellationStream(client, gate);
        await using var reader = new BrokerFrameReader(stream, 'C', "test", clock);
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: hostPipe, frame: new HeartbeatFrame()).WaitAsync(TestContext.CancellationToken);
        var read = reader.ReadAsync(CancellationToken.None).AsTask();
        await gate.Entered.WaitAsync(TestContext.CancellationToken);

        // The stall claims the read; the stream ignores the cancellation, so its frame lands after.
        clock.Advance(StallLimit);
        gate.Release();

        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => read.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual(StallMessage, lost.Message);
        Assert.AreEqual(1, stream.CloseCount);
    }

    [TestMethod]
    public async Task ReaderDispose_WaitsForARunningStallCallback()
    {
        var clock = new CallbackDrainingClock(TestContext.CancellationToken);
        var (client, hostPipe) = new InMemoryPipePair();
        var reader = new BrokerFrameReader(client, 'C', "test", clock);
        var read = reader.ReadAsync(CancellationToken.None).AsTask();
        await clock.TimerCreated.WaitAsync(TestContext.CancellationToken);
        var advance = Task.Run(() => clock.Advance(StallLimit), TestContext.CancellationToken);
        await clock.CallbackEntered.Entered.WaitAsync(TestContext.CancellationToken);

        var dispose = reader.DisposeAsync().AsTask();
        await clock.DisposeEntered.Entered.WaitAsync(TestContext.CancellationToken);
        Assert.IsFalse(dispose.IsCompleted, "Disposal must wait while the stall callback is running.");
        clock.CallbackEntered.Release();
        await dispose.WaitAsync(TestContext.CancellationToken);
        await advance.WaitAsync(TestContext.CancellationToken);

        await hostPipe.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken);
        Assert.IsNull(await read.WaitAsync(TestContext.CancellationToken), "The disposed timer's late callback stalled nothing.");
    }

    [TestMethod]
    public async Task ReaderIdleBetweenReads_TimerFiringWithNoReadPending_StallsNothingAndTheNextReadKeepsItsFullWindow()
    {
        var clock = new FakeTimeProvider();
        var (client, host) = new InMemoryPipePair();
        await using var hostPipe = host;
        await using var reader = new BrokerFrameReader(client, 'C', "test", clock);
        var first = reader.ReadAsync(CancellationToken.None).AsTask();
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: hostPipe, frame: new HeartbeatFrame()).WaitAsync(TestContext.CancellationToken);
        Assert.AreEqual(BrokerFrameKind.Heartbeat, (await first.WaitAsync(TestContext.CancellationToken))?.Kind);

        // The stall timer comes due with no read pending, then the next read starts 20 seconds later.
        clock.Advance(StallLimit);
        clock.Advance(SendInterval);
        var second = reader.ReadAsync(CancellationToken.None).AsTask();

        // The timer, re-armed with no read pending, comes due 10 seconds into this read.
        clock.Advance(StallLimit - SendInterval);
        clock.Advance(SendInterval - OneTick);
        Assert.IsFalse(second.IsCompleted, "The window of the second read starts when that read does.");
        clock.Advance(OneTick);
        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => second.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual(StallMessage, lost.Message);
    }
}
