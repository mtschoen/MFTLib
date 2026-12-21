using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// Every limit is measured on a fake clock. A test that must know the client is waiting on a pipe
// before it advances the clock waits for that read to be pending (ReadCounter), and a frame the
// client has to have consumed is proven by the next read being pending after its bytes. The stall
// limit measures from the start of the current read, so a test that keeps a pipe alive advances the
// clock by less than the limit between frames.
[TestClass]
public partial class BrokerProcessLivenessTests
{
    const string StallMessage = "No frame from the broker for 30 seconds";
    static readonly TimeSpan OneTick = TimeSpan.FromTicks(1);
    static readonly TimeSpan StallLimit = BrokerLiveness.StallLimit;
    static readonly TimeSpan HalfWindow = TimeSpan.FromSeconds(10);
    static readonly TimeSpan SendInterval = TimeSpan.FromSeconds(20);
    static readonly NtfsVolumeInformation Volume = new(1024 * 1000, 1024);

    [TestMethod]
    public void Constants_AreThirtySeconds()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(30), BrokerLiveness.StallLimit);
        Assert.AreEqual(TimeSpan.FromSeconds(30), BrokerLiveness.ControlReplyTimeout);
    }

    [TestMethod]
    public async Task ControlSilentPastStallLimit_EndsProcess()
    {
        var clock = new TimerSignalingClock();
        await using var session = new LivenessSession(clock, TestContext.CancellationToken);
        var ended = session.Process.Ended;
        await session.ControlReads.WhenReadPendingAfter(0).WaitAsync(TestContext.CancellationToken);
        var stallTimer = await clock.TimerCreated(StallLimit).WaitAsync(TestContext.CancellationToken);

        clock.Advance(StallLimit - OneTick);
        Assert.IsFalse(stallTimer.Fired, "The stall limit must not fire before the limit.");
        Assert.IsFalse(ended.IsCompleted);
        Assert.IsFalse(session.Process.Ended.IsCompleted);
        clock.Advance(OneTick);

        Assert.IsTrue(stallTimer.Fired);
        Assert.AreEqual(StallMessage, await ended.WaitAsync(TestContext.CancellationToken));
        await session.Process.Ended.WaitAsync(TestContext.CancellationToken);
        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            session.Process.QueryVolumeAsync('C', CancellationToken.None).WaitAsync(TestContext.CancellationToken));
        Assert.IsNull(lost.Volume);
        Assert.AreEqual(StallMessage, lost.Message);
    }

    [TestMethod]
    public async Task ControlHeartbeats_KeepProcessAlive()
    {
        var clock = new FakeTimeProvider();
        await using var session = new LivenessSession(clock, TestContext.CancellationToken);
        await session.ControlReads.WhenReadPendingAfter(0).WaitAsync(TestContext.CancellationToken);

        for (var heartbeat = 0; heartbeat < 4; heartbeat++)
        {
            clock.Advance(SendInterval);
            await session.SendControlAsync(new HeartbeatFrame());
            await session.ControlSettledAsync();
        }

        Assert.IsFalse(session.Process.Ended.IsCompleted,
            "Four intervals of 20 seconds pass the 30 second limit; heartbeats reset it.");
        var query = session.Process.QueryVolumeAsync('C', CancellationToken.None);
        await session.AnswerQueryVolumeAsync(Volume);
        Assert.AreEqual(Volume.MftValidDataLength, (await query.WaitAsync(TestContext.CancellationToken)).MftValidDataLength);
    }

    [TestMethod]
    public async Task ControlReply_TimesOut_LateReplyDropped_NextRequestSucceeds()
    {
        var clock = new TimerSignalingClock();
        await using var session = new LivenessSession(clock, TestContext.CancellationToken);
        await session.ControlReads.WhenReadPendingAfter(0).WaitAsync(TestContext.CancellationToken);
        await clock.TimerCreated(StallLimit).WaitAsync(TestContext.CancellationToken);

        var slow = session.Process.QueryVolumeAsync('C', CancellationToken.None);
        var slowRequest = await session.Broker.ReadRequestAsync<QueryVolumeFrame>();
        // The 30 second timers so far are the control reader's stall limit, the request's write
        // bound (created before the write) and its reply timeout (created after it).
        var replyTimeout = await clock.TimerCreated(BrokerLiveness.ControlReplyTimeout, occurrence: 3)
            .WaitAsync(TestContext.CancellationToken);
        clock.Advance(HalfWindow);
        await session.SendControlAsync(new HeartbeatFrame());
        await session.ControlSettledAsync();

        clock.Advance(StallLimit - HalfWindow - OneTick);
        Assert.IsFalse(replyTimeout.Fired, "The reply timeout must not fire before the limit.");
        Assert.IsFalse(slow.IsCompleted);
        clock.Advance(OneTick);

        Assert.IsTrue(replyTimeout.Fired);
        var timeout = await Assert.ThrowsExactlyAsync<TimeoutException>(() => slow.WaitAsync(TestContext.CancellationToken));
        Assert.Contains("did not answer request", timeout.Message);
        Assert.Contains("30 seconds", timeout.Message);
        Assert.IsFalse(session.Process.Ended.IsCompleted, "Only the request timed out.");
        Assert.AreEqual(1, session.Process.Hooks.PendingRequestCount, "The id stays until its reply arrives.");

        await session.SendControlAsync(new VolumeInfoFrame(slowRequest.RequestId, 1, 111));
        await session.ControlSettledAsync();
        Assert.AreEqual(0, session.Process.Hooks.PendingRequestCount, "The late reply is dropped with its id.");

        var next = session.Process.QueryVolumeAsync('C', CancellationToken.None);
        var nextRequest = await session.Broker.ReadRequestAsync<QueryVolumeFrame>();
        Assert.AreNotEqual(slowRequest.RequestId, nextRequest.RequestId);
        await session.SendControlAsync(new VolumeInfoFrame(nextRequest.RequestId, Volume.BytesPerFileRecordSegment, 222));

        Assert.AreEqual(222L, (await next.WaitAsync(TestContext.CancellationToken)).MftValidDataLength);
    }

    [TestMethod]
    public async Task ControlReaderEnd_DrainsStallTimerBeforeProcessEnds()
    {
        var clock = new CallbackDrainingClock(TestContext.CancellationToken);
        await using var session = new LivenessSession(clock, TestContext.CancellationToken);
        var ended = session.Process.Ended;
        await session.ControlReads.WhenReadPendingAfter(0).WaitAsync(TestContext.CancellationToken);
        await clock.TimerCreated.WaitAsync(TestContext.CancellationToken);
        var advance = Task.Run(() => clock.Advance(StallLimit - OneTick), TestContext.CancellationToken);
        await advance.WaitAsync(TestContext.CancellationToken);
        advance = Task.Run(() => clock.Advance(OneTick), TestContext.CancellationToken);
        await clock.CallbackEntered.Entered.WaitAsync(TestContext.CancellationToken);

        await session.Broker.CloseControlAsync().AsTask().WaitAsync(TestContext.CancellationToken);
        await clock.DisposeEntered.Entered.WaitAsync(TestContext.CancellationToken);

        Assert.IsFalse(ended.IsCompleted, "Ended must not be raised while the stall timer is draining.");
        Assert.IsFalse(session.Process.Ended.IsCompleted);
        clock.CallbackEntered.Release();
        await advance.WaitAsync(TestContext.CancellationToken);
        Assert.Contains("closed its control pipe", await ended.WaitAsync(TestContext.CancellationToken));
    }

    public TestContext TestContext { get; set; } = null!;
}
