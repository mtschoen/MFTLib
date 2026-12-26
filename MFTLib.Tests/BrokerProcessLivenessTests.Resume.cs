using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// A machine sleep: the elapsed time a read has waited jumps while its timer, which does not count sleep, fires only
// afterwards. One Advance past the timer's due time models it, since the callback then observes the jumped clock.
public partial class BrokerProcessLivenessTests
{
    static readonly TimeSpan SleepLength = TimeSpan.FromMinutes(10);
    static readonly TimeSpan ResumeGrace = BrokerLiveness.ResumeGrace;

    [TestMethod]
    public async Task ReaderAfterSleep_HeartbeatWithinTheGrace_StallsNothing()
    {
        var clock = new FakeTimeProvider();
        var (client, host) = new InMemoryPipePair();
        await using var hostPipe = host;
        await using var reader = new BrokerFrameReader(client, 'C', "test", clock);
        var read = reader.ReadAsync(CancellationToken.None).AsTask();

        clock.Advance(SleepLength);
        clock.Advance(ResumeGrace - OneTick);
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: hostPipe, frame: new HeartbeatFrame()).WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual(BrokerFrameKind.Heartbeat, (await read.WaitAsync(TestContext.CancellationToken))?.Kind);
    }

    [TestMethod]
    public async Task ReaderAfterSleep_SilentThroughTheGrace_Stalls()
    {
        var clock = new FakeTimeProvider();
        var (client, host) = new InMemoryPipePair();
        await using var hostPipe = host;
        await using var reader = new BrokerFrameReader(client, 'C', "test", clock);
        var read = reader.ReadAsync(CancellationToken.None).AsTask();

        clock.Advance(SleepLength);
        clock.Advance(ResumeGrace - OneTick);
        clock.Advance(OneTick);

        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => read.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual(StallMessage, lost.Message);
    }

    [TestMethod]
    public async Task ReaderSleepingAgainDuringTheGrace_GetsAnotherGrace()
    {
        var clock = new FakeTimeProvider();
        var (client, host) = new InMemoryPipePair();
        await using var hostPipe = host;
        await using var reader = new BrokerFrameReader(client, 'C', "test", clock);
        var read = reader.ReadAsync(CancellationToken.None).AsTask();

        clock.Advance(SleepLength);
        clock.Advance(SleepLength);
        clock.Advance(ResumeGrace - OneTick);
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: hostPipe, frame: new HeartbeatFrame()).WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual(BrokerFrameKind.Heartbeat, (await read.WaitAsync(TestContext.CancellationToken))?.Kind);
    }

    [TestMethod]
    public async Task ReaderLateCheckJustShortOfTheLimit_StillLeavesTheWholeGrace()
    {
        var clock = new FakeTimeProvider();
        var (client, host) = new InMemoryPipePair();
        await using var hostPipe = host;
        await using var reader = new BrokerFrameReader(client, 'C', "test", clock);
        var first = reader.ReadAsync(CancellationToken.None).AsTask();
        clock.Advance(StallLimit - TimeSpan.FromSeconds(1));
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: hostPipe, frame: new HeartbeatFrame()).WaitAsync(TestContext.CancellationToken);
        await first.WaitAsync(TestContext.CancellationToken);
        var second = reader.ReadAsync(CancellationToken.None).AsTask();

        // The timer, armed by the first read, is due one second in and fires 28 seconds in: late, 2 short of the limit.
        clock.Advance(TimeSpan.FromSeconds(28));
        clock.Advance(BrokerLiveness.ResumeGrace - OneTick);
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: hostPipe, frame: new HeartbeatFrame()).WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual(BrokerFrameKind.Heartbeat, (await second.WaitAsync(TestContext.CancellationToken))?.Kind);
    }
}
