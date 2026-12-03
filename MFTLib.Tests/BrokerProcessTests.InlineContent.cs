using System.Diagnostics;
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
    sealed class AnswerLog
    {
        readonly object _gate = new();

        public List<(int Position, InlineContentOutcome Outcome, byte[] Content)> Answers { get; } = [];

        public InlineContentSink Sink => (position, outcome, content) =>
        {
            lock (_gate)
            {
                Answers.Add((position, outcome, content.ToArray()));
            }
        };
    }

    static InlineContentRequest[] RequestsFor(int count) =>
        [.. Enumerable.Range(0, count).Select(index => new InlineContentRequest(index, index + 10L, 1))];

    [TestMethod]
    public async Task ReadInlineContent_RoundTripsReturnedNotInlineSupersededAndUnreadableAnswers()
    {
        VolumeKey? readVolume = null;
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (volume, _, requests, sink, _) =>
            {
                readVolume = volume;
                foreach (var request in requests.Span)
                {
                    switch (request.RecordNumber % 4)
                    {
                        case 0:
                            sink(request.Position, InlineContentOutcome.Returned, BitConverter.GetBytes(request.RecordNumber));
                            break;
                        case 1:
                            sink(request.Position, InlineContentOutcome.NotInline, []);
                            break;
                        case 2:
                            sink(request.Position, InlineContentOutcome.Superseded, []);
                            break;
                        default:
                            sink(request.Position, InlineContentOutcome.Unreadable, []);
                            break;
                    }
                }
            }
        }));
        var log = new AnswerLog();

        await broker.Process.ReadInlineContentAsync('e', 1, RequestsFor(8), log.Sink, CancellationToken.None)
            .WaitAsync(HangGuard, TestContext.CancellationToken);

        Assert.AreEqual(new VolumeKey('E'), readVolume);
        var byPosition = log.Answers.OrderBy(answer => answer.Position).ToArray();
        Assert.AreSequenceEqual(Enumerable.Range(0, 8), byPosition.Select(answer => answer.Position));
        for (var position = 0; position < 8; position++)
        {
            var record = position + 10L;
            var (_, outcome, content) = byPosition[position];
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
            ReadInlineContent = (_, _, requests, sink, _) =>
            {
                sink(requests.Span[0].Position, InlineContentOutcome.Returned, []);
            }
        }));
        var log = new AnswerLog();

        await broker.Process.ReadInlineContentAsync('C', 1, RequestsFor(1), log.Sink, CancellationToken.None)
            .WaitAsync(HangGuard, TestContext.CancellationToken);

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

        await broker.Process.ReadInlineContentAsync('C', 1, ReadOnlyMemory<InlineContentRequest>.Empty,
            new AnswerLog().Sink, CancellationToken.None).WaitAsync(HangGuard, TestContext.CancellationToken);

        Assert.AreEqual(0, opens);
    }

    [TestMethod]
    public async Task ReadInlineContent_MoreRequestsThanOneFrameHolds_RunsOneChannelPerChunkInOrder()
    {
        const int chunkLimit = BrokerProtocol.MaximumInlineContentRequestsPerFrame;
        var chunks = new List<(long First, int Length)>();
        var recorder = new InlineContentReadRecorder();
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (_, _, requests, sink, _) =>
            {
                lock (chunks)
                {
                    chunks.Add((requests.Span[0].RecordNumber, requests.Length));
                }

                foreach (var request in requests.Span)
                {
                    sink(request.Position, InlineContentOutcome.NotInline, []);
                }
            }
        }), wrapClientStream: recorder.WrapClientStream);
        var requests = RequestsFor(chunkLimit + 1);
        var answered = new bool[requests.Length];
        var duplicates = 0;

        recorder.Start();
        var readTask = broker.Process.ReadInlineContentAsync('C', 1, requests, (position, _, _) =>
        {
            duplicates += answered[position] ? 1 : 0;
            answered[position] = true;
        }, CancellationToken.None);
        await AwaitInlineContentReadAsync(readTask, recorder, TimeProvider.System, TestContext.CancellationToken);

        Assert.AreSequenceEqual([(10L, chunkLimit), (10L + chunkLimit, 1)], chunks,
            "the first frame holds the most requests the limit allows, and the last request needs a second channel");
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
                ReadInlineContent = (_, _, requests, sink, _) =>
                {
                    hostEntered.MarkEntered();
                    sendBatch.WaitForRelease();
                    sink(requests.Span[0].Position, InlineContentOutcome.Returned, new byte[600 * 1024]);
                    sink(requests.Span[1].Position, InlineContentOutcome.Returned, new byte[600 * 1024]);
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
        var readTask = broker.Process.ReadInlineContentAsync('C', 1, RequestsFor(2), (position, _, _) =>
        {
            if (position == 0)
            {
                firstBatchDelivered.MarkEntered();
            }
        }, CancellationToken.None);

        try
        {
            await hostEntered.Entered.WaitAsync(HangGuard, TestContext.CancellationToken);
            hostClock.Advance(BrokerLiveness.HeartbeatInterval);
            await channelReads.WhenReadPendingAfter(5).WaitAsync(HangGuard, TestContext.CancellationToken);
            Assert.IsFalse(recorder.Channel(0).HasFirstBatchReceived, "a heartbeat frame is not a batch milestone");

            sendBatch.Release();
            await firstBatchDelivered.Entered.WaitAsync(HangGuard, TestContext.CancellationToken);

            var guardWait = AwaitInlineContentReadAsync(readTask, recorder, waitClock, TestContext.CancellationToken);
            await waitClock.TimerCreated(HangGuard).WaitAsync(HangGuard, TestContext.CancellationToken);
            waitClock.Advance(HangGuard);
            var failure = await Assert.ThrowsExactlyAsync<AssertFailedException>(() => guardWait);

            AssertGuardFailureMessage(failure.Message);
        }
        finally
        {
            sendBatch.Release();
            finishRead.Release();
            await readTask.WaitAsync(HangGuard, TestContext.CancellationToken);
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
            clock.Advance(HangGuard);
        }

        read.SetException(readTimeout);
        if (!guardFirst)
        {
            clock.Advance(HangGuard);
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
                foreach (var request in requests.Span[..requestCount])
                {
                    sink(request.Position, InlineContentOutcome.Returned, new byte[] { 1 });
                }

                sink(requests.Span[^1].Position, InlineContentOutcome.Returned,
                    new byte[JournalBrokerHost.InlineContentBatchBytes]);
                token.WaitHandle.WaitOne(HangGuard);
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

        await Assert.ThrowsAsync<OperationCanceledException>(() => read.WaitAsync(HangGuard, TestContext.CancellationToken));
        await hostCancelled.Entered.WaitAsync(HangGuard, TestContext.CancellationToken);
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
                    healthyEntered.Entered.Wait(HangGuard, CancellationToken.None);
                    throw new IOException("volume D could not be read");
                }

                healthyEntered.MarkEntered();
                healthyMayFinish.WaitForRelease();
                foreach (var request in requests.Span)
                {
                    sink(request.Position, InlineContentOutcome.NotInline, []);
                }
            }
        }));
        var healthyLog = new AnswerLog();
        var healthy = broker.Process.ReadInlineContentAsync('C', 1, RequestsFor(2), healthyLog.Sink, CancellationToken.None);

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            broker.Process.ReadInlineContentAsync('D', 1, RequestsFor(1), new AnswerLog().Sink, CancellationToken.None)
                .WaitAsync(HangGuard, TestContext.CancellationToken));
        Assert.AreEqual("volume D could not be read", failure.Message);
        Assert.IsFalse(healthy.IsCompleted, "C's read is still running while D has failed");
        healthyMayFinish.Release();
        await healthy.WaitAsync(HangGuard, TestContext.CancellationToken);

        Assert.HasCount(2, healthyLog.Answers);
        var volume = await broker.Process.QueryVolumeAsync('C', CancellationToken.None)
            .WaitAsync(HangGuard, TestContext.CancellationToken);
        Assert.AreEqual(Volume.MftValidDataLength, volume.MftValidDataLength, "the session still serves control requests");
    }

    [TestMethod]
    public async Task ReadInlineContent_SinkThrows_PropagatesItAndCancelsTheHostRead()
    {
        var hostCancelled = new TestGate();
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (_, _, requests, sink, token) =>
            {
                // The second answer closes the first one's batch, so a frame reaches the client while the read continues.
                sink(requests.Span[0].Position, InlineContentOutcome.Returned, new byte[600 * 1024]);
                sink(requests.Span[1].Position, InlineContentOutcome.Returned, new byte[600 * 1024]);
                token.WaitHandle.WaitOne(HangGuard);
                if (token.IsCancellationRequested)
                {
                    hostCancelled.MarkEntered();
                }
            }
        }));

        var exception = await Assert.ThrowsExactlyAsync<InvalidCastException>(() =>
            broker.Process.ReadInlineContentAsync('C', 1, RequestsFor(2),
                    (_, _, _) => throw new InvalidCastException("handler failed"), CancellationToken.None)
                .WaitAsync(HangGuard, TestContext.CancellationToken));

        Assert.AreEqual("handler failed", exception.Message);
        await hostCancelled.Entered.WaitAsync(HangGuard, TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task ReadInlineContent_HostAnswersAPositionNobodyAskedFor_IsALostChannel()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (_, _, requests, sink, _) =>
            {
                sink(requests.Span[0].Position, InlineContentOutcome.NotInline, []);
                sink(1, InlineContentOutcome.NotInline, []);
            }
        }));

        // Positions 0 and 2 are requested, so position 1 is inside the range but was never asked for.
        InlineContentRequest[] requested = [new(0, 10L, 1), new(2, 12L, 1)];
        var exception = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            broker.Process.ReadInlineContentAsync('C', 1, requested, new AnswerLog().Sink, CancellationToken.None)
                .WaitAsync(HangGuard, TestContext.CancellationToken));

        Assert.Contains("answered position 1 that", exception.Message);
    }

    [TestMethod]
    public async Task ReadInlineContent_HostAnswersAPositionTwice_IsALostChannel()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (_, _, requests, sink, _) =>
            {
                sink(requests.Span[0].Position, InlineContentOutcome.NotInline, []);
                sink(requests.Span[0].Position, InlineContentOutcome.NotInline, []);
            }
        }));

        await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            broker.Process.ReadInlineContentAsync('C', 1, RequestsFor(2), new AnswerLog().Sink, CancellationToken.None)
                .WaitAsync(HangGuard, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task ReadInlineContent_HostCompletesWithARequestUnanswered_IsALostChannel()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (_, _, requests, sink, _) =>
                sink(requests.Span[0].Position, InlineContentOutcome.NotInline, [])
        }));

        var exception = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            broker.Process.ReadInlineContentAsync('C', 1, RequestsFor(2), new AnswerLog().Sink, CancellationToken.None)
                .WaitAsync(HangGuard, TestContext.CancellationToken));

        Assert.Contains("unanswered", exception.Message);
    }

    static async Task AwaitInlineContentReadAsync(Task readTask, InlineContentReadRecorder recorder,
        TimeProvider waitClock, CancellationToken cancellationToken)
    {
        try
        {
            await readTask.WaitAsync(HangGuard, waitClock, cancellationToken);
        }
        catch (TimeoutException timeout) when (!ReferenceEquals(timeout, readTask.Exception?.InnerException))
        {
            Assert.Fail(recorder.FormatGuardFailure(HangGuard, readTask.Status));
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

        foreach (var label in stageLabels[..4])
        {
            var value = ExtractField(channel0, label, ',');
            Assert.AreNotEqual("not reached", value, $"channel[0] {label} should be recorded");
            Assert.IsTrue(value.EndsWith(" ms", StringComparison.Ordinal) &&
                          double.TryParse(value[..^3], NumberStyles.Float, CultureInfo.InvariantCulture, out _),
                $"channel[0] {label} should hold a millisecond value, got '{value}'");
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
        long _startTimestamp = Stopwatch.GetTimestamp();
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
            Volatile.Write(ref _startTimestamp, Stopwatch.GetTimestamp());
        }

        public long ElapsedTicks() =>
            Math.Max(0L, Stopwatch.GetElapsedTime(Volatile.Read(ref _startTimestamp)).Ticks);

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

        public void RecordControlOpenChannelStart(long elapsedTicks)
        {
            var channelIndex = Interlocked.Increment(ref _controlOpenChannels) - 1;
            if (channelIndex < _channels.Length)
            {
                _channels[channelIndex].RecordOpenChannelWriteStart(elapsedTicks);
            }
        }

        public string FormatGuardFailure(TimeSpan guardTimeout, TaskStatus readStatus)
        {
            var elapsedMilliseconds = TimeSpan.FromTicks(ElapsedTicks()).TotalMilliseconds;
            var channel0 = _channels[0].Format(0);
            var channel1 = _channels[1].Format(1);
            var generation0Delta = GC.CollectionCount(0) - _baselineGeneration0;
            var generation1Delta = GC.CollectionCount(1) - _baselineGeneration1;
            var generation2Delta = GC.CollectionCount(2) - _baselineGeneration2;
            var heapSizeBytes = GC.GetGCMemoryInfo().HeapSizeBytes;
            var threadCount = ThreadPool.ThreadCount;
            var pendingWorkItemCount = ThreadPool.PendingWorkItemCount;

            return string.Create(CultureInfo.InvariantCulture,
                $"Inline-content read timed out after {guardTimeout.TotalMilliseconds:F1} ms (elapsed {elapsedMilliseconds:F3} ms, read task {readStatus}).\n" +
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
        long _openChannelWriteStartTicks = NotReached;
        long _firstOperationWriteStartTicks = NotReached;
        long _requestFlushedTicks = NotReached;
        long _firstBatchReceivedTicks = NotReached;
        long _completedReceivedTicks = NotReached;

        public bool HasOpenChannelWriteStarted => Interlocked.Read(ref _openChannelWriteStartTicks) != NotReached;
        public bool HasFirstOperationWriteStarted => Interlocked.Read(ref _firstOperationWriteStartTicks) != NotReached;
        public bool HasRequestFlushed => Interlocked.Read(ref _requestFlushedTicks) != NotReached;
        public bool HasFirstBatchReceived => Interlocked.Read(ref _firstBatchReceivedTicks) != NotReached;
        public bool HasCompletedReceived => Interlocked.Read(ref _completedReceivedTicks) != NotReached;

        public void RecordOpenChannelWriteStart(long elapsedTicks) =>
            Interlocked.CompareExchange(ref _openChannelWriteStartTicks, elapsedTicks, NotReached);

        public void RecordFirstOperationWriteStart(long elapsedTicks) =>
            Interlocked.CompareExchange(ref _firstOperationWriteStartTicks, elapsedTicks, NotReached);

        public void RecordRequestFlushed(long elapsedTicks) =>
            Interlocked.CompareExchange(ref _requestFlushedTicks, elapsedTicks, NotReached);

        public void RecordFirstBatchReceived(long elapsedTicks) =>
            Interlocked.CompareExchange(ref _firstBatchReceivedTicks, elapsedTicks, NotReached);

        public void RecordCompletedReceived(long elapsedTicks) =>
            Interlocked.CompareExchange(ref _completedReceivedTicks, elapsedTicks, NotReached);

        public string Format(int channelIndex) =>
            $"channel[{channelIndex}]: " +
            $"control OpenChannel write start={FormatStage(ref _openChannelWriteStartTicks)}, " +
            $"first operation-stream write start (after handshake and request serialization)={FormatStage(ref _firstOperationWriteStartTicks)}, " +
            $"request flush={FormatStage(ref _requestFlushedTicks)}, " +
            $"first InlineContentBatch received={FormatStage(ref _firstBatchReceivedTicks)}, " +
            $"InlineContentCompleted received={FormatStage(ref _completedReceivedTicks)}";

        static string FormatStage(ref long ticksField)
        {
            var ticks = Interlocked.Read(ref ticksField);
            return ticks == NotReached
                ? "not reached"
                : string.Create(CultureInfo.InvariantCulture, $"{TimeSpan.FromTicks(ticks).TotalMilliseconds:F3} ms");
        }
    }

    sealed class ControlWriteRecordingStream(Stream inner, InlineContentReadRecorder recorder) : DelegatingStream(inner)
    {
        FrameStreamScanner _scanner = new(recorder, (kind, startedTicks) =>
        {
            if (kind == BrokerFrameKind.OpenChannel)
            {
                recorder.RecordControlOpenChannelStart(startedTicks);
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
        FrameStreamScanner _scanner = new(recorder, frameStarted: null, (kind, completedTicks) =>
        {
            if (kind == BrokerFrameKind.InlineContentBatch)
            {
                milestones.RecordFirstBatchReceived(completedTicks);
            }
            else if (kind == BrokerFrameKind.InlineContentCompleted)
            {
                milestones.RecordCompletedReceived(completedTicks);
            }
        });

        bool _wroteRequest;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            milestones.RecordFirstOperationWriteStart(recorder.ElapsedTicks());
            await Inner.WriteAsync(buffer, cancellationToken);
            Volatile.Write(ref _wroteRequest, true);
        }

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            await Inner.FlushAsync(cancellationToken);
            if (Volatile.Read(ref _wroteRequest))
            {
                milestones.RecordRequestFlushed(recorder.ElapsedTicks());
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
        long _frameStartTicks;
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
                    frameStarted?.Invoke(_currentKind, _frameStartTicks);
                }

                var consumed = Math.Min(_remainingBytes, data.Length - index);
                index += consumed;
                _remainingBytes -= consumed;
                if (_remainingBytes == 0)
                {
                    frameCompleted?.Invoke(_currentKind, recorder.ElapsedTicks());
                    _headerBytes = 0;
                }
            }
        }

        void ConsumeHeaderByte(byte nextByte)
        {
            if (_headerBytes == 0)
            {
                _frameStartTicks = recorder.ElapsedTicks();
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
