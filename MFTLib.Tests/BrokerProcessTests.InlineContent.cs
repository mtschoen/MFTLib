using System.Globalization;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The client's inline content read over an in-process host: answers, chunking, cancellation, error isolation, and
// the test-local two-channel stream recorder (kept together in this partial file, above the soft 500-line target).
public partial class BrokerProcessTests
{
    /// <summary>How long the fake clock advances to trip the inline content guard: scenario data, never real time.</summary>
    static readonly TimeSpan GuardInterval = TimeSpan.FromSeconds(10);

    sealed class AnswerLog
    {
        readonly object _gate = new();

        public List<(int RequestIndex, InlineContentOutcome Outcome, byte[] Content)> Answers { get; } = [];

        public MftRecordReadSink Sink => (requestIndex, outcome, content) =>
        {
            lock (_gate)
            {
                Answers.Add((requestIndex, outcome, content.ToArray()));
            }
        };
    }

    static MftRecordReadRequest[] RequestsFor(int count) =>
        [.. Enumerable.Range(0, count).Select(index => new MftRecordReadRequest(index + 10L, 1))];

    [TestMethod]
    public async Task ReadInlineContent_RoundTripsReturnedNotInlineSupersededAndUnreadableAnswers()
    {
        VolumeKey? readVolume = null;
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (volume, _, requests, sink, _) =>
            {
                readVolume = volume;
                var index = 0;
                foreach (var request in requests.Span)
                {
                    switch (request.RecordNumber % 4)
                    {
                        case 0:
                            sink(index++, InlineContentOutcome.Returned, BitConverter.GetBytes(request.RecordNumber));
                            break;
                        case 1:
                            sink(index++, InlineContentOutcome.NotInline, []);
                            break;
                        case 2:
                            sink(index++, InlineContentOutcome.Superseded, []);
                            break;
                        default:
                            sink(index++, InlineContentOutcome.Unreadable, []);
                            break;
                    }
                }
            }
        }));
        var log = new AnswerLog();

        await broker.Process.ReadInlineContentAsync('e', 1, RequestsFor(8), log.Sink, CancellationToken.None)
            .WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual(new VolumeKey('E'), readVolume);
        var byIndex = log.Answers.OrderBy(answer => answer.RequestIndex).ToArray();
        Assert.AreSequenceEqual(Enumerable.Range(0, 8), byIndex.Select(answer => answer.RequestIndex));
        foreach (var (requestIndex, outcome, content) in byIndex)
        {
            var record = requestIndex + 10L;
            Assert.AreEqual((record % 4) switch
            {
                0 => InlineContentOutcome.Returned,
                1 => InlineContentOutcome.NotInline,
                2 => InlineContentOutcome.Superseded,
                _ => InlineContentOutcome.Unreadable
            }, outcome);
            Assert.AreSequenceEqual(outcome == InlineContentOutcome.Returned ? BitConverter.GetBytes(record) : [], content);
        }
    }

    [TestMethod]
    public async Task ReadInlineContent_ReturnedEmptyContentStaysDistinctFromNotInline()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (_, _, _, sink, _) =>
            {
                sink(0, InlineContentOutcome.Returned, []);
            }
        }));
        var log = new AnswerLog();

        await broker.Process.ReadInlineContentAsync('C', 1, RequestsFor(1), log.Sink, CancellationToken.None)
            .WaitAsync(TestContext.CancellationToken);

        var answer = Assert.ContainsSingle(log.Answers);
        Assert.AreEqual(InlineContentOutcome.Returned, answer.Outcome);
        Assert.IsEmpty(answer.Content);
    }

    [TestMethod]
    public async Task ReadInlineContent_NoRequests_OpensNoChannel()
    {
        var opens = 0;
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (_, _, _, _, _) => throw new InvalidOperationException("no read should run")
        }), wrapConnector: connector => async (pipeName, cancellationToken) =>
        {
            Interlocked.Increment(ref opens);
            return await connector(pipeName, cancellationToken);
        });

        await broker.Process.ReadInlineContentAsync('C', 1, ReadOnlyMemory<MftRecordReadRequest>.Empty,
            new AnswerLog().Sink, CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual(0, opens);
    }

    [TestMethod]
    public async Task ReadInlineContent_ChunksAtMostTheRequestsOneFrameHolds_UnlessLowered()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()));
        var hooks = broker.Process.Hooks;

        Assert.AreEqual(BrokerProtocol.MaximumInlineContentRequestsPerFrame, hooks.InlineContentRequestsPerChunk,
            "a chunk is as many requests as one frame holds");
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => hooks.InlineContentRequestsPerChunk = 0);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            hooks.InlineContentRequestsPerChunk = BrokerProtocol.MaximumInlineContentRequestsPerFrame + 1);
        hooks.InlineContentRequestsPerChunk = 1;
        Assert.AreEqual(1, hooks.InlineContentRequestsPerChunk);
    }

    // The chunk limit is lowered to three requests: crossing the default limit would move a full 16 MiB request frame
    // and 1,677,720 answers through both ends, far more work than the chunking it proves (issue 1015). The default and
    // the frame it fills are pinned by the test above and by the protocol's exact-limit frame test.
    [TestMethod]
    public async Task ReadInlineContent_MoreRequestsThanOneChunkHolds_RunsOneChannelPerChunkInOrder()
    {
        const int chunkLimit = 3;
        var chunks = new List<(long First, int Length)>();
        var lastChunkWireIndices = new List<int>();
        var recorder = new InlineContentReadRecorder();
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (_, _, requests, sink, _) =>
            {
                // Chunks run one after another, so the lock only publishes each chunk's record to the test thread.
                lock (chunks)
                {
                    chunks.Add((requests.Span[0].RecordNumber, requests.Length));
                    lastChunkWireIndices.Clear();
                    // The host answers by index within the request frame it received.
                    var index = 0;
                    foreach (var _ in requests.Span)
                    {
                        lastChunkWireIndices.Add(index);
                        sink(index++, InlineContentOutcome.NotInline, []);
                    }
                }
            }
        }), wrapClientStream: recorder.WrapClientStream);
        broker.Process.Hooks.InlineContentRequestsPerChunk = chunkLimit;
        var requests = RequestsFor(chunkLimit + 1);
        var answered = new bool[requests.Length];
        var duplicates = 0;
        var lastSinkIndex = -1;

        recorder.Start();
        var readTask = broker.Process.ReadInlineContentAsync('C', 1, requests, (requestIndex, _, _) =>
        {
            duplicates += answered[requestIndex] ? 1 : 0;
            answered[requestIndex] = true;
            lastSinkIndex = requestIndex;
        }, CancellationToken.None);
        await readTask.WaitAsync(TestContext.CancellationToken);

        Assert.AreSequenceEqual([(10L, chunkLimit), (10L + chunkLimit, 1)], chunks,
            "the first frame holds the most requests the chunk limit allows, and the last request needs a second channel");
        Assert.AreSequenceEqual([0], lastChunkWireIndices, "the second chunk's sole answer is its own index zero");
        Assert.AreEqual(chunkLimit, lastSinkIndex,
            "the client adds the chunk start, so the reader's sink sees the index within the whole read");
        Assert.AreEqual(0, duplicates);
        Assert.IsTrue(answered.All(done => done), "every request is answered exactly once across both channels");
        for (var channelIndex = 0; channelIndex < 2; channelIndex++)
        {
            var channel = recorder.Channel(channelIndex);
            Assert.IsTrue(
                channel.HasOpenChannelWriteStarted && channel.HasFirstOperationWriteStarted && channel.HasRequestFlushed,
                $"channel {channelIndex} recorded its control OpenChannel write, operation write start, and request flush");
            Assert.IsTrue(channel.HasFirstBatchReceived && channel.HasCompletedReceived,
                $"channel {channelIndex} recorded its first InlineContentBatch and InlineContentCompleted frames");
        }
    }

    [TestMethod]
    public async Task ReadInlineContent_GuardExpiresDuringRead_ReportsChannelMilestonesAndRuntimeCounters()
    {
        var hostClock = new FakeTimeProvider();
        var waitClock = new TimerSignalingClock();
        var hostEntered = new TestGate();
        var sendBatch = new TestGate();
        var finishRead = new TestGate();
        var firstBatchDelivered = new TestGate();
        var channelReads = new ReadCounter();
        var recorder = new InlineContentReadRecorder();
        await using var broker = new InProcessBroker(
            BrokerHostFactory.Create(new()
            {
                TimeProvider = hostClock,
                ReadInlineContent = (_, _, _, sink, _) =>
                {
                    hostEntered.MarkEntered();
                    sendBatch.WaitForRelease();
                    sink(0, InlineContentOutcome.Returned, new byte[600 * 1024]);
                    sink(1, InlineContentOutcome.Returned, new byte[600 * 1024]);
                    finishRead.WaitForRelease();
                }
            }),
            wrapClientStream: (pipeName, stream) =>
            {
                var clientStream = pipeName == InMemoryBrokerPipes.ControlPipeName
                    ? stream
                    : channelReads.Wrap(new PartialPrefixReadStream(stream, chunkedReadCount: 12, maximumBytesPerRead: 2));
                return recorder.WrapClientStream(pipeName, clientStream);
            });

        recorder.Start();
        var readTask = broker.Process.ReadInlineContentAsync('C', 1, RequestsFor(2), (requestIndex, _, _) =>
        {
            if (requestIndex == 0)
            {
                firstBatchDelivered.MarkEntered();
            }
        }, CancellationToken.None);

        try
        {
            await hostEntered.Entered.WaitAsync(TestContext.CancellationToken);
            hostClock.Advance(BrokerLiveness.HeartbeatInterval);
            await channelReads.WhenReadPendingAfter(5).WaitAsync(TestContext.CancellationToken);
            Assert.IsFalse(recorder.Channel(0).HasFirstBatchReceived, "a heartbeat frame is not a batch milestone");

            sendBatch.Release();
            await firstBatchDelivered.Entered.WaitAsync(TestContext.CancellationToken);

            var guardWait = AwaitInlineContentReadAsync(readTask, recorder, waitClock, TestContext.CancellationToken);
            await waitClock.TimerCreated(GuardInterval).WaitAsync(TestContext.CancellationToken);
            waitClock.Advance(GuardInterval);
            var failure = await Assert.ThrowsExactlyAsync<AssertFailedException>(() => guardWait);

            AssertGuardFailureMessage(failure.Message);
        }
        finally
        {
            sendBatch.Release();
            finishRead.Release();
            await readTask.WaitAsync(TestContext.CancellationToken);
        }

        Assert.IsTrue(recorder.Channel(0).HasCompletedReceived);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ReadInlineContent_CompetingTimeouts_ReportTheFirstTimeout(bool guardFirst)
    {
        var clock = new FakeTimeProvider();
        var scheduler = new QueuedTaskScheduler();
        var read = new TaskCompletionSource();
        var readTimeout = new TimeoutException("read timed out");
        var guarded = Task.Factory.StartNew(
            () => AwaitInlineContentReadAsync(read.Task, new InlineContentReadRecorder(), clock, TestContext.CancellationToken),
            TestContext.CancellationToken, TaskCreationOptions.None, scheduler).Unwrap();
        scheduler.RunPending();

        // Leave the await continuation queued until both the guard and the read have had their turn.
        if (guardFirst)
        {
            clock.Advance(GuardInterval);
        }

        read.SetException(readTimeout);
        if (!guardFirst)
        {
            clock.Advance(GuardInterval);
        }

        scheduler.RunPending();
        Assert.IsTrue(guarded.IsCompleted);
        if (guardFirst)
        {
            var failure = await Assert.ThrowsExactlyAsync<AssertFailedException>(() => guarded);
            Assert.Contains("channel[0]:", failure.Message);
        }
        else
        {
            Assert.AreSame(readTimeout, await Assert.ThrowsExactlyAsync<TimeoutException>(() => guarded));
        }
    }

    [TestMethod]
    public async Task ReadInlineContent_CancelledMidStream_EndsTheChannelAndTheHostObservesIt()
    {
        const int requestCount = 8193;
        var hostCancelled = new TestGate();
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (_, _, requests, sink, token) =>
            {
                for (var requestIndex = 0; requestIndex < requestCount; requestIndex++)
                {
                    sink(requestIndex, InlineContentOutcome.Returned, new byte[] { 1 });
                }

                sink(requests.Length - 1, InlineContentOutcome.Returned,
                    new byte[JournalBrokerHost.InlineContentBatchBytes]);
                WaitHandle.WaitAny([token.WaitHandle, TestContext.CancellationToken.WaitHandle]);
                if (token.IsCancellationRequested)
                {
                    hostCancelled.MarkEntered();
                }

                token.ThrowIfCancellationRequested();
            }
        }));
        using var cancellation = new CancellationTokenSource();
        Action cancel = cancellation.Cancel;
        var delivered = 0;
        var token = cancellation.Token;

        var read = broker.Process.ReadInlineContentAsync('C', 1, RequestsFor(requestCount + 1), (_, _, _) =>
        {
            delivered++;
            cancel();
        }, token);

        await Assert.ThrowsAsync<OperationCanceledException>(() => read.WaitAsync(TestContext.CancellationToken));
        await hostCancelled.Entered.WaitAsync(TestContext.CancellationToken);
        Assert.AreEqual(4096, delivered, "cancellation inside one buffered frame stops at the next bounded token check");
    }

    [TestMethod]
    public async Task ReadInlineContent_OneVolumesFailure_IsReportedToItsOwnCallerAndLeavesAnotherVolumesReadAlone()
    {
        var healthyEntered = new TestGate();
        var healthyMayFinish = new TestGate();
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (volume, _, requests, sink, _) =>
            {
                if (volume == 'D')
                {
                    healthyEntered.Entered.Wait(TestContext.CancellationToken);
                    throw new IOException("volume D could not be read");
                }

                healthyEntered.MarkEntered();
                healthyMayFinish.WaitForRelease();
                var index = 0;
                foreach (var _ in requests.Span)
                {
                    sink(index++, InlineContentOutcome.NotInline, []);
                }
            }
        }));
        var healthyLog = new AnswerLog();
        var healthy = broker.Process.ReadInlineContentAsync('C', 1, RequestsFor(2), healthyLog.Sink, CancellationToken.None);

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            broker.Process.ReadInlineContentAsync('D', 1, RequestsFor(1), new AnswerLog().Sink, CancellationToken.None)
                .WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual("volume D could not be read", failure.Message);
        Assert.IsFalse(healthy.IsCompleted, "C's read is still running while D has failed");
        healthyMayFinish.Release();
        await healthy.WaitAsync(TestContext.CancellationToken);

        Assert.HasCount(2, healthyLog.Answers);
        var volume = await broker.Process.QueryVolumeAsync('C', CancellationToken.None)
            .WaitAsync(TestContext.CancellationToken);
        Assert.AreEqual(Volume.MftValidDataLength, volume.MftValidDataLength, "the session still serves control requests");
    }

    [TestMethod]
    public async Task ReadInlineContent_SinkThrows_PropagatesItAndCancelsTheHostRead()
    {
        var hostCancelled = new TestGate();
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (_, _, _, sink, token) =>
            {
                // The second answer closes the first one's batch, so a frame reaches the client while the read continues.
                sink(0, InlineContentOutcome.Returned, new byte[600 * 1024]);
                sink(1, InlineContentOutcome.Returned, new byte[600 * 1024]);
                WaitHandle.WaitAny([token.WaitHandle, TestContext.CancellationToken.WaitHandle]);
                if (token.IsCancellationRequested)
                {
                    hostCancelled.MarkEntered();
                }
            }
        }));

        var exception = await Assert.ThrowsExactlyAsync<InvalidCastException>(() =>
            broker.Process.ReadInlineContentAsync('C', 1, RequestsFor(2),
                    (_, _, _) => throw new InvalidCastException("handler failed"), CancellationToken.None)
                .WaitAsync(TestContext.CancellationToken));

        Assert.AreEqual("handler failed", exception.Message);
        await hostCancelled.Entered.WaitAsync(TestContext.CancellationToken);
    }

    static async Task AwaitInlineContentReadAsync(Task readTask, InlineContentReadRecorder recorder,
        TimeProvider waitClock, CancellationToken cancellationToken)
    {
        try
        {
            await readTask.WaitAsync(GuardInterval, waitClock, cancellationToken);
        }
        catch (TimeoutException timeout) when (!ReferenceEquals(timeout, readTask.Exception?.InnerException))
        {
            Assert.Fail(recorder.FormatGuardFailure(GuardInterval, readTask.Status));
        }
    }

    static void AssertGuardFailureMessage(string message)
    {
        var lines = message.Split('\n', StringSplitOptions.TrimEntries);
        var channel0 = lines.Single(line => line.StartsWith("channel[0]: ", StringComparison.Ordinal));
        var channel1 = lines.Single(line => line.StartsWith("channel[1]: ", StringComparison.Ordinal));
        var runtime = lines.Single(line => line.StartsWith("runtime: ", StringComparison.Ordinal));

        string[] stageLabels =
        [
            "control OpenChannel write start=",
            "first operation-stream write start (after handshake and request serialization)=",
            "request flush=",
            "first InlineContentBatch received=",
            "InlineContentCompleted received="
        ];

        var previousStep = 0L;
        foreach (var label in stageLabels[..4])
        {
            var value = ExtractField(channel0, label, ',');
            Assert.AreNotEqual("not reached", value, $"channel[0] {label} should be recorded");
            Assert.IsTrue(value.StartsWith("step ", StringComparison.Ordinal),
                $"channel[0] {label} should hold a step number, got '{value}'");
            Assert.IsTrue(long.TryParse(value[5..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var step),
                $"channel[0] {label} should hold a step number, got '{value}'");
            Assert.IsGreaterThan(previousStep, step,
                $"channel[0] {label} should follow step {previousStep}, got '{value}'");
            previousStep = step;
        }

        Assert.AreEqual("not reached", ExtractField(channel0, stageLabels[4], ','));
        foreach (var label in stageLabels)
        {
            Assert.AreEqual("not reached", ExtractField(channel1, label, ','),
                $"unopened channel[1] {label} should say not reached");
        }

        Assert.IsTrue(int.TryParse(ExtractField(runtime, "GC collection deltas gen0=", ','), NumberStyles.Integer, CultureInfo.InvariantCulture, out _));
        Assert.IsTrue(int.TryParse(ExtractField(runtime, "gen1=", ','), NumberStyles.Integer, CultureInfo.InvariantCulture, out _));
        Assert.IsTrue(int.TryParse(ExtractField(runtime, "gen2=", ';'), NumberStyles.Integer, CultureInfo.InvariantCulture, out _));
        Assert.IsTrue(long.TryParse(ExtractField(runtime, "GC HeapSizeBytes (last GC)=", ';'), NumberStyles.Integer, CultureInfo.InvariantCulture, out _));
        Assert.IsTrue(int.TryParse(ExtractField(runtime, "ThreadPool.ThreadCount=", ';'), NumberStyles.Integer, CultureInfo.InvariantCulture, out _));
        Assert.IsTrue(long.TryParse(ExtractField(runtime, "ThreadPool.PendingWorkItemCount=", ';'), NumberStyles.Integer, CultureInfo.InvariantCulture, out _));
    }

    static string ExtractField(string line, string prefix, char delimiter)
    {
        var start = line.IndexOf(prefix, StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, start, $"Missing '{prefix}' in '{line}'");
        var valueStart = start + prefix.Length;
        var end = line.IndexOf(delimiter, valueStart);
        return (end < 0 ? line[valueStart..] : line[valueStart..end]).Trim();
    }

    sealed class PartialPrefixReadStream(Stream inner, int chunkedReadCount, int maximumBytesPerRead) : DelegatingStream(inner)
    {
        int _remainingChunkedReads = chunkedReadCount;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var limit = Interlocked.Decrement(ref _remainingChunkedReads) >= 0
                ? Math.Min(buffer.Length, maximumBytesPerRead)
                : buffer.Length;
            return Inner.ReadAsync(buffer[..limit], cancellationToken);
        }
    }

    sealed class InlineContentReadRecorder
    {
        readonly ChannelMilestones[] _channels = [new(), new()];
        long _lastStep;
        int _baselineGeneration0;
        int _baselineGeneration1;
        int _baselineGeneration2;
        int _controlOpenChannels;
        int _openedOperationStreams;

        public ChannelMilestones Channel(int index) => _channels[index];

        public void Start()
        {
            _baselineGeneration0 = GC.CollectionCount(0);
            _baselineGeneration1 = GC.CollectionCount(1);
            _baselineGeneration2 = GC.CollectionCount(2);
            Volatile.Write(ref _lastStep, 0L);
        }

        // Milestones are ordered by step number, not by elapsed time: the report says which came first.
        public long NextStep() => Interlocked.Increment(ref _lastStep);

        public Stream WrapClientStream(string pipeName, Stream inner)
        {
            if (pipeName == InMemoryBrokerPipes.ControlPipeName)
            {
                return new ControlWriteRecordingStream(inner, this);
            }

            var channelIndex = Interlocked.Increment(ref _openedOperationStreams) - 1;
            return channelIndex < _channels.Length
                ? new OperationRecordingStream(inner, this, _channels[channelIndex])
                : inner;
        }

        public void RecordControlOpenChannelStart(long step)
        {
            var channelIndex = Interlocked.Increment(ref _controlOpenChannels) - 1;
            if (channelIndex < _channels.Length)
            {
                _channels[channelIndex].RecordOpenChannelWriteStart(step);
            }
        }

        public string FormatGuardFailure(TimeSpan guardTimeout, TaskStatus readStatus)
        {
            var channel0 = _channels[0].Format(0);
            var channel1 = _channels[1].Format(1);
            var generation0Delta = GC.CollectionCount(0) - _baselineGeneration0;
            var generation1Delta = GC.CollectionCount(1) - _baselineGeneration1;
            var generation2Delta = GC.CollectionCount(2) - _baselineGeneration2;
            var heapSizeBytes = GC.GetGCMemoryInfo().HeapSizeBytes;
            var threadCount = ThreadPool.ThreadCount;
            var pendingWorkItemCount = ThreadPool.PendingWorkItemCount;

            return string.Create(CultureInfo.InvariantCulture,
                $"Inline-content read timed out after {guardTimeout.TotalMilliseconds:F1} ms (read task {readStatus}).\n" +
                $"{channel0}\n" +
                $"{channel1}\n" +
                $"runtime: GC collection deltas gen0={generation0Delta}, gen1={generation1Delta}, gen2={generation2Delta}; " +
                $"GC HeapSizeBytes (last GC)={heapSizeBytes}; " +
                $"ThreadPool.ThreadCount={threadCount}; " +
                $"ThreadPool.PendingWorkItemCount={pendingWorkItemCount}");
        }
    }

    sealed class ChannelMilestones
    {
        const long NotReached = -1;
        long _openChannelWriteStartStep = NotReached;
        long _firstOperationWriteStartStep = NotReached;
        long _requestFlushedStep = NotReached;
        long _firstBatchReceivedStep = NotReached;
        long _completedReceivedStep = NotReached;

        public bool HasOpenChannelWriteStarted => Interlocked.Read(ref _openChannelWriteStartStep) != NotReached;
        public bool HasFirstOperationWriteStarted => Interlocked.Read(ref _firstOperationWriteStartStep) != NotReached;
        public bool HasRequestFlushed => Interlocked.Read(ref _requestFlushedStep) != NotReached;
        public bool HasFirstBatchReceived => Interlocked.Read(ref _firstBatchReceivedStep) != NotReached;
        public bool HasCompletedReceived => Interlocked.Read(ref _completedReceivedStep) != NotReached;

        public void RecordOpenChannelWriteStart(long step) =>
            Interlocked.CompareExchange(ref _openChannelWriteStartStep, step, NotReached);

        public void RecordFirstOperationWriteStart(long step) =>
            Interlocked.CompareExchange(ref _firstOperationWriteStartStep, step, NotReached);

        public void RecordRequestFlushed(long step) =>
            Interlocked.CompareExchange(ref _requestFlushedStep, step, NotReached);

        public void RecordFirstBatchReceived(long step) =>
            Interlocked.CompareExchange(ref _firstBatchReceivedStep, step, NotReached);

        public void RecordCompletedReceived(long step) =>
            Interlocked.CompareExchange(ref _completedReceivedStep, step, NotReached);

        public string Format(int channelIndex) =>
            $"channel[{channelIndex}]: " +
            $"control OpenChannel write start={FormatStage(ref _openChannelWriteStartStep)}, " +
            $"first operation-stream write start (after handshake and request serialization)={FormatStage(ref _firstOperationWriteStartStep)}, " +
            $"request flush={FormatStage(ref _requestFlushedStep)}, " +
            $"first InlineContentBatch received={FormatStage(ref _firstBatchReceivedStep)}, " +
            $"InlineContentCompleted received={FormatStage(ref _completedReceivedStep)}";

        static string FormatStage(ref long stepField)
        {
            var step = Interlocked.Read(ref stepField);
            return step == NotReached
                ? "not reached"
                : string.Create(CultureInfo.InvariantCulture, $"step {step}");
        }
    }

    sealed class ControlWriteRecordingStream(Stream inner, InlineContentReadRecorder recorder) : DelegatingStream(inner)
    {
        FrameStreamScanner _scanner = new(recorder, (kind, startedStep) =>
        {
            if (kind == BrokerFrameKind.OpenChannel)
            {
                recorder.RecordControlOpenChannelStart(startedStep);
            }
        }, frameCompleted: null);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _scanner.Advance(buffer.Span);
            return Inner.WriteAsync(buffer, cancellationToken);
        }
    }

    sealed class OperationRecordingStream(Stream inner, InlineContentReadRecorder recorder, ChannelMilestones milestones)
        : DelegatingStream(inner)
    {
        FrameStreamScanner _scanner = new(recorder, frameStarted: null, (kind, completedStep) =>
        {
            if (kind == BrokerFrameKind.InlineContentBatch)
            {
                milestones.RecordFirstBatchReceived(completedStep);
            }
            else if (kind == BrokerFrameKind.InlineContentCompleted)
            {
                milestones.RecordCompletedReceived(completedStep);
            }
        });

        bool _wroteRequest;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            milestones.RecordFirstOperationWriteStart(recorder.NextStep());
            await Inner.WriteAsync(buffer, cancellationToken);
            Volatile.Write(ref _wroteRequest, true);
        }

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            await Inner.FlushAsync(cancellationToken);
            if (Volatile.Read(ref _wroteRequest))
            {
                milestones.RecordRequestFlushed(recorder.NextStep());
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await Inner.ReadAsync(buffer, cancellationToken);
            if (count > 0)
            {
                _scanner.Advance(buffer.Span[..count]);
            }

            return count;
        }
    }

    struct FrameStreamScanner(InlineContentReadRecorder recorder,
        Action<BrokerFrameKind, long>? frameStarted,
        Action<BrokerFrameKind, long>? frameCompleted)
    {
        int _headerBytes;
        uint _headerAccumulator;
        int _remainingBytes;
        bool _awaitingKind;
        bool _malformed;
        long _frameStartStep;
        BrokerFrameKind _currentKind;

        public void Advance(ReadOnlySpan<byte> data)
        {
            var index = 0;
            while (!_malformed && index < data.Length)
            {
                if (_headerBytes < sizeof(int))
                {
                    ConsumeHeaderByte(data[index++]);
                    continue;
                }

                if (_awaitingKind)
                {
                    _currentKind = (BrokerFrameKind)data[index];
                    _awaitingKind = false;
                    frameStarted?.Invoke(_currentKind, _frameStartStep);
                }

                var consumed = Math.Min(_remainingBytes, data.Length - index);
                index += consumed;
                _remainingBytes -= consumed;
                if (_remainingBytes == 0)
                {
                    frameCompleted?.Invoke(_currentKind, recorder.NextStep());
                    _headerBytes = 0;
                }
            }
        }

        void ConsumeHeaderByte(byte nextByte)
        {
            if (_headerBytes == 0)
            {
                _frameStartStep = recorder.NextStep();
                _headerAccumulator = 0;
            }

            _headerAccumulator |= (uint)nextByte << (_headerBytes * 8);
            _headerBytes++;
            if (_headerBytes < sizeof(int))
            {
                return;
            }

            var totalLength = (int)_headerAccumulator;
            if (totalLength < 1 || totalLength > BrokerFrameStream.MaximumFrameLength)
            {
                _malformed = true;
                return;
            }

            _remainingBytes = totalLength;
            _awaitingKind = true;
        }
    }
}
