using System.Buffers;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The control pipe's writer queue, its Stalled frame, and a channel whose connection never arrives
// before the process ends.
public partial class BrokerProcessTests
{
    [TestMethod]
    public async Task ControlWrite_CallerCancelsWhileWaitingForTheWriteLock_SendsNothingAndReleasesItsId()
    {
        var control = new SplitFrameWrite(splitWriteNumber: 1);
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken, wrapClientControl: control.Wrap);
        var holding = broker.Process.QueryVolumeAsync('C', CancellationToken.None);
        await control.Gate.Entered.WaitAsync(TestContext.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        var waiting = broker.Process.QueryVolumeAsync('D', cancellation.Token);
        Assert.AreEqual(2, broker.Process.Hooks.PendingRequestCount);

        await cancellation.CancelAsync();

        await AssertCancelledAsync(waiting);
        Assert.AreEqual(1, broker.Process.Hooks.PendingRequestCount,
            "A request that never started writing keeps no id: nothing was sent, so no reply can come.");
        control.Gate.Release();
        Assert.AreEqual(BrokerFrameKind.QueryVolume, (await broker.ReadRequestAsync()).Kind);
        await broker.CloseControlAsync();
        await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => holding.WaitAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task ControlWrite_CallerCancelsAfterWinningTheWriteLock_SendsNothingAndReleasesItsId()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        broker.Process.Hooks.AfterControlWriteLockAcquired = cancellation.Cancel;

        var cancelled = broker.Process.QueryVolumeAsync('C', cancellation.Token);

        await AssertCancelledAsync(cancelled);
        Assert.AreEqual(0, broker.Process.Hooks.PendingRequestCount,
            "Cancellation before the frame starts writing sends nothing, so the id is released.");
        broker.Process.Hooks.AfterControlWriteLockAcquired = null;
        var next = broker.Process.QueryVolumeAsync('D', CancellationToken.None);
        var request = await broker.ReadRequestAsync();
        Assert.AreEqual(BrokerFrameKind.QueryVolume, request.Kind, "The first frame on the pipe is the next request's.");
        await broker.CloseControlAsync().AsTask().WaitAsync(TestContext.CancellationToken);
        await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => next.WaitAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task ControlReply_CancelledRequestDoesNotAnswerAnotherPendingRequest()
    {
        var token = TestContext.CancellationToken;
        var controlReads = new ReadCounter();
        await using var broker = new ScriptedBroker(cancellationToken: token, wrapClientControl: controlReads.Wrap);
        using var cancellation = new CancellationTokenSource();
        var cancelled = broker.Process.QueryVolumeAsync('C', cancellation.Token);
        var cancelledRequest = await broker.ReadRequestAsync<QueryVolumeFrame>();
        await cancellation.CancelAsync();
        await AssertCancelledAsync(cancelled);

        var pending = broker.Process.QueryVolumeAsync('D', token);
        var pendingRequest = await broker.ReadRequestAsync<QueryVolumeFrame>();
        Assert.AreNotEqual(cancelledRequest.RequestId, pendingRequest.RequestId);
        Assert.AreEqual(2, broker.Process.Hooks.PendingRequestCount);

        var lateReply = new VolumeInfoFrame(cancelledRequest.RequestId, 1024, 10240);
        var encoded = new ArrayBufferWriter<byte>();
        BrokerProtocol.Write(encoded, lateReply);
        await broker.WriteControlAsync(lateReply);
        await controlReads.WhenReadPendingAfter(encoded.WrittenCount).WaitAsync(token);
        Assert.AreEqual(1, broker.Process.Hooks.PendingRequestCount);
        Assert.IsFalse(pending.IsCompleted, "The late reply must not settle the other request.");

        await broker.WriteControlAsync(new VolumeInfoFrame(pendingRequest.RequestId, 1024, 20480));
        Assert.AreEqual(20480L, (await pending.WaitAsync(token)).MftValidDataLength);
        Assert.IsFalse(broker.Process.Ended.IsCompleted);
    }

    [TestMethod]
    public async Task ControlPipe_StalledFrame_EndsProcessWithHostMessage()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var ended = broker.Process.Ended;
        var pending = broker.Process.QueryVolumeAsync('C', CancellationToken.None);
        await broker.ReadRequestAsync();

        await broker.WriteControlAsync(new StalledFrame("the broker stopped answering"));

        Assert.AreEqual("the broker stopped answering", await ended.WaitAsync(TestContext.CancellationToken));
        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => pending.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual("the broker stopped answering", lost.Message);
        await broker.Process.Ended.WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task ControlPipe_KnownReplyOfTheWrongKind_EndsProcessAndFailsEveryRequest()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var ended = broker.Process.Ended;
        var answered = broker.Process.QueryVolumeAsync('C', CancellationToken.None);
        var request = await broker.ReadRequestAsync<QueryVolumeFrame>();
        var pending = broker.Process.QueryVolumeAsync('D', CancellationToken.None);
        await broker.ReadRequestAsync();

        await broker.WriteControlAsync(new UsnJournalGrowthResultFrame(request.RequestId,
                new UsnJournalGrowthResult
                {
                    Outcome = UsnJournalGrowthOutcome.GrewAsRequested,
                    RequestedMaximumSize = 65536,
                    MaximumRecommendedSize = 65536,
                    JournalSettings = new UsnJournalSettings { MaximumSize = 65536, AllocationDelta = 4096 }
                }));

        var wrongReply = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            answered.WaitAsync(TestContext.CancellationToken));
        Assert.IsNull(wrongReply.Volume);
        Assert.Contains("UsnJournalGrowthResult instead of VolumeInfo", wrongReply.Message);
        Assert.AreEqual(wrongReply.Message, await ended.WaitAsync(TestContext.CancellationToken),
            "The process ends with the mismatch as its reason.");
        await broker.Process.Ended.WaitAsync(TestContext.CancellationToken);
        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => pending.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual(wrongReply.Message, lost.Message);
        await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            broker.Process.QueryVolumeAsync('E', CancellationToken.None).WaitAsync(TestContext.CancellationToken));
        await broker.Process.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task OpenChannel_AcknowledgedThenProcessEnds_FailsWithChannelLostNamingTheProcess()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var open = broker.Process.OpenChannelAsync('C', new StartWatchFrame(Armed),
            CancellationToken.None);
        var request = await broker.ReadRequestAsync<OpenChannelFrame>();

        // The host acknowledged and never connected; then the process ends while the client waits.
        await broker.WriteControlAsync(new ChannelOpenedFrame(request.RequestId));
        await broker.CloseControlAsync();

        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => open.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual('C', lost.Volume);
        Assert.Contains("the broker process ended", lost.Message);
    }
}
