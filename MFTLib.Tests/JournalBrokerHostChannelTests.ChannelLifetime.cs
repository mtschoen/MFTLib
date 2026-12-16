using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The failure and teardown edges of one channel's open and of the control session around it: a
// request the host cannot serve, a reply or a connection that arrives after the client or the
// session is gone, and the reader that ends a channel when its client pipe breaks.
public partial class JournalBrokerHostChannelTests
{
    [TestMethod]
    public async Task OpenChannel_InvalidVolume_EndsMalformedControlSessionBeforeConnecting()
    {
        await using var pair = new InMemoryPipePair();
        var host = BrokerHostFactory.Create(new()
        {
            ScanVolume = (_, _, _, _, _, _) => [[BrokerHostFactory.Record(5, ".", 3)]],
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation
        });
        var serve = host.ServeAsync(pair.Host,
            (_, _) => throw new AssertFailedException("Invalid volume reached the connector."),
            null, CancellationToken.None);
        // length 13, OpenChannel, request 31, invalid UTF-16 character '1', pipe name 'p'.
        byte[] frame = [13, 0, 0, 0, 1, 31, 0, 0, 0, (byte)'1', 0, 2, 0, 0, 0, (byte)'p', 0];
        await pair.Client.WriteAsync(frame, TestContext.CancellationToken);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => serve.WaitAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task ControlPipe_VolumeOperationFrame_RepliesErrorNamingTheKind()
    {
        var host = BrokerHostFactory.Create(new()
        {
            ScanVolume = (_, _, _, _, _, _) => [[BrokerHostFactory.Record(5, ".", 3)]],
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);

        await harness.SendControlAsync(new CaughtUpFrame());
        var reply = await harness.ReadControlAsync<ErrorFrame>();

        Assert.Contains("CaughtUp is not a control request", reply.Message);
        await harness.SendControlAsync(new QueryVolumeFrame(4, 'C'));
        Assert.AreEqual(4u, (await harness.ReadControlAsync<ErrorFrame>()).RequestId, "The session keeps serving.");
    }

    [TestMethod]
    public async Task ControlPipe_HostToClientFrame_RepliesErrorCarryingTheRequestId()
    {
        var host = BrokerHostFactory.Create(new()
        {
            ScanVolume = (_, _, _, _, _, _) => [[BrokerHostFactory.Record(5, ".", 3)]],
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);
        (BrokerFrame Frame, uint RequestId)[] hostToClient =
        [
            (new ChannelOpenedFrame(21), 21),
            (new VolumeInfoFrame(22, 1024, 4096), 22),
            (new UsnJournalGrowthResultFrame(23, new UsnJournalGrowthResult
            {
                Outcome = UsnJournalGrowthOutcome.GrewAsRequested,
                RequestedMaximumSize = 65536,
                MaximumRecommendedSize = 65536,
                JournalSettings = new UsnJournalSettings { MaximumSize = 65536, AllocationDelta = 4096 }
            }), 23),
            (new ErrorFrame(24, "sent by a confused client"), 24)
        ];

        foreach (var (frame, requestId) in hostToClient)
        {
            await harness.SendControlAsync(frame);
            var reply = await harness.ReadControlAsync<ErrorFrame>();

            Assert.AreEqual(requestId, reply.RequestId, $"{frame.Kind} is answered under its own request id.");
            Assert.Contains($"{frame.Kind} is not a control request", reply.Message);
        }
    }

    [TestMethod]
    public async Task ControlRequest_SourceCancelsItselfWhileSessionLives_RepliesError()
    {
        var host = BrokerHostFactory.Create(new()
        {
            ScanVolume = (_, _, _, _, _, _) => [[BrokerHostFactory.Record(5, ".", 3)]],
            QueryVolumeInformation = _ => throw new OperationCanceledException("the source gave up")
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);

        await harness.SendControlAsync(new QueryVolumeFrame(6, 'C'));
        var reply = await harness.ReadControlAsync<ErrorFrame>();

        Assert.AreEqual(6u, reply.RequestId);
        Assert.AreEqual("the source gave up", reply.Message);
        Assert.IsFalse(harness.Serve.IsCompleted, "One request's own cancellation does not end the session.");
    }

    [TestMethod]
    public async Task OpenChannel_ChannelOpenedReplyCannotBeWritten_DisposesTheConnectedPipeAndEndsSession()
    {
        await using var pair = new InMemoryPipePair();
        var connected = new DisposalRecordingStream(pair.Host);
        var host = BrokerHostFactory.Create(new()
        {
            ScanVolume = (_, _, _, _, _, _) => [[BrokerHostFactory.Record(5, ".", 3)]],
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, connectChannel: (_, _) => Task.FromResult<Stream>(connected),
breakableControl: true);
        // The client is gone when its request arrives, so the ChannelOpened reply is the first
        // frame to land on the dead control pipe, after the host connected the volume pipe.
        harness.BreakableControl!.BreakPipe();

        await harness.SendControlAsync(new OpenChannelFrame(8, 'C', harness.NextPipeName('C')));

        await connected.Disposed.WaitAsync(TestContext.CancellationToken);
        await harness.Serve.WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task OpenChannel_ConnectionArrivesAfterSessionEnded_IsDisposed()
    {
        var connection = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connecting = new TestGate();
        var host = BrokerHostFactory.Create(new()
        {
            ScanVolume = (_, _, _, _, _, _) => [[BrokerHostFactory.Record(5, ".", 3)]],
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, connectChannel: (_, _) =>
        {
            connecting.MarkEntered();
            return connection.Task;
        });
        await using var late = new InMemoryPipePair();
        await using var lateStream = new DisposalRecordingStream(late.Host);

        try
        {
            await harness.SendControlAsync(new OpenChannelFrame(9, 'C', harness.NextPipeName('C')));
            await connecting.Entered.WaitAsync(TestContext.CancellationToken);
            await harness.CloseControlAsync();
            await harness.Serve.WaitAsync(TestContext.CancellationToken);
        }
        finally
        {
            connection.TrySetResult(lateStream);
        }

        await lateStream.Disposed.WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task OpenChannel_FirstRequestReadEndsNormallyAfterTimeout_StillRepliesError()
    {
        var clock = new TimerSignalingClock();
        var host = BrokerHostFactory.Create(new()
        {
            ScanVolume = (_, _, _, _, _, _) => [[BrokerHostFactory.Record(5, ".", 3)]],
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation,
            TimeProvider = clock
        });
        var readCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectionsReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, wrapVolumePipe: (_, hostEnd) =>
            new UncancellableReadStream(hostEnd, readCancelled, releaseRead.Task),
            connectionsReleased: connectionsReleased.Task);
        Stream pipe;
        try
        {
            pipe = await OpenChannelAfterConnectBoundAsync(harness, clock, connectionsReleased, 'C');

            // The host times out, cancels its read, and the read finishes by returning end of stream
            // rather than by throwing: the Error is still written and the channel ends.
            await AdvanceWhenTimerExistsAsync(clock, BrokerLiveness.FirstRequestTimeout, 2, readCancelled.Task);
        }
        finally
        {
            releaseRead.TrySetResult();
        }
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.HasCount(1, frames);
        var error = (ErrorFrame)frames[0];
        Assert.Contains("received no request within", error.Message);
    }

    [TestMethod]
    public async Task WatchChannel_ClientPipeReadFails_CancelsTheWatchAndClosesTheChannel()
    {
        using var readBreaker = new ReadBreaker();
        var watchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = BrokerHostFactory.Create(new()
        {
            ScanVolume = (_, _, _, _, _, _) => [[BrokerHostFactory.Record(5, ".", 3)]],
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation,
            WatchVolume = (_, _, _, token) => ParkedUntilCancelled(watchEntered, watchStopped, token)
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, wrapVolumePipe: readBreaker.Wrap);
        var pipe = await harness.OpenWatchChannelAsync('C', Armed);
        Assert.AreEqual(BrokerFrameKind.CaughtUp, (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe))?.Kind);

        // The leading CaughtUp is written before the watch's first MoveNextAsync, so the frame does not
        // prove the iterator started. An async iterator disposed before its first MoveNextAsync never
        // runs its finally block, so the break waits until the body has been entered.
        await watchEntered.Task.WaitAsync(TestContext.CancellationToken);

        // The client's end is gone the way a broken named pipe reports it: the read throws.
        readBreaker.BreakReads();

        await watchStopped.Task.WaitAsync(TestContext.CancellationToken);
        Assert.IsNull(await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe), "The host closes the channel.");
        Assert.IsFalse(harness.Serve.IsCompleted, "One channel's broken pipe does not end the session.");
    }

    [TestMethod]
    public async Task WatchChannel_ClientPipeReadFailsBeforeTheWatchIterationStarts_ClosesTheChannel()
    {
        using var readBreaker = new ReadBreaker();
        var watchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = BrokerHostFactory.Create(new()
        {
            ScanVolume = (_, _, _, _, _, _) => [[BrokerHostFactory.Record(5, ".", 3)]],
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation,
            WatchVolume = (_, _, _, token) => ParkedUntilCancelled(watchEntered, watchStopped, token)
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, wrapVolumePipe: readBreaker.WrapBreakingOnFirstWrite);

        // The leading CaughtUp write is the first write: the read breaks during it, and the write is
        // interrupted by the resulting cancellation, before the watch iterator's first MoveNextAsync.
        var pipe = await harness.OpenWatchChannelAsync('C', Armed);

        Assert.IsNull(await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe), "The host closes the channel.");
        Assert.IsFalse(watchEntered.Task.IsCompleted, "The watch iteration never started, so its finally block has nothing to run.");
        Assert.IsFalse(watchStopped.Task.IsCompleted);
        Assert.IsFalse(harness.Serve.IsCompleted, "One channel's broken pipe does not end the session.");
    }

    [TestMethod]
    public async Task OpenChannel_FirstRequestReadFails_EndsOnlyThatChannelAndTheSessionEndsNormally()
    {
        var watchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = BrokerHostFactory.Create(new()
        {
            ScanVolume = (_, _, _, _, _, _) => [[BrokerHostFactory.Record(5, ".", 3)]],
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation,
            WatchVolume = (_, _, _, token) => ParkedUntilCancelled(watchEntered, watchStopped, token)
        });
        var connections = 0;
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host,
            wrapVolumePipe: (_, hostEnd) => Interlocked.Increment(ref connections) == 1
                ? new FailingReadStream(hostEnd)
                : hostEnd);

        var broken = await harness.OpenChannelAsync('C');
        Assert.IsNull(await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: broken),
            "The host closes the channel whose first read failed.");

        var healthy = await harness.OpenWatchChannelAsync('C', Armed);
        Assert.AreEqual(BrokerFrameKind.CaughtUp,
            (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: healthy))?.Kind,
            "A second channel keeps answering.");
        Assert.IsFalse(harness.Serve.IsCompleted);

        await harness.CloseControlAsync();
        await harness.Serve.WaitAsync(TestContext.CancellationToken);
    }

    sealed class FailingReadStream(Stream inner) : DelegatingStream(inner)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("Pipe is broken.");
    }

    // Its first write breaks the client's reads without writing, then waits for the channel's
    // cancellation, which the broken read raises, so the cancellation interrupts that write.
    sealed class BreakReadsOnFirstWriteStream(Stream inner, ReadBreaker breaker) : DelegatingStream(inner)
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            breaker.BreakReads();
            await CancellationWaits.UntilCancelledAsync(cancellationToken);
        }
    }

    [TestMethod]
    public async Task ControlSessionEnds_ChannelTrackedWhileDrainIsWaiting_DrainWaitsForItToo()
    {
        var clock = new TimerSignalingClock();
        var host = BrokerHostFactory.Create(new()
        {
            ScanVolume = (_, _, _, _, _, _) => [[BrokerHostFactory.Record(5, ".", 3)]],
            QueryVolumeInformation = BrokerHostFactory.NoVolumeInformation,
            TimeProvider = clock
        });
        var (client, hostControl) = new InMemoryPipePair();
        await using var serverEnd = hostControl;
        await using var pipes = new InMemoryPipePair();
        var heldReply = new HeldReply();
        var connected = new GatedDisposalStream(pipes.Host);
        try
        {
            var serve = host.ServeAsync(heldReply.Wrap(serverEnd), (_, _) => Task.FromResult<Stream>(connected), null,
                CancellationToken.None);

            // The ChannelOpened reply passed the session's end check and is held mid-write.
            var pipeName = BrokerFrame.CreatePipeName();
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: client, frame: new OpenChannelFrame(3, 'C', pipeName));
            await heldReply.Started.WaitAsync(TestContext.CancellationToken);

            // The client goes away: the session ends and its drain starts (the drain's grace timer is
            // the second 5 second timer after the heartbeat sender's), holding only the request's task.
            await client.DisposeAsync();
            await clock.TimerCreated(BrokerLiveness.ControlClosedGracePeriod, 2).WaitAsync(TestContext.CancellationToken);

            // The reply completes, so the request tracks its channel task, which cannot finish while its
            // pipe is held open: the drain must take a second snapshot and wait for that task as well.
            heldReply.Finish();
            await connected.DisposalStarted.WaitAsync(TestContext.CancellationToken);
            Assert.IsFalse(serve.IsCompleted, "The session cannot return while a channel it tracked is still running.");
            connected.FinishDisposal();
            await serve.WaitAsync(TestContext.CancellationToken);
        }
        finally
        {
            heldReply.Finish();
            connected.FinishDisposal();
        }
    }

    static async IAsyncEnumerable<(UsnJournalEntry[] Entries, UsnJournalCursor Cursor)> ParkedUntilCancelled(
        TaskCompletionSource entered,
        TaskCompletionSource stopped,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        try
        {
            entered.TrySetResult();
            await CancellationWaits.UntilCancelledAsync(cancellationToken);
        }
        finally
        {
            stopped.TrySetResult();
        }

        yield break;
    }

    // A read that ignores its token: it reports the cancellation it was handed, then returns end of
    // stream once released, the way a read that lost the race against its cancellation does.
    sealed class UncancellableReadStream(Stream inner, TaskCompletionSource cancelled, Task release)
        : DelegatingStream(inner)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
            await release;
            return 0;
        }
    }

    // Wraps the control pipe's host end: its one write is started, reported and held, ignoring its
    // token, until Finish; then it goes through.
    sealed class HeldReply
    {
        readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public void Finish() => _finish.TrySetResult();

        public Stream Wrap(Stream inner) => new HeldReplyStream(inner, this);

        sealed class HeldReplyStream(Stream inner, HeldReply owner) : DelegatingStream(inner)
        {
            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
                CancellationToken cancellationToken = default)
            {
                owner._started.TrySetResult();
                await owner._finish.Task;
                // The write is already under way, so it completes even though the session has ended.
                await base.WriteAsync(buffer, CancellationToken.None);
            }

            public override Task FlushAsync(CancellationToken cancellationToken) => base.FlushAsync(CancellationToken.None);
        }
    }

    // Passes everything through except disposal, which starts, reports itself and waits to be finished.
    sealed class GatedDisposalStream(Stream inner) : DelegatingStream(inner)
    {
        readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task DisposalStarted => _started.Task;

        public void FinishDisposal() => _finish.TrySetResult();

        public override async ValueTask DisposeAsync()
        {
            _started.TrySetResult();
            await _finish.Task;
            await base.DisposeAsync();
        }
    }

    // Streams it wraps pass reads through until BreakReads, which fails the read in flight and every
    // later one with the IOException a broken pipe throws.
    sealed class ReadBreaker : IDisposable
    {
        readonly CancellationTokenSource _broken = new();

        public Stream Wrap(string pipeName, Stream inner) => new ReadBreakingStream(inner, _broken.Token);

        public BreakReadsOnFirstWriteStream WrapBreakingOnFirstWrite(string pipeName, Stream inner) =>
            new BreakReadsOnFirstWriteStream(Wrap(pipeName, inner), this);

        public void BreakReads() => _broken.Cancel();

        public void Dispose() => _broken.Dispose();

        sealed class ReadBreakingStream(Stream inner, CancellationToken broken) : DelegatingStream(inner)
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
                CancellationToken cancellationToken = default)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, broken);
                try
                {
                    return await base.ReadAsync(buffer, linked.Token);
                }
                catch (OperationCanceledException) when (broken.IsCancellationRequested &&
                                                         !cancellationToken.IsCancellationRequested)
                {
                    throw new IOException("Pipe is broken.");
                }
            }
        }
    }
}
