using System.Buffers;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// When a channel's own disposal, rather than the host, is what ended a wait for the next frame.
[TestClass]
public sealed class BrokerChannelClosureTests
{
    public TestContext TestContext { get; set; } = null!;

    static long LengthOf(BrokerFrame frame)
    {
        var buffer = new ArrayBufferWriter<byte>();
        BrokerProtocol.Write(buffer, frame);
        return buffer.WrittenCount;
    }

    [TestMethod]
    public async Task IsOwnClose_IsTrueOnlyForAClosedChannelsCancelledOrDisposedRead()
    {
        await using var pair = new InMemoryPipePair();
        var listener = new BrokerPipeListener("pipe", _ => Task.FromCanceled<Stream>(new CancellationToken(true)), () => ValueTask.CompletedTask);
        var channel = new BrokerVolumeChannel('C', listener, pair.Client, "closure-test", _ => { },
            new FakeTimeProvider());
        var cancelled = new BrokerChannelLostException('C', "cut off", new OperationCanceledException());
        var disposed = new BrokerChannelLostException('C', "cut off", new ObjectDisposedException("stream"));
        var peerFailure = new BrokerChannelLostException('C', "peer failed", new IOException("broken"));
        var uncaused = new BrokerChannelLostException('C', "no cause");

        Assert.IsFalse(channel.IsOwnClose(cancelled), "an open channel's read was not cut off by its own close");
        await channel.DisposeAsync();

        Assert.IsTrue(channel.IsOwnClose(cancelled));
        Assert.IsTrue(channel.IsOwnClose(disposed));
        Assert.IsFalse(channel.IsOwnClose(peerFailure));
        Assert.IsFalse(channel.IsOwnClose(uncaused));
    }

    [TestMethod]
    public async Task ReadInlineContent_ChannelClosedMidFrameAfterCompletion_IsALostChannelNotACleanFinish()
    {
        var reads = new ReadCounter();
        await using var broker = new ScriptedBroker(
            wrapClientVolumePipe: (_, stream) => reads.Wrap(stream), cancellationToken: TestContext.CancellationToken);
        var batch = new InlineContentBatchFrame(
            [new BrokerInlineContentAnswer(0, InlineContentOutcome.NotInline, 0, 0)], ReadOnlyMemory<byte>.Empty);
        var completed = new InlineContentCompletedFrame();
        var read = broker.Process.ReadInlineContentAsync('C', 1, new[] { new MftRecordReadRequest(10, 1) },
            (_, _, _) => { }, CancellationToken.None);
        await using var pipe = await broker.AcceptChannelAsync().WaitAsync(TestContext.CancellationToken);
        await HostChannelHarness.ReadFrameAsync<ReadInlineContentFrame>(pipe, TestContext.CancellationToken)
            .WaitAsync(TestContext.CancellationToken);
        await HostChannelHarness.WriteFrameAsync(pipe, batch, TestContext.CancellationToken);
        await HostChannelHarness.WriteFrameAsync(pipe, completed, TestContext.CancellationToken);
        // Two bytes of the next frame's length prefix: the client has started a frame it will never finish.
        await pipe.WriteAsync(new byte[] { 1, 0 }, TestContext.CancellationToken);
        await pipe.FlushAsync(TestContext.CancellationToken);
        await reads.WhenReadPendingAfter(LengthOf(batch) + LengthOf(completed) + 2)
            .WaitAsync(TestContext.CancellationToken);

        await broker.Process.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken);

        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            read.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual(new VolumeKey('C'), lost.Volume);
        Assert.Contains("closed while a read was pending", lost.Message);
    }
}
