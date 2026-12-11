using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     What a volume's watch handle does with the frames its pipe carries: an <c>Error</c> frame
///     faults only that volume's handle, and a frame a watch does not carry, a stall report or a
///     closed pipe loses only that volume's channel.
/// </summary>
[TestClass]
public class BrokerLiveWatchErrorTests
{
    [TestMethod]
    public async Task LiveWatch_ErrorFrameForVolume_FaultsThatVolumesHandle()
    {
        await using var harness = new ScriptedWatchBrokerHarness(TestContext.CancellationToken);
        var source = new BrokerMftBlockProducer(harness.ConnectAsync).CreateIndexSource().WatchSource!;
        var token = harness.CancellationToken;
        await using var handle = await source.StartAsync(new IndexWatchTarget('C', new UsnJournalCursor(7, 100)), token);
        var reader = handle.ReadAsync(token).GetAsyncEnumerator(token);
        await using var _ = reader.ConfigureAwait(false);
        Assert.IsInstanceOfType<VolumeCaughtUp>(await WatchReads.NextAsync(reader, TestContext.CancellationToken));

        (await harness.Watch('C').RunAsync(1)).Fail(new IOException("journal wrapped"));

        var fault = await WatchReads.ThrowsNextAsync<VolumeWatchFaultException>(reader, TestContext.CancellationToken);
        Assert.AreEqual("journal wrapped", fault.Message);
        Assert.IsNull(fault.InnerException);
    }

    [TestMethod]
    public async Task LiveWatch_ErrorFrameBeforeRead_LateReaderGetsFault()
    {
        await using var harness = new ScriptedWatchBrokerHarness(TestContext.CancellationToken);
        var source = new BrokerMftBlockProducer(harness.ConnectAsync).CreateIndexSource().WatchSource!;
        var token = harness.CancellationToken;
        await using var handle = await source.StartAsync(new IndexWatchTarget('C', new UsnJournalCursor(7, 100)), token);
        var run = await harness.Watch('C').RunAsync(1);

        // The host's watch has failed and returned before anything reads the handle.
        run.Fail(new IOException("journal wrapped"));
        await run.Finished.WaitAsync(TestContext.CancellationToken);

        var reader = handle.ReadAsync(token).GetAsyncEnumerator(token);
        await using var _ = reader.ConfigureAwait(false);
        Assert.IsInstanceOfType<VolumeCaughtUp>(await WatchReads.NextAsync(reader, TestContext.CancellationToken));
        var fault = await WatchReads.ThrowsNextAsync<VolumeWatchFaultException>(reader, TestContext.CancellationToken);
        Assert.AreEqual("journal wrapped", fault.Message);
    }

    [TestMethod]
    public async Task LiveWatch_FrameOutsideAWatch_LosesThatVolumesChannelAndLeavesTheOthers()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var process = broker.Process;
        var source = new BrokerIndexWatchSource(_ => Task.FromResult(process));
        var (handleC, hostC) = await StartAsync(source, broker, 'C');
        await using var _ = handleC.ConfigureAwait(false);
        await using var __ = hostC.ConfigureAwait(false);
        var (handleD, hostD) = await StartAsync(source, broker, 'D');
        await using var ___ = handleD.ConfigureAwait(false);
        await using var ____ = hostD.ConfigureAwait(false);
        var readerC = handleC.ReadAsync(CancellationToken.None).GetAsyncEnumerator(TestContext.CancellationToken);
        await using var _____ = readerC.ConfigureAwait(false);
        var readerD = handleD.ReadAsync(CancellationToken.None).GetAsyncEnumerator(TestContext.CancellationToken);
        await using var ______ = readerD.ConfigureAwait(false);

        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: hostC, frame: BrokerFrame.ArmedCursor(new UsnJournalCursor(7, 1)));
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: hostD, frame: BrokerFrame.CaughtUp());

        var lost = await WatchReads.ThrowsNextAsync<BrokerChannelLostException>(readerC, TestContext.CancellationToken);
        Assert.AreEqual('C', lost.Volume);
        Assert.Contains(nameof(BrokerFrameKind.Cursor), lost.Message);
        Assert.IsInstanceOfType<VolumeCaughtUp>(await WatchReads.NextAsync(readerD, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task LiveWatch_StalledFrame_LosesTheChannelWithTheHostsMessage()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var process = broker.Process;
        var source = new BrokerIndexWatchSource(_ => Task.FromResult(process));
        var (handle, host) = await StartAsync(source, broker, 'C');
        await using var _ = handle.ConfigureAwait(false);
        await using var __ = host.ConfigureAwait(false);
        var reader = handle.ReadAsync(CancellationToken.None).GetAsyncEnumerator(TestContext.CancellationToken);
        await using var ___ = reader.ConfigureAwait(false);

        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: host, frame: BrokerFrame.Stalled("the volume stopped answering"));

        var lost = await WatchReads.ThrowsNextAsync<BrokerChannelLostException>(reader, TestContext.CancellationToken);
        Assert.AreEqual('C', lost.Volume);
        Assert.AreEqual("the volume stopped answering", lost.Message);
    }

    [TestMethod]
    public async Task LiveWatch_HeartbeatsBetweenFrames_AreSkipped()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var process = broker.Process;
        var source = new BrokerIndexWatchSource(_ => Task.FromResult(process));
        var (handle, host) = await StartAsync(source, broker, 'C');
        await using var _ = handle.ConfigureAwait(false);
        await using var __ = host.ConfigureAwait(false);
        var reader = handle.ReadAsync(CancellationToken.None).GetAsyncEnumerator(TestContext.CancellationToken);
        await using var ___ = reader.ConfigureAwait(false);

        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: host, frame: BrokerFrame.Heartbeat());
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: host, frame: BrokerFrame.CaughtUp());
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: host, frame: BrokerFrame.Heartbeat());
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: host, frame: BrokerFrame.JournalBatch(new UsnJournalCursor(7, 110), [JournalEntries.Create(1, 105, "c.txt")], []));

        Assert.IsInstanceOfType<VolumeCaughtUp>(await WatchReads.NextAsync(reader, TestContext.CancellationToken));
        Assert.AreEqual(110L, (await WatchReads.NextBatchAsync(reader, TestContext.CancellationToken)).Cursor.NextUsn);
    }

    [TestMethod]
    public async Task LiveWatch_TruncatedFrame_LosesThatVolumesChannelWithTheTruncationMessage()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var process = broker.Process;
        var source = new BrokerIndexWatchSource(_ => Task.FromResult(process));
        var (handle, host) = await StartAsync(source, broker, 'C');
        await using var _ = handle.ConfigureAwait(false);
        await using var __ = host.ConfigureAwait(false);
        var reader = handle.ReadAsync(CancellationToken.None).GetAsyncEnumerator(TestContext.CancellationToken);
        await using var ___ = reader.ConfigureAwait(false);
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: host, frame: BrokerFrame.CaughtUp());
        Assert.IsInstanceOfType<VolumeCaughtUp>(await WatchReads.NextAsync(reader, TestContext.CancellationToken));

        // A length prefix claiming ten bytes, three body bytes, then the pipe closes: the host died mid-frame.
        await host.WriteAsync(new byte[] { 10, 0, 0, 0, 1, 2, 3 }, TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken);
        await host.FlushAsync(TestContext.CancellationToken).WaitAsync(TestContext.CancellationToken);
        await host.DisposeAsync();

        var lost = await WatchReads.ThrowsNextAsync<BrokerChannelLostException>(reader, TestContext.CancellationToken);
        Assert.AreEqual('C', lost.Volume);
        Assert.Contains("Truncated broker frame", lost.Message);
        Assert.IsFalse(process.Ended.IsCompleted, "a broken volume pipe loses that volume's channel, not the process");
    }

    // Starts a watch on the scripted broker and returns its handle with the host's end of its pipe,
    // once the client has written StartWatch.
    async Task<(IIndexVolumeWatch Handle, Stream Host)> StartAsync(BrokerIndexWatchSource source,
        ScriptedBroker broker, char drive)
    {
        var token = TestContext.CancellationToken;
        var starting = source.StartAsync(new IndexWatchTarget(drive, new UsnJournalCursor(7, 100)), token);
        var host = await broker.AcceptChannelAsync();
        var request = await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: host);
        Assert.AreEqual(BrokerFrameKind.StartWatch, request?.Kind);
        Assert.AreEqual(new UsnJournalCursor(7, 100), request?.Cursor);
        return (await starting.WaitAsync(token), host);
    }

    public TestContext TestContext { get; set; } = null!;
}
