using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The client's checks of an inline content channel's answers, against a scripted host that writes frames a real host
// never would: each answer names a request index within its chunk, every index is answered once, and success needs
// InlineContentCompleted and then the channel's clean close. Earlier valid answers reach the sink before a later
// answer fails the read.
public partial class BrokerProcessTests
{
    [TestMethod]
    [DataRow(-1)]
    [DataRow(2)]
    public async Task ReadInlineContent_AnswerIndexOutsideTheChunk_IsALostChannelAfterTheEarlierAnswer(int requestIndex)
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var (read, log) = await StartScriptedInlineContentReadAsync(broker, requestCount: 2, async pipe =>
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: NotInlineBatch(1, requestIndex)));

        var exception = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            read.WaitAsync(TestContext.CancellationToken));

        Assert.Contains($"answered request index {requestIndex} outside its 2 requests", exception.Message);
        Assert.AreSequenceEqual([1], log.Answers.Select(answer => answer.RequestIndex),
            "the valid answer before the invalid one reached the sink, and the invalid one did not");
    }

    [TestMethod]
    public async Task ReadInlineContent_AnswerIndexRepeatedInALaterBatch_IsALostChannelAfterTheEarlierAnswers()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var (read, log) = await StartScriptedInlineContentReadAsync(broker, requestCount: 3, async pipe =>
        {
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: NotInlineBatch(0));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: NotInlineBatch(2, 0, 1));
        });

        var exception = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            read.WaitAsync(TestContext.CancellationToken));

        Assert.Contains("answered request index 0 twice", exception.Message);
        Assert.AreSequenceEqual([0, 2], log.Answers.Select(answer => answer.RequestIndex),
            "the duplicate and every answer after it never reached the sink");
    }

    [TestMethod]
    public async Task ReadInlineContent_CompletedWithARequestUnanswered_IsALostChannelAfterTheAnswersGiven()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var (read, log) = await StartScriptedInlineContentReadAsync(broker, requestCount: 2, async pipe =>
        {
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: NotInlineBatch(1));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new InlineContentCompletedFrame());
        });

        var exception = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            read.WaitAsync(TestContext.CancellationToken));

        Assert.Contains("completed with 1 requests unanswered", exception.Message);
        Assert.AreSequenceEqual([1], log.Answers.Select(answer => answer.RequestIndex));
    }

    [TestMethod]
    public async Task ReadInlineContent_EveryIndexAnsweredButTheChannelClosesBeforeCompletion_IsALostChannel()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var (read, log) = await StartScriptedInlineContentReadAsync(broker, requestCount: 2, async pipe =>
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: NotInlineBatch(0, 1)));

        var exception = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            read.WaitAsync(TestContext.CancellationToken));

        Assert.Contains("closed where InlineContentBatch or InlineContentCompleted was expected", exception.Message);
        Assert.AreSequenceEqual([0, 1], log.Answers.Select(answer => answer.RequestIndex),
            "answers are delivered as they arrive; completion and closure gate only success");
    }

    [TestMethod]
    public async Task ReadInlineContent_AFrameOtherThanAHeartbeatAfterCompletion_IsALostChannel()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var (read, _) = await StartScriptedInlineContentReadAsync(broker, requestCount: 1, async pipe =>
        {
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: NotInlineBatch(0));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new InlineContentCompletedFrame());
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new HeartbeatFrame());
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new InlineContentCompletedFrame());
        });

        var exception = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            read.WaitAsync(TestContext.CancellationToken));

        Assert.Contains("sent InlineContentCompleted where the channel to close after InlineContentCompleted", exception.Message);
    }

    [TestMethod]
    public async Task ReadInlineContent_UnorderedAnswersThenCompletionHeartbeatAndClose_DeliverEachToItsOwnIndex()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var (read, log) = await StartScriptedInlineContentReadAsync(broker, requestCount: 3, async pipe =>
        {
            // Each Returned answer carries one byte, 100 plus its own index, end to end in the frame's content.
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new InlineContentBatchFrame(
            [
                new BrokerInlineContentAnswer(2, InlineContentOutcome.Returned, 0, 1),
                new BrokerInlineContentAnswer(0, InlineContentOutcome.Returned, 1, 1)
            ], new byte[] { 102, 100 }));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: NotInlineBatch(1));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new InlineContentCompletedFrame());
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new HeartbeatFrame());
        });

        await read.WaitAsync(TestContext.CancellationToken);

        Assert.AreSequenceEqual([2, 0, 1], log.Answers.Select(answer => answer.RequestIndex), "arrival order is kept");
        var byIndex = log.Answers.OrderBy(answer => answer.RequestIndex).ToArray();
        Assert.AreSequenceEqual(
            [InlineContentOutcome.Returned, InlineContentOutcome.NotInline, InlineContentOutcome.Returned],
            byIndex.Select(answer => answer.Outcome));
        Assert.AreSequenceEqual(new byte[] { 100 }, byIndex[0].Content);
        Assert.IsEmpty(byIndex[1].Content);
        Assert.AreSequenceEqual(new byte[] { 102 }, byIndex[2].Content);
    }

    static InlineContentBatchFrame NotInlineBatch(params int[] requestIndices) => new(
        [.. requestIndices.Select(requestIndex => new BrokerInlineContentAnswer(requestIndex, InlineContentOutcome.NotInline, 0, 0))],
        ReadOnlyMemory<byte>.Empty);

    // Starts a read of requestCount requests, accepts its one channel as the host, checks the request frame, runs the
    // script on the host end of the channel's pipe, and then closes that end, as a host does after its last frame.
    async Task<(Task Read, AnswerLog Log)> StartScriptedInlineContentReadAsync(ScriptedBroker broker,
        int requestCount, Func<Stream, Task> script)
    {
        var log = new AnswerLog();
        var read = broker.Process.ReadInlineContentAsync('C', 1, RequestsFor(requestCount), log.Sink,
            CancellationToken.None);
        await using var pipe = await broker.AcceptChannelAsync().WaitAsync(TestContext.CancellationToken);
        var request = await HostChannelHarness.ReadFrameAsync<ReadInlineContentFrame>(pipe, TestContext.CancellationToken).WaitAsync(TestContext.CancellationToken);
        Assert.AreSequenceEqual(RequestsFor(requestCount), request.Requests.ToArray());
        await script(pipe);
        return (read, log);
    }

    [TestMethod]
    public async Task ReadInlineContent_AFrameThatIsNeitherABatchNorCompletion_IsALostChannelNamingTheFrame()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var (read, log) = await StartScriptedInlineContentReadAsync(broker, requestCount: 1, async pipe =>
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new CaughtUpFrame()));

        var exception = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            read.WaitAsync(TestContext.CancellationToken));

        Assert.Contains("sent CaughtUp where InlineContentBatch or InlineContentCompleted was expected", exception.Message);
        Assert.IsEmpty(log.Answers);
    }
}
