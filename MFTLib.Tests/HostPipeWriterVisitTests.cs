using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// One heartbeat sender visit decided from the pipe's published state, on the pipe's clock.
// Each visit's write finishes on its own; a sentinel frame written afterwards queues behind it on the pipe's
// write lock, so the frames read from the far end are exactly what the visit and the sentinel wrote.
[TestClass]
public sealed class HostPipeWriterVisitTests
{
    static readonly TimeSpan ProcessingLimit = BrokerLiveness.ProcessingLimit;

    public TestContext TestContext { get; set; } = null!;

    sealed class Fixture : IAsyncDisposable
    {
        readonly InMemoryPipePair _pipe = new();

        public Fixture(bool heartbeatsWhenIdle, Func<Stream, Stream>? wrapHostEnd = null)
        {
            Owner = new CancellationTokenSource();
            Writer = new HostPipeWriter(wrapHostEnd?.Invoke(_pipe.Host) ?? _pipe.Host, "visit-test", Clock,
                heartbeatsWhenIdle, Owner);
        }

        FakeTimeProvider Clock { get; } = new();

        public CancellationTokenSource Owner { get; }

        public HostPipeWriter Writer { get; }

        Stream FarEnd => _pipe.Client;

        public void Advance(TimeSpan elapsed) => Clock.Advance(elapsed);

        // Writes the sentinel behind any visit write in flight, then returns every frame the far end sees.
        public async Task<List<BrokerFrame>> FramesThroughSentinelAsync(CancellationToken cancellationToken)
        {
            await Writer.WriteFrameAsync(new CaughtUpFrame(), cancellationToken);
            return await FramesAsync(cancellationToken);
        }

        // Every frame the far end sees once the host closes its end.
        public async Task<List<BrokerFrame>> FramesAsync(CancellationToken cancellationToken)
        {
            await _pipe.Host.DisposeAsync();
            return await HostChannelHarness.ReadToEndAsync(FarEnd, includeHeartbeats: true, cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            Owner.Dispose();
            return _pipe.DisposeAsync();
        }
    }

    [TestMethod]
    [DataRow(true, typeof(HeartbeatFrame))]
    [DataRow(false, null)]
    public async Task Visit_OfAnIdlePipe_HeartbeatsOnlyWhenTheChannelAsksForIdleHeartbeats(bool heartbeatsWhenIdle,
        Type? expectedFrame)
    {
        await using var fixture = new Fixture(heartbeatsWhenIdle);

        fixture.Writer.Visit(inResumeGrace: false);

        var frames = await fixture.FramesThroughSentinelAsync(TestContext.CancellationToken);
        Assert.AreEqual(expectedFrame is null ? 1 : 2, frames.Count);
        Assert.IsTrue(expectedFrame is null || frames[0].GetType() == expectedFrame);
        Assert.IsInstanceOfType<CaughtUpFrame>(frames[^1]);
    }

    [TestMethod]
    [DataRow("waiting")]
    [DataRow("queued")]
    [DataRow("processing")]
    public async Task Visit_OfAPipeWaitingQueuedOrProcessingWithinTheLimit_Heartbeats(string state)
    {
        await using var fixture = new Fixture(heartbeatsWhenIdle: false);
        switch (state)
        {
            case "waiting": fixture.Writer.WaitingOnVolume(); break;
            case "queued": fixture.Writer.Queued(); break;
            default: fixture.Writer.Processing("parse"); break;
        }

        fixture.Advance(ProcessingLimit - TimeSpan.FromTicks(1));
        fixture.Writer.Visit(inResumeGrace: false);

        var frames = await fixture.FramesThroughSentinelAsync(TestContext.CancellationToken);
        Assert.AreEqual(2, frames.Count);
        Assert.IsInstanceOfType<HeartbeatFrame>(frames[0]);
    }

    [TestMethod]
    public async Task Visit_AfterAWriteSinceTheLastVisit_SkipsThatVisitAndHeartbeatsOnTheNext()
    {
        await using var fixture = new Fixture(heartbeatsWhenIdle: true);
        await fixture.Writer.WriteFrameAsync(new ScanCompletedFrame(), TestContext.CancellationToken);

        fixture.Writer.Visit(inResumeGrace: false);
        fixture.Writer.Visit(inResumeGrace: false);

        var frames = await fixture.FramesThroughSentinelAsync(TestContext.CancellationToken);
        Assert.AreSequenceEqual(
            new[] { BrokerFrameKind.ScanCompleted, BrokerFrameKind.Heartbeat, BrokerFrameKind.CaughtUp },
            frames.Select(frame => frame.Kind));
    }

    [TestMethod]
    public async Task Visit_OfAClosedPipe_WritesNothing()
    {
        await using var fixture = new Fixture(heartbeatsWhenIdle: true);
        fixture.Writer.Close();

        fixture.Writer.Visit(inResumeGrace: false);

        var frames = await fixture.FramesThroughSentinelAsync(TestContext.CancellationToken);
        Assert.AreSequenceEqual(new[] { BrokerFrameKind.CaughtUp }, frames.Select(frame => frame.Kind));
    }

    [TestMethod]
    public async Task Visit_OfAProcessingPipePastTheLimit_ReportsTheStallOnceAndStopsTheChannelsWrites()
    {
        await using var fixture = new Fixture(heartbeatsWhenIdle: true);
        fixture.Writer.Processing("parse");
        fixture.Advance(ProcessingLimit + TimeSpan.FromSeconds(1));

        fixture.Writer.Visit(inResumeGrace: false);
        fixture.Writer.Visit(inResumeGrace: false);
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            fixture.Writer.WriteFrameAsync(new CaughtUpFrame(), TestContext.CancellationToken));

        var frames = await fixture.FramesAsync(TestContext.CancellationToken);
        var stalled = Assert.IsInstanceOfType<StalledFrame>(Assert.ContainsSingle(frames));
        Assert.Contains("'parse'", stalled.Message);
        Assert.Contains("visit-test", stalled.Message);
        Assert.Contains("31 seconds", stalled.Message);
        Assert.IsTrue(fixture.Owner.IsCancellationRequested);
    }

    [TestMethod]
    public async Task Visit_WhoseWriteFailsAfterTheOwnerClosedThePipe_DoesNotCancelTheOwner()
    {
        var gate = new TestGate();
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new Fixture(heartbeatsWhenIdle: true,
            host => new FailingWriteStream(host, gate, failed, TestContext.CancellationToken));

        fixture.Writer.Visit(inResumeGrace: false);
        await gate.Entered.WaitAsync(TestContext.CancellationToken);
        fixture.Writer.Close();
        gate.Release();
        await failed.Task.WaitAsync(TestContext.CancellationToken);

        Assert.IsFalse(fixture.Owner.IsCancellationRequested);
    }

    [TestMethod]
    public async Task Visit_WhoseWriteFailsOnAnOpenPipe_CancelsTheOwner()
    {
        var gate = new TestGate();
        await using var fixture = new Fixture(heartbeatsWhenIdle: true,
            host => new FailingWriteStream(host, gate, new TaskCompletionSource(), TestContext.CancellationToken));
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = fixture.Owner.Token.Register(() => cancelled.TrySetResult());

        fixture.Writer.Visit(inResumeGrace: false);
        await gate.Entered.WaitAsync(TestContext.CancellationToken);
        gate.Release();

        await cancelled.Task.WaitAsync(TestContext.CancellationToken);
    }

    // Holds the first write until released, then fails it the way a pipe whose far end is gone does.
    sealed class FailingWriteStream(Stream inner, TestGate gate, TaskCompletionSource failed, CancellationToken testToken)
        : DelegatingStream(inner)
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            gate.MarkEntered();
            await gate.WaitForReleaseAsync(testToken);
            failed.TrySetResult();
            throw new IOException("Pipe is broken.");
        }
    }
}
