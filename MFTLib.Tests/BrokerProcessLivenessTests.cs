// Over 500 lines because the scripted-session helpers and timer fakes serve every liveness test in one place.
using System.Buffers;
using System.Collections.Concurrent;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// Every limit is measured on a fake clock. A test that must know the client is waiting on a pipe
// before it advances the clock waits for that read to be pending (ReadCounter), and a frame the
// client has to have consumed is proven by the next read being pending after its bytes. The stall
// limit measures from the start of the current read, so a test that keeps a pipe alive advances the
// clock by less than the limit between frames.
[TestClass]
public class BrokerProcessLivenessTests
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
    public async Task ScanChannelSilent_FailsScanWithChannelLost_OtherScanUnaffected()
    {
        var clock = new FakeTimeProvider();
        await using var session = new LivenessSession(clock, TestContext.CancellationToken);
        var silent = await session.StartScanAsync('C');
        var healthy = await session.StartScanAsync('D');
        await session.ControlSettledAsync();

        clock.Advance(SendInterval);
        await healthy.SendAsync(new HeartbeatFrame());
        await session.SendControlAsync(new HeartbeatFrame());
        await healthy.SettledAsync();
        await session.ControlSettledAsync();
        clock.Advance(HalfWindow - OneTick);
        Assert.IsFalse(silent.Scan.IsCompleted, "The channel has been silent for one tick less than the limit.");
        clock.Advance(OneTick);

        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            silent.Scan.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual('C', lost.Volume);
        Assert.AreEqual(StallMessage, lost.Message);
        Assert.IsNull(await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: silent.HostPipe).WaitAsync(TestContext.CancellationToken),
            "The client closes the silent pipe, which the host reads as EOF.");
        Assert.IsFalse(session.Process.Ended.IsCompleted, "Only the silent channel failed.");
        Assert.IsFalse(healthy.Scan.IsCompleted);
        await healthy.FinishAsync();
        var result = await healthy.Scan.WaitAsync(TestContext.CancellationToken);
        result.Block.Dispose();
    }

    [TestMethod]
    public async Task ScanProgressKeepsScanAlive()
    {
        var clock = new FakeTimeProvider();
        await using var session = new LivenessSession(clock, TestContext.CancellationToken);
        var reports = 0;
        var scan = await session.StartScanAsync('C', new SynchronousProgress<BlockWriteProgress>(_ => reports++));
        await session.ControlSettledAsync();

        for (var report = 0; report < 4; report++)
        {
            clock.Advance(SendInterval);
            var sample = BlockWriteProgress.Scanning(report, 100);
            await scan.SendAsync(new ScanProgressFrame(sample));
            await session.SendControlAsync(new HeartbeatFrame());
            await scan.SettledAsync();
            await session.ControlSettledAsync();
        }

        Assert.AreEqual(4, reports);
        Assert.IsFalse(scan.Scan.IsCompleted, "The scan is running, not failed.");
        await scan.FinishAsync();
        (await scan.Scan.WaitAsync(TestContext.CancellationToken)).Block.Dispose();
    }

    [TestMethod]
    public async Task ScanChannelSilentAfterTerminalFrame_FailsAsLostChannel()
    {
        var clock = new FakeTimeProvider();
        await using var session = new LivenessSession(clock, TestContext.CancellationToken);
        var scan = await session.StartScanAsync('C');
        await scan.SendAsync(new ScanReadyFrame(0));
        await scan.SendAsync(new ScanCompletedFrame());
        await scan.SettledAsync();
        await session.ControlSettledAsync();

        clock.Advance(SendInterval);
        await session.SendControlAsync(new HeartbeatFrame());
        await session.ControlSettledAsync();
        clock.Advance(HalfWindow);

        // The host never closed the channel after its terminal frame. The stall is the peer's
        // silence, not this scan closing its own channel, so the complete result is not returned.
        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => scan.Scan.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual('C', lost.Volume);
        Assert.AreEqual(StallMessage, lost.Message);
    }

    [TestMethod]
    public async Task ScanChannelStalledFrame_FailsWithHostMessage()
    {
        var clock = new FakeTimeProvider();
        await using var session = new LivenessSession(clock, TestContext.CancellationToken);
        var stalled = await session.StartScanAsync('C');
        var other = await session.StartScanAsync('D');
        const string hostMessage = "Volume C stalled in step Parsing MFT records for 30 seconds";

        await stalled.SendAsync(new StalledFrame(hostMessage));

        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            stalled.Scan.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual('C', lost.Volume);
        Assert.AreEqual(hostMessage, lost.Message);
        Assert.IsFalse(session.Process.Ended.IsCompleted);
        Assert.IsFalse(other.Scan.IsCompleted);
        await other.FinishAsync();
        (await other.Scan.WaitAsync(TestContext.CancellationToken)).Block.Dispose();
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
        clock.Advance(StallLimit - OneTick);
        Assert.IsFalse(second.IsCompleted, "The window restarted at the second read, 20 seconds in.");
        clock.Advance(SendInterval);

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

    static int FrameLength(BrokerFrame frame)
    {
        var buffer = new ArrayBufferWriter<byte>();
        BrokerProtocol.Write(buffer, frame);
        return buffer.WrittenCount;
    }

    // A ScriptedBroker on a fake clock whose control pipe and volume pipes count what the client has read.
    sealed class LivenessSession : IAsyncDisposable
    {
        readonly ConcurrentDictionary<string, ReadCounter> _driveReads = new(StringComparer.Ordinal);
        long _controlSent;

        public LivenessSession(TimeProvider clock, CancellationToken cancellationToken)
        {
            Broker = new ScriptedBroker(clock, ControlReads.Wrap,
                (pipeName, stream) => VolumeReads(pipeName).Wrap(stream), cancellationToken: cancellationToken);
        }

        public ScriptedBroker Broker { get; }

        public BrokerProcess Process => Broker.Process;

        public ReadCounter ControlReads { get; } = new();

        ReadCounter VolumeReads(string pipeName) => _driveReads.GetOrAdd(pipeName, _ => new ReadCounter());

        public Task SendControlAsync(BrokerFrame frame)
        {
            _controlSent += FrameLength(frame);
            return Broker.WriteControlAsync(frame);
        }

        // Completes once the client has read every control byte sent and waits for more.
        public Task ControlSettledAsync() => ControlReads.WhenReadPendingAfter(_controlSent);

        public async Task AnswerQueryVolumeAsync(NtfsVolumeInformation volume)
        {
            var request = await Broker.ReadRequestAsync<QueryVolumeFrame>();
            await SendControlAsync(new VolumeInfoFrame(request.RequestId, volume.BytesPerFileRecordSegment, volume.MftValidDataLength));

        }

        // Starts a scan and scripts it to the point where the client waits for ScanReady.
        public async Task<StubbedScan> StartScanAsync(char letter, IProgress<BlockWriteProgress>? progress = null)
        {
            var scan = Broker.Process.ScanVolumeAsync(TestBlockSections.Target() with { Volume = letter },
                new MftScanOptions(), progress, CancellationToken.None);
            await AnswerQueryVolumeAsync(Volume);
            var open = await Broker.ReadRequestAsync<OpenChannelFrame>();
            var pipeName = open.RequirePipeName();
            var pipe = await Broker.Pipes.ConnectAsync(pipeName, CancellationToken.None);
            await SendControlAsync(new ChannelOpenedFrame(open.RequestId));
            Assert.AreEqual(BrokerFrameKind.ArmAndScan, (await HostChannelHarness.ReadFrameAsync(pipe, Broker.CancellationToken))?.Kind);
            var scripted = new StubbedScan(pipe, VolumeReads(pipeName), scan, Broker.CancellationToken);
            await scripted.SendAsync(new CursorFrame(new UsnJournalCursor(7, 1000)));
            await scripted.SettledAsync();
            return scripted;
        }

        public ValueTask DisposeAsync() => Broker.DisposeAsync();
    }

    // The host's end of one scan channel, with the count of bytes it has sent.
    sealed class StubbedScan(Stream hostPipe, ReadCounter reads, Task<BrokerScanResult> scan, CancellationToken cancellationToken)
    {
        long _sent;

        public Stream HostPipe => hostPipe;

        public Task<BrokerScanResult> Scan => scan;

        public Task SendAsync(BrokerFrame frame)
        {
            _sent += FrameLength(frame);
            return HostChannelHarness.WriteFrameAsync(hostPipe, frame, cancellationToken);
        }

        public Task SettledAsync() => reads.WhenReadPendingAfter(_sent);

        // The rest of a scan: ScanReady, the terminal ScanCompleted, then the host closing the channel.
        public async Task FinishAsync()
        {
            await SendAsync(new ScanReadyFrame(0));
            await SendAsync(new ScanCompletedFrame());
            await hostPipe.DisposeAsync().AsTask();
        }
    }

    // Delivers bytes only after its gate is released, and ignores the cancellation token, as a read
    // that has already returned to the reader's continuation does.
    sealed class IgnoreCancellationStream(Stream inner, TestGate gate) : DelegatingStream(inner)
    {
        public int CloseCount { get; private set; }

        public override ValueTask DisposeAsync()
        {
            CloseCount++;
            return base.DisposeAsync();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            gate.MarkEntered();
            await gate.WaitForReleaseAsync(CancellationToken.None);
            return await Inner.ReadAsync(buffer, CancellationToken.None).AsTask();
        }
    }

    // A clock whose timers behave as a real timer does at disposal: DisposeAsync finishes only when
    // no callback is running. The first callback to run is held on CallbackEntered's gate.
    sealed class CallbackDrainingClock(CancellationToken testToken) : FakeTimeProvider
    {
        readonly TaskCompletionSource _created = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TestGate CallbackEntered { get; } = new();

        public TestGate DisposeEntered { get; } = new();

        public Task TimerCreated => _created.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new CallbackDrainingTimer(this, callback, testToken);
            timer.Attach(base.CreateTimer(timer.Run, state, dueTime, period));
            _created.TrySetResult();
            return timer;
        }
    }

    sealed class CallbackDrainingTimer(CallbackDrainingClock clock, TimerCallback callback, CancellationToken testToken) : ITimer
    {
        readonly Lock _gate = new();
        readonly TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ITimer _inner = null!;
        int _running;

        public void Attach(ITimer inner) => _inner = inner;

        public void Run(object? state)
        {
            lock (_gate)
            {
                _running++;
            }

            try
            {
                clock.CallbackEntered.MarkEntered();
                clock.CallbackEntered.WaitForRelease(testToken);
                callback(state);
            }
            finally
            {
                lock (_gate)
                {
                    _running--;
                    if (_running == 0)
                    {
                        _idle.TrySetResult();
                    }
                }
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => _inner.Change(dueTime, period);

        public void Dispose() => _inner.Dispose();

        public async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync().AsTask();
            clock.DisposeEntered.MarkEntered();
            lock (_gate)
            {
                if (_running == 0)
                {
                    _idle.TrySetResult();
                }
            }

            await _idle.Task;
        }
    }

    public TestContext TestContext { get; set; } = null!;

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

        clock.Advance(StallLimit - OneTick);
        Assert.IsFalse(second.IsCompleted, "The window of the second read starts when that read does.");
        clock.Advance(OneTick);
        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => second.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual(StallMessage, lost.Message);
    }
}
