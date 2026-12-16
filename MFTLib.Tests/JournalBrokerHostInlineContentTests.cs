using System.Buffers;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The host's side of an inline content channel, spoken to in raw frames: the batches, the completion, the errors, the
// cancellation a closed pipe causes, and the liveness a frame write counts as.
[TestClass]
public sealed class JournalBrokerHostInlineContentTests
{
    static readonly byte[] SmallContent = [1, 2, 3];

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Request_IsReadOnTheChannelsVolumeAndEveryAnswerArrivesBeforeTheCompletion()
    {
        VolumeKey? readVolume = null;
        MftRecordReadRequest[]? readRequests = null;
        var host = BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (volume, _, requests, sink, _) =>
            {
                readVolume = volume;
                readRequests = requests.ToArray();
                // Answers name request indices within the frame, here out of order.
                sink(2, InlineContentOutcome.Unreadable, []);
                sink(0, InlineContentOutcome.Returned, SmallContent);
                sink(1, InlineContentOutcome.NotInline, []);
            }
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);
        MftRecordReadRequest[] sent = [new(5, 1), new(6, 2), new(7, 3)];

        var pipe = await harness.OpenInlineContentChannelAsync('D', sent);
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.AreEqual(new VolumeKey('D'), readVolume);
        Assert.AreSequenceEqual(sent, readRequests!);
        Assert.AreSequenceEqual([BrokerFrameKind.InlineContentBatch, BrokerFrameKind.InlineContentCompleted],
            [.. frames.Select(frame => frame.Kind)]);
        var batch = (InlineContentBatchFrame)frames[0];
        Assert.AreSequenceEqual(
            [
                new BrokerInlineContentAnswer(2, InlineContentOutcome.Unreadable, 0, 0),
                new BrokerInlineContentAnswer(0, InlineContentOutcome.Returned, 0, 3),
                new BrokerInlineContentAnswer(1, InlineContentOutcome.NotInline, 3, 0)
            ], batch.Answers);
        Assert.AreSequenceEqual(SmallContent, batch.Content.ToArray());
    }

    [TestMethod]
    public async Task VolumeSerialMismatch_FromTheVolumeAccess_RefusesTheReadBeforeAnyAnswer()
    {
        ulong? readSerial = null;
        var host = BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (_, serial, _, _, _) =>
            {
                readSerial = serial;
                throw new IOException("volume serial mismatch");
            }
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);
        var pipe = await harness.OpenChannelAsync('C');
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe,
            frame: new ReadInlineContentFrame(new[] { new MftRecordReadRequest(5, 1) }, 0xA1B2C3D4));

        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.AreEqual(0xA1B2C3D4u, readSerial);
        var error = (ErrorFrame)Assert.ContainsSingle(frames);
        Assert.AreEqual("volume serial mismatch", error.Message);
    }

    [TestMethod]
    public async Task Answers_PastTheBatchSizeSplitIntoBatchesThatEachStayUnderIt()
    {
        const int answerCount = 5;
        var content = new byte[400 * 1024];
        var host = BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (_, _, requests, sink, _) =>
            {
                var requestIndex = 0;
                foreach (var _ in requests.Span)
                {
                    sink(requestIndex++, InlineContentOutcome.Returned, content);
                }
            }
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);
        var requests = Enumerable.Range(0, answerCount).Select(index => new MftRecordReadRequest(index, 1)).ToArray();

        var pipe = await harness.OpenInlineContentChannelAsync('C', requests);
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        var batches = frames.OfType<InlineContentBatchFrame>().ToArray();
        Assert.AreSequenceEqual([2, 2, 1], [.. batches.Select(batch => batch.Answers.Length)]);
        Assert.IsTrue(batches.All(batch => batch.Content.Length <= JournalBrokerHost.InlineContentBatchBytes));
        Assert.AreSequenceEqual(Enumerable.Range(0, answerCount),
            batches.SelectMany(batch => batch.Answers).Select(answer => answer.RequestIndex).Order());
        Assert.AreEqual(BrokerFrameKind.InlineContentCompleted, frames[^1].Kind);
    }

    [TestMethod]
    public async Task Answers_WhosePerAnswerMetadataAloneCrossesTheBatchSize_SplitByEncodedAnswerSize()
    {
        const int answerCount = 120_000;
        var host = BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (_, _, requests, sink, _) =>
            {
                var requestIndex = 0;
                foreach (var _ in requests.Span)
                {
                    sink(requestIndex++, InlineContentOutcome.NotInline, []);
                }
            }
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);
        var requests = Enumerable.Range(0, answerCount).Select(index => new MftRecordReadRequest(index, 1)).ToArray();

        var pipe = await harness.OpenInlineContentChannelAsync('C', requests);
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        var batches = frames.OfType<InlineContentBatchFrame>().ToArray();
        var encodedSizes = batches.Select(batch => batch.Answers
            .Sum(answer => BrokerProtocol.InlineContentAnswerBytes(answer.Length))).ToArray();
        var perBatchAnswers = JournalBrokerHost.InlineContentBatchBytes / BrokerProtocol.InlineContentAnswerBytes(0);
        Assert.AreSequenceEqual([perBatchAnswers, answerCount - perBatchAnswers],
            batches.Select(batch => batch.Answers.Length), "no content at all, yet two batches");
        Assert.IsTrue(encodedSizes.All(size => size <= JournalBrokerHost.InlineContentBatchBytes),
            "every batch's encoded answers fit the batch size");
        Assert.IsTrue(batches.All(batch => batch.Content.IsEmpty), "the size came from metadata, not content");
        Assert.AreEqual(BrokerFrameKind.InlineContentCompleted, frames[^1].Kind);
    }

    [TestMethod]
    public async Task ReadFailure_WritesAnErrorWithTheMessageAndNoCompletion()
    {
        var host = BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (_, _, _, sink, _) =>
            {
                sink(0, InlineContentOutcome.Returned, SmallContent);
                throw new IOException("volume vanished");
            }
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);

        var pipe = await harness.OpenInlineContentChannelAsync('C', [new MftRecordReadRequest(5, 1)]);
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        var error = (ErrorFrame)Assert.ContainsSingle(frames);
        Assert.AreEqual("volume vanished", error.Message);
        await harness.SendControlAsync(new QueryVolumeFrame(90, 'C'));
        Assert.AreEqual(90u, (await harness.ReadControlAsync<VolumeInfoFrame>()).RequestId, "The session keeps serving after one channel's failure.");
    }

    [TestMethod]
    public async Task RequestOutOfAscendingOrder_WritesAMalformedRequestErrorAndNeverReads()
    {
        var reads = 0;
        var host = BrokerHostFactory.Create(new() { ReadInlineContent = (_, _, _, _, _) => reads++ });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);
        var pipe = await harness.OpenChannelAsync('C');
        var buffer = new ArrayBufferWriter<byte>();
        BrokerProtocol.Write(buffer, new ReadInlineContentFrame(new[] { new MftRecordReadRequest(9, 1), new MftRecordReadRequest(8, 1) }, 0xA1B2C3D4));
        var ascending = buffer.WrittenSpan.ToArray();

        await HostChannelHarness.WriteRawAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, write: writer => writer.Write(ascending));
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        var error = (ErrorFrame)Assert.ContainsSingle(frames);
        Assert.Contains("malformed", error.Message);
        Assert.AreEqual(0, reads);
    }

    [TestMethod]
    public async Task ClientClosingItsPipe_CancelsTheReadWithoutAnyFrame()
    {
        var entered = new TestGate();
        var cancelled = new TestGate();
        var host = BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (_, _, _, _, token) =>
            {
                entered.MarkEntered();
                token.WaitHandle.WaitOne();
                if (token.IsCancellationRequested)
                {
                    cancelled.MarkEntered();
                }

                token.ThrowIfCancellationRequested();
            }
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);
        var pipe = await harness.OpenInlineContentChannelAsync('C', [new MftRecordReadRequest(5, 1)]);
        await entered.Entered.WaitAsync(TestContext.CancellationToken);

        await pipe.DisposeAsync();

        await cancelled.Entered.WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task Request_ReadThatAnswersNothing_CompletesWithoutAnyBatch()
    {
        var host = BrokerHostFactory.Create(new() { ReadInlineContent = (_, _, _, _, _) => { } });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);

        var pipe = await harness.OpenInlineContentChannelAsync('D', [new MftRecordReadRequest(5, 1)]);
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.AreSequenceEqual([BrokerFrameKind.InlineContentCompleted], [.. frames.Select(frame => frame.Kind)]);
    }
}
