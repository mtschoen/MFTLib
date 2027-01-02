using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BrokerProcessLivenessTests
{
    [TestMethod]
    public async Task ScanChannelSilent_FailsScanWithChannelLost_OtherScanUnaffected()
    {
        var clock = new FakeTimeProvider();
        await using var session = new LivenessSession(clock, TestContext.CancellationToken);
        var silent = await session.StartScanAsync('C');
        var healthy = await session.StartScanAsync('D');
        await session.ControlSettledAsync();

        clock.Advance(SendInterval);
        await healthy.SendAsync(new HeartbeatFrame());
        await session.SendControlAsync(new HeartbeatFrame());
        await healthy.SettledAsync();
        await session.ControlSettledAsync();
        clock.Advance(HalfWindow - OneTick);
        Assert.IsFalse(silent.Scan.IsCompleted, "The channel has been silent for one tick less than the limit.");
        clock.Advance(OneTick);

        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            silent.Scan.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual('C', lost.Volume);
        Assert.AreEqual(StallMessage, lost.Message);
        Assert.IsNull(await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: silent.HostPipe).WaitAsync(TestContext.CancellationToken),
            "The client closes the silent pipe, which the host reads as EOF.");
        Assert.IsFalse(session.Process.Ended.IsCompleted, "Only the silent channel failed.");
        Assert.IsFalse(healthy.Scan.IsCompleted);
        await healthy.FinishAsync();
        var result = await healthy.Scan.WaitAsync(TestContext.CancellationToken);
        result.Block.Dispose();
    }

    [TestMethod]
    public async Task ScanProgressKeepsScanAlive()
    {
        var clock = new FakeTimeProvider();
        await using var session = new LivenessSession(clock, TestContext.CancellationToken);
        var reports = 0;
        var scan = await session.StartScanAsync('C', new SynchronousProgress<BlockWriteProgress>(_ => reports++));
        await session.ControlSettledAsync();

        for (var report = 0; report < 4; report++)
        {
            clock.Advance(SendInterval);
            var sample = BlockWriteProgress.Scanning(report, 100);
            await scan.SendAsync(new ScanProgressFrame(sample));
            await session.SendControlAsync(new HeartbeatFrame());
            await scan.SettledAsync();
            await session.ControlSettledAsync();
        }

        Assert.AreEqual(4, reports);
        Assert.IsFalse(scan.Scan.IsCompleted, "The scan is running, not failed.");
        await scan.FinishAsync();
        (await scan.Scan.WaitAsync(TestContext.CancellationToken)).Block.Dispose();
    }

    [TestMethod]
    public async Task ScanChannelSilentAfterTerminalFrame_FailsAsLostChannel()
    {
        var clock = new FakeTimeProvider();
        await using var session = new LivenessSession(clock, TestContext.CancellationToken);
        var scan = await session.StartScanAsync('C');
        await scan.SendAsync(new LinkCapacityFrame(0));
        await scan.SendAsync(new ScanReadyFrame(0));
        await scan.SendAsync(new ScanCompletedFrame());
        await scan.SettledAsync();
        await session.ControlSettledAsync();

        clock.Advance(SendInterval);
        await session.SendControlAsync(new HeartbeatFrame());
        await session.ControlSettledAsync();
        clock.Advance(HalfWindow);

        // The host never closed the channel after its terminal frame. The stall is the peer's
        // silence, not this scan closing its own channel, so the complete result is not returned.
        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => scan.Scan.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual('C', lost.Volume);
        Assert.AreEqual(StallMessage, lost.Message);
    }

    [TestMethod]
    public async Task ScanChannelStalledFrame_FailsWithHostMessage()
    {
        var clock = new FakeTimeProvider();
        await using var session = new LivenessSession(clock, TestContext.CancellationToken);
        var stalled = await session.StartScanAsync('C');
        var other = await session.StartScanAsync('D');
        const string hostMessage = "Volume C stalled in step Parsing MFT records for 30 seconds";

        await stalled.SendAsync(new StalledFrame(hostMessage));

        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            stalled.Scan.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual('C', lost.Volume);
        Assert.AreEqual(hostMessage, lost.Message);
        Assert.IsFalse(session.Process.Ended.IsCompleted);
        Assert.IsFalse(other.Scan.IsCompleted);
        await other.FinishAsync();
        (await other.Scan.WaitAsync(TestContext.CancellationToken)).Block.Dispose();
    }
}
