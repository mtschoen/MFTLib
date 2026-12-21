using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The client's inline content read over an in-process host: answers, chunking, cancellation and error isolation.
// The test-local two-channel stream recorders these tests use live in BrokerProcessTests.InlineContentRecording.cs.
public partial class BrokerProcessTests
{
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
    public async Task ReadInlineContent_HeartbeatBeforeTheFirstBatch_IsNotABatchMilestone()
    {
        var hostClock = new FakeTimeProvider();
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
                    sendBatch.WaitForRelease(TestContext.CancellationToken);
                    sink(0, InlineContentOutcome.Returned, new byte[600 * 1024]);
                    sink(1, InlineContentOutcome.Returned, new byte[600 * 1024]);
                    finishRead.WaitForRelease(TestContext.CancellationToken);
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
                healthyMayFinish.WaitForRelease(TestContext.CancellationToken);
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
}
