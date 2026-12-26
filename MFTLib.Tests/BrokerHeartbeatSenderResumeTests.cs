using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The host's processing limit across a machine sleep or a wall-clock step, driven through the heartbeat sender.
[TestClass]
public sealed class BrokerHeartbeatSenderResumeTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ProcessingPipeAfterSleep_HeartbeatsThroughTheGraceThenStalls()
    {
        var clock = new DirectTimerClock();
        await using var fixture = new Fixture(clock, TestContext.CancellationToken);
        fixture.Writer.Processing("parse");

        Assert.IsInstanceOfType<HeartbeatFrame>(await fixture.VisitAfterAsync(TimeSpan.FromMinutes(10)));
        Assert.IsInstanceOfType<HeartbeatFrame>(await fixture.VisitAfterAsync(BrokerLiveness.HeartbeatInterval));
        Assert.IsInstanceOfType<StalledFrame>(await fixture.VisitAfterAsync(BrokerLiveness.HeartbeatInterval));
    }

    [TestMethod]
    public async Task ProcessingPipeThatPublishesAfterSleep_IsNotStalled()
    {
        var clock = new DirectTimerClock();
        await using var fixture = new Fixture(clock, TestContext.CancellationToken);
        fixture.Writer.Processing("parse");

        Assert.IsInstanceOfType<HeartbeatFrame>(await fixture.VisitAfterAsync(TimeSpan.FromMinutes(10)));
        fixture.Writer.Processing("parse");
        Assert.IsInstanceOfType<HeartbeatFrame>(await fixture.VisitAfterAsync(BrokerLiveness.HeartbeatInterval));
        Assert.IsInstanceOfType<HeartbeatFrame>(await fixture.VisitAfterAsync(BrokerLiveness.HeartbeatInterval));
    }

    [TestMethod]
    public async Task ProcessingPipeAfterAWallClockStep_IsNotStalled()
    {
        var clock = new SteppingWallClock();
        await using var fixture = new Fixture(clock, TestContext.CancellationToken);
        fixture.Writer.Processing("parse");

        clock.Step = TimeSpan.FromHours(1);

        Assert.IsInstanceOfType<HeartbeatFrame>(await fixture.VisitAfterAsync(BrokerLiveness.HeartbeatInterval));
    }

    // Advance timestamps and signal one interval directly, without the fake timer's callback scheduling.
    class DirectTimerClock : FakeTimeProvider
    {
        TimerCallback? _callback;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            return new DirectTimer();
        }

        public void AdvanceAndSignal(TimeSpan elapsed)
        {
            Advance(elapsed);
            _callback?.Invoke(null);
        }

        sealed class DirectTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    // The wall clock jumps by Step; timers and timestamps do not.
    sealed class SteppingWallClock : DirectTimerClock
    {
        public TimeSpan Step { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Step;
    }

    sealed class Fixture : IAsyncDisposable
    {
        readonly InMemoryPipePair _pipe = new();
        readonly CancellationTokenSource _owner = new();
        readonly SemaphoreSlim _visits = new(0);
        readonly DirectTimerClock _clock;
        readonly CancellationToken _testToken;
        readonly BrokerHeartbeatSender _sender;

        public Fixture(DirectTimerClock clock, CancellationToken testToken)
        {
            _clock = clock;
            _testToken = testToken;
            Writer = new HostPipeWriter(_pipe.Host, "resume-test", clock, heartbeatsWhenIdle: false, _owner);
            _sender = new BrokerHeartbeatSender(clock, () => _visits.Release());
            _sender.Register(Writer);
        }

        public HostPipeWriter Writer { get; }

        // One advance, however long, signals the interval timer once; returns the frame that visit wrote.
        public async Task<BrokerFrame?> VisitAfterAsync(TimeSpan elapsed)
        {
            _clock.AdvanceAndSignal(elapsed);
            await _visits.WaitAsync(_testToken);
            return await BrokerFrameStream.ReadFrameAsync(_pipe.Client, "resume-test", _testToken);
        }

        public async ValueTask DisposeAsync()
        {
            _sender.Dispose();
            Writer.Close();
            await _pipe.DisposeAsync();
            _owner.Dispose();
            _visits.Dispose();
        }
    }
}
