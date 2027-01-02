using System.Buffers;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BrokerProcessTests
{
    [TestMethod]
    public async Task Dispose_DuringScan_FailsScanWithChannelLostAndReleasesSection()
    {
        var scanning = new TestGate();
        var sourceCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ScanVolume = (_, _, _, _, _, cancellationToken) => WaitForCancellation(scanning, sourceCancelled, cancellationToken, TestContext.CancellationToken)
        }));

        var scan = broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
            null, CancellationToken.None);
        await scanning.Entered.WaitAsync(TestContext.CancellationToken);
        await broker.Process.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken);

        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => scan.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual('C', lost.Volume);
        await sourceCancelled.Task.WaitAsync(TestContext.CancellationToken);
        var section = broker.Sections.Single();
        AssertSectionReleased(section);
        Assert.AreEqual(1, section.Lifetime.DisposeCount, "a lifetime left over from an in-flight scan is disposed exactly once");
    }

    // The host abandons a channel whose operation ignores cancellation once its grace period ends,
    // and its exit then closes the host's end of the scan's pipe, so the pending read ends at EOF.
    // Dispose_DuringScanWithHostEndHeldOpen_... below is the case only the channel's disposal ends.
    [TestMethod]
    public async Task Dispose_DuringScanTheHostAbandons_FailsScanWithChannelLostAndReleasesSection()
    {
        var scanning = new TestGate();
        var hostClock = new TimerSignalingClock();
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            TimeProvider = hostClock,
            ScanVolume = (_, _, _, _, _, _) =>
            {
                scanning.MarkEntered();
                scanning.WaitForRelease(TestContext.CancellationToken);
                return [[BrokerHostFactory.Record(5, ".", 3)]];
            }
        }));
        try
        {
            var scan = broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
                null, CancellationToken.None);
            await scanning.Entered.WaitAsync(TestContext.CancellationToken);
            var dispose = broker.Process.DisposeAsync().AsTask();
            // The first host timer with this due time is the heartbeat sender's, created when the
            // session started; the second is the grace period the session's end starts.
            await hostClock.TimerCreated(BrokerLiveness.ControlClosedGracePeriod, occurrence: 2).WaitAsync(TestContext.CancellationToken);
            hostClock.Advance(BrokerLiveness.ControlClosedGracePeriod);
            await dispose.WaitAsync(TestContext.CancellationToken);

            var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => scan.WaitAsync(TestContext.CancellationToken));
            Assert.AreEqual('C', lost.Volume);
            AssertSectionReleased(broker.Sections.Single());
        }
        finally
        {
            scanning.Release();
        }
    }

    // Closing the control pipe can fail; disposal still closes every volume channel and joins the
    // control reader, and does not throw.
    [TestMethod]
    public async Task Dispose_ControlCloseThrows_CompletesTeardownWithoutThrowing()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken, wrapClientControl: stream => new ThrowOnAsyncDisposeStream(stream));
        var ended = broker.Process.Ended;
        var open = broker.Process.OpenChannelAsync('C', new StartWatchFrame(Armed),
            CancellationToken.None);
        await using var hostEnd = await broker.AcceptChannelAsync();
        Assert.AreEqual(BrokerFrameKind.StartWatch, (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: hostEnd))?.Kind);
        await open.WaitAsync(TestContext.CancellationToken);

        await broker.Process.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken);

        Assert.IsTrue(ended.IsCompleted, "The control reader was joined.");
        Assert.IsNull(await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: hostEnd), "The volume channel was closed first.");
    }

    // A closed in-memory pipe end fails reads and writes the way a closed named pipe does, so a
    // consumer on the harness sees the failure production would, not a stream-specific one.
    [TestMethod]
    public async Task HarnessPipe_AfterClose_ReadAndWriteThrowObjectDisposed()
    {
        var pipes = new InMemoryBrokerPipes(new BrokerTestHarnessOptions { TimeProvider = new FakeTimeProvider() }, null);
        var (client, host) = pipes.CreatePair("pipe");
        await using var hostEnd = host;
        await client.DisposeAsync();

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => client.ReadAsync(new byte[4], TestContext.CancellationToken).AsTask());
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => client.WriteAsync(new byte[4], TestContext.CancellationToken).AsTask());
    }

    // The scripted host keeps its end of the scan's pipe open and silent, and the client is already
    // blocked in the in-memory pipe's read for the frame after Cursor when the process is disposed.
    // Closing that pipe does not complete a read it holds, so the only thing that can end it is the
    // channel's own disposal cancelling it.
    [TestMethod]
    public async Task Dispose_DuringScanWithHostEndHeldOpen_EndsPendingReadWithChannelLost()
    {
        var clientReads = new ReadCounter();
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken, wrapClientVolumePipe: (_, stream) => clientReads.Wrap(stream));
        var scan = broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
            null, CancellationToken.None);
        await broker.AnswerQueryVolumeAsync(Volume);
        await using var hostEnd = await broker.AcceptChannelAsync();
        Assert.AreEqual(BrokerFrameKind.ArmAndScan, (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: hostEnd))?.Kind);
        var cursor = new ArrayBufferWriter<byte>();
        BrokerProtocol.Write(cursor, new CursorFrame(Armed));
        await hostEnd.WriteAsync(cursor.WrittenMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken);
        await hostEnd.FlushAsync(TestContext.CancellationToken).WaitAsync(TestContext.CancellationToken);
        await clientReads.WhenReadPendingAfter(cursor.WrittenCount).WaitAsync(TestContext.CancellationToken);

        await broker.Process.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken);

        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => scan.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual('C', lost.Volume);
        AssertSectionReleased(broker.Sections.Single());
    }

    // The host has written the scan's terminal frame and the client has read it, but the host's end
    // stays open: disposal while the client waits for EOF does not take the finished scan away.
    [TestMethod]
    public async Task Dispose_AfterTerminalFrameRead_ScanReturnsItsResult()
    {
        var clientReads = new ReadCounter();
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken, wrapClientVolumePipe: (_, stream) => clientReads.Wrap(stream));
        var scan = broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
            null, CancellationToken.None);
        await broker.AnswerQueryVolumeAsync(Volume);
        await using var hostEnd = await broker.AcceptChannelAsync();
        Assert.AreEqual(BrokerFrameKind.ArmAndScan, (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: hostEnd))?.Kind);
        var frames = new ArrayBufferWriter<byte>();
        BrokerProtocol.Write(frames, new CursorFrame(Armed));
        BrokerProtocol.Write(frames, new LinkCapacityFrame(0));
        BrokerProtocol.Write(frames, new ScanReadyFrame(0));
        BrokerProtocol.Write(frames, new ScanCompletedFrame());
        await hostEnd.WriteAsync(frames.WrittenMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken);
        await hostEnd.FlushAsync(TestContext.CancellationToken).WaitAsync(TestContext.CancellationToken);
        await clientReads.WhenRead(frames.WrittenCount).WaitAsync(TestContext.CancellationToken);

        await broker.Process.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken);

        var result = await scan.WaitAsync(TestContext.CancellationToken);
        using var block = result.Block;
        Assert.IsNull(result.CatchUpLoss);
        Assert.AreEqual(Armed, result.ArmedCursor);
    }

    // After the terminal frame the host starts another frame, and the client has read part of it and
    // waits for the rest when the process is disposed. The channel carried an illegal frame, so the
    // disposal cutting that read off does not leave the scan's result in place.
    [TestMethod]
    public async Task Dispose_WhileFrameAfterTerminalIsPartlyRead_FailsScanWithChannelLost()
    {
        var clientReads = new ReadCounter();
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken, wrapClientVolumePipe: (_, stream) => clientReads.Wrap(stream));
        var scan = broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
            null, CancellationToken.None);
        await broker.AnswerQueryVolumeAsync(Volume);
        await using var hostEnd = await broker.AcceptChannelAsync();
        Assert.AreEqual(BrokerFrameKind.ArmAndScan, (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: hostEnd))?.Kind);
        var frames = new ArrayBufferWriter<byte>();
        BrokerProtocol.Write(frames, new CursorFrame(Armed));
        BrokerProtocol.Write(frames, new LinkCapacityFrame(0));
        BrokerProtocol.Write(frames, new ScanReadyFrame(0));
        BrokerProtocol.Write(frames, new ScanCompletedFrame());
        var partialLengthPrefix = BitConverter.GetBytes(10)[..2];
        frames.Write(partialLengthPrefix);
        await hostEnd.WriteAsync(frames.WrittenMemory, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken);
        await hostEnd.FlushAsync(TestContext.CancellationToken).WaitAsync(TestContext.CancellationToken);
        await clientReads.WhenReadPendingAfter(frames.WrittenCount).WaitAsync(TestContext.CancellationToken);

        await broker.Process.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken);

        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => scan.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual('C', lost.Volume);
        AssertSectionReleased(broker.Sections.Single());
    }

    [TestMethod]
    public async Task Dispose_DuringChannelOpen_FailsOpenWithChannelLostAndClosesPipe()
    {
        var connectionGate = new TestGate();
        var controlReads = new ReadCounter();
        DisposalRecordingStream? clientPipe = null;
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken,
            wrapClientControl: controlReads.Wrap,
            wrapClientVolumePipe: (_, stream) => RecordClientPipe(stream, pipe => clientPipe = pipe),
            wrapPipeFactory: pipes => new ConnectedPipeGate(pipes, connectionGate));
        var open = broker.Process.OpenChannelAsync('C', new HeartbeatFrame(), CancellationToken.None);
        try
        {
            var request = await broker.ReadRequestAsync<OpenChannelFrame>();
            await using var hostPipe = await broker.Pipes.ConnectAsync(
                request.RequirePipeName(), CancellationToken.None).WaitAsync(TestContext.CancellationToken);
            await connectionGate.Entered.WaitAsync(TestContext.CancellationToken);
            Assert.IsNotNull(clientPipe);

            var reply = new ArrayBufferWriter<byte>();
            BrokerProtocol.Write(reply, new ChannelOpenedFrame(request.RequestId));
            await broker.WriteControlAsync(new ChannelOpenedFrame(request.RequestId));
            await controlReads.WhenReadPendingAfter(reply.WrittenCount).WaitAsync(TestContext.CancellationToken);
            Assert.AreEqual(0, broker.Process.Hooks.PendingRequestCount,
                "ChannelOpened has been routed before disposal.");
            Assert.IsFalse(open.IsCompleted);

            await broker.Process.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken);
            Assert.IsFalse(clientPipe.Disposed.IsCompleted,
                "The untracked listener is still owned by the pending open, not the disposal sweep.");
            connectionGate.Release();

            var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => open.WaitAsync(TestContext.CancellationToken));
            Assert.AreEqual('C', lost.Volume);
            Assert.Contains("the broker process was disposed", lost.Message);
            await clientPipe.Disposed.WaitAsync(TestContext.CancellationToken);
            Assert.IsNull(await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: hostPipe).WaitAsync(TestContext.CancellationToken),
                "The client disposed its connected pipe while the scripted host kept its end open, and tracking rejected the channel before its first request was written.");
        }
        finally
        {
            connectionGate.Release();
            try
            {
                var opened = await open.WaitAsync(TestContext.CancellationToken);
                await opened.DisposeAsync();
            }
            catch (BrokerChannelLostException)
            {
                // Observe the expected failed open before the fixture releases its resources.
            }
        }
    }

    static DisposalRecordingStream RecordClientPipe(Stream stream, Action<DisposalRecordingStream> record)
    {
        var recording = new DisposalRecordingStream(stream);
        record(recording);
        return recording;
    }
}
