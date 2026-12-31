using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// Host liveness: the heartbeat sender, the processing watchdog and the progress republishes a
// scan makes. Every limit reads a FakeTimeProvider, and each test advances it one heartbeat
// interval at a time, waiting for the sender's visit before the next advance. The catch-up cases
// install JournalCheckpointCheck's process-wide journal override, so the class runs serially.
[TestClass]
[DoNotParallelize]
public partial class JournalBrokerHostLivenessTests
{
    static readonly UsnJournalCursor Tip = new(7, 1000);

    // Behind the tip, so a watch armed here has a backlog and writes no leading CaughtUp: the
    // pipe stays silent until the heartbeat sender writes to it.
    static readonly UsnJournalCursor BehindTip = new(7, 500);

    [TestMethod]
    public async Task IdleWatch_WaitingOnVolume_HeartbeatsAndNeverStalls()
    {
        var liveness = new Liveness(TestContext.CancellationToken);
        var entered = new TestGate();
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: liveness.Host(
            watchVolume: (_, _, _, token) => QuietWatchAsync(entered, token)));
        var pipe = await harness.OpenWatchChannelAsync('C', BehindTip);
        await entered.Entered.WaitAsync(TestContext.CancellationToken);

        for (var interval = 0; interval < 24; interval++)
        {
            await liveness.AdvanceOneIntervalAsync();
            Assert.AreEqual(BrokerFrameKind.Heartbeat, await ReadIncludingHeartbeatsAsync(pipe),
                $"Interval {interval + 1} of 120 seconds");
        }

        await harness.CloseControlAsync();
        Assert.IsEmpty(await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, includeHeartbeats: true),
            "An idle watch writes 24 heartbeats in 120 seconds and nothing else: no Stalled.");
    }

    [TestMethod]
    public async Task WedgedProcessing_WritesStalledNamingStepAndCloses()
    {
        var liveness = new Liveness(TestContext.CancellationToken);
        var entered = new TestGate();
        using var sectionWriter = new RecordingBlockSectionWriter(new FakeTimeProvider());
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: liveness.Host(scanVolume: (_, _, reporting, _, _, token) =>
        {
            reporting.Operation!.Processing("wedged step");
            entered.MarkEntered();
            if (WaitHandle.WaitAny([token.WaitHandle, TestContext.CancellationToken.WaitHandle]) != 0)
            {
                throw new TimeoutException("The watchdog did not cancel the stalled scan.");
            }

            token.ThrowIfCancellationRequested();
            return [];
        }), blockSectionWriter: sectionWriter);
        var pipe = await harness.OpenScanChannelAsync('C');
        await entered.Entered.WaitAsync(TestContext.CancellationToken);

        for (var interval = 0; interval < 6; interval++)
        {
            await liveness.AdvanceOneIntervalAsync();
        }

        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, includeHeartbeats: true);

        // Within the limit the processing pipe heartbeats; past it, Stalled is the last frame and the
        // host closes the pipe.
        var stalled = (StalledFrame)frames[^1];
        Assert.AreSequenceEqual([BrokerFrameKind.Cursor, BrokerFrameKind.Stalled], [.. frames.Where(frame => frame.Kind != BrokerFrameKind.Heartbeat).Select(frame => frame.Kind)]);
        Assert.Contains("wedged step", stalled.Message);
        Assert.Contains("30 seconds", stalled.Message);
    }

    [TestMethod]
    public async Task ProcessingWithProgress_NeverStalls()
    {
        var liveness = new Liveness(TestContext.CancellationToken);
        var steps = Enumerable.Range(0, 12).Select(_ => new TestGate()).ToArray();
        using var sectionWriter = new RecordingBlockSectionWriter(new FakeTimeProvider());
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: liveness.Host(scanVolume: (_, _, reporting, _, _, _) =>
        {
            foreach (var step in steps)
            {
                reporting.Operation!.Processing("MFT parse");
                step.MarkEntered();
                step.WaitForRelease(TestContext.CancellationToken);
            }

            return [];
        }), blockSectionWriter: sectionWriter);
        var pipe = await harness.OpenScanChannelAsync('C');

        // Progress every 10 seconds for 120 seconds: each step is published, then two intervals pass.
        foreach (var step in steps)
        {
            await step.Entered.WaitAsync(TestContext.CancellationToken);
            await liveness.AdvanceOneIntervalAsync();
            await liveness.AdvanceOneIntervalAsync();
            step.Release();
        }

        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, includeHeartbeats: true);

        Assert.DoesNotContain(frame => frame.Kind == BrokerFrameKind.Stalled, frames);
        Assert.AreEqual(BrokerFrameKind.ScanCompleted, frames[^1].Kind, "The scan completes normally.");
    }

    [TestMethod]
    public async Task QueuedScan_WaitingForAdmission_Heartbeats()
    {
        var liveness = new Liveness(TestContext.CancellationToken);
        var admitted = new TestGate();
        var queuedSourceEntered = new TestGate();
        var host = liveness.Host(scanVolume: (volume, _, reporting, _, _, token) =>
        {
            if (volume == 'C')
            {
                // Holds the only parse thread, waiting on its volume, which never stalls.
                reporting.Operation!.WaitingOnVolume();
                admitted.MarkEntered();
                if (WaitHandle.WaitAny([token.WaitHandle, TestContext.CancellationToken.WaitHandle]) != 0)
                {
                    throw new TimeoutException("The host did not cancel the admitted scan.");
                }

                token.ThrowIfCancellationRequested();
            }
            else
            {
                queuedSourceEntered.MarkEntered();
            }

            return [];
        }, processorCount: 1);
        using var sectionWriter = new RecordingBlockSectionWriter(new FakeTimeProvider());
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: sectionWriter);
        await harness.OpenScanChannelAsync('C');
        await admitted.Entered.WaitAsync(TestContext.CancellationToken);
        var queued = await harness.OpenScanChannelAsync('D');
        await WaitForQueuedScanAsync(host, TestContext.CancellationToken);

        for (var interval = 0; interval < 12; interval++)
        {
            await liveness.AdvanceOneIntervalAsync();
            Assert.AreEqual(BrokerFrameKind.Heartbeat, await ReadIncludingHeartbeatsAsync(queued),
                $"The queued scan's pipe heartbeats on interval {interval + 1}.");
            Assert.AreEqual(1, host.ParseThreads.RunningScanCount);
            Assert.AreEqual(1, host.ParseThreads.QueuedScanCount);
            Assert.IsFalse(queuedSourceEntered.Entered.IsCompleted);
        }
    }

    [TestMethod]
    public async Task IdleSession_NoRequestsNoWatches_StaysAlivePastStallLimit()
    {
        var liveness = new Liveness(TestContext.CancellationToken);
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: liveness.Host());

        for (var interval = 0; interval < 60; interval++)
        {
            await liveness.AdvanceOneIntervalAsync();
            Assert.AreEqual(BrokerFrameKind.Heartbeat, (await harness.ReadControlAsync(includeHeartbeats: true)).Kind,
                $"The idle control pipe heartbeats on interval {interval + 1} of 300 seconds.");
        }

        Assert.IsFalse(harness.Serve.IsCompleted, "The session is still serving.");
    }

    [TestMethod]
    public async Task HeartbeatSender_RunsOnDedicatedThread()
    {
        var liveness = new Liveness(TestContext.CancellationToken);
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: liveness.Host());

        await liveness.AdvanceOneIntervalAsync();

        Assert.IsFalse(liveness.SenderIsThreadPoolThread, "The sender must not run on the thread pool.");
        Assert.IsTrue(liveness.SenderIsBackground, "The sender thread must not keep the process alive.");
    }

    async Task<BrokerFrameKind?> ReadIncludingHeartbeatsAsync(Stream pipe)
    {
        return (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, includeHeartbeats: true))?.Kind;
    }

    static async Task WaitForQueuedScanAsync(JournalBrokerHost host, CancellationToken cancellationToken)
    {
        while (host.ParseThreads.QueuedScanCount != 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    static async IAsyncEnumerable<(UsnJournalEntry[] Entries, UsnJournalCursor Cursor)> QuietWatchAsync(
        TestGate entered, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        entered.MarkEntered();
        await entered.WaitForReleaseAsync(cancellationToken);
        yield break;
    }

    // One host on a fake clock, with a completed-visit observation.
    sealed class Liveness(CancellationToken cancellationToken)
    {
        // A channel rather than a semaphore: the sender may still report a visit while the test is
        // tearing down, and a channel has nothing to dispose.
        readonly Channel<bool> _visits = Channel.CreateUnbounded<bool>();

        public FakeTimeProvider Clock { get; } = new();

        public bool SenderIsThreadPoolThread { get; private set; } = true;

        public bool SenderIsBackground { get; private set; }

        public JournalBrokerHost Host(
            Func<VolumeKey, UsnJournalCursor, int, (UsnJournalEntry[] Entries, UsnJournalCursor Updated)>? readJournal = null,
            Func<VolumeKey, UsnJournalCursor, ISourceOperationReporter, CancellationToken, IAsyncEnumerable<(UsnJournalEntry[] Entries, UsnJournalCursor Cursor)>>? watchVolume = null,
            MftRecordBatchSource? scanVolume = null, int processorCount = 4,
            Action<VolumeKey, ulong, ReadOnlyMemory<MftRecordReadRequest>, MftRecordReadSink, CancellationToken>? readInlineContent = null,
            long? catchUpTarget = null)
        {
            // The journal stays still through scan reconciliation and advances before the post-ready catch-up.
            var cursorQueries = 0;
            var host = new JournalBrokerHost(
                new ScriptedVolumeAccess
                {
                    CursorQuery = _ => catchUpTarget is { } target && Interlocked.Increment(ref cursorQueries) > 2
                        ? Tip with { NextUsn = target }
                        : Tip,
                    RecordBatches = scanVolume ?? ((_, _, _, _, _, _) => []),
                    JournalRead = readJournal ?? ((_, since, _) => ([], since)),
                    JournalWatch = watchVolume ?? ScriptedVolumeAccess.UnsupportedWatch,
                    InlineContentRead = readInlineContent ?? ScriptedVolumeAccess.UnsupportedInlineContentRead
                },
                processorCount: processorCount,
                timeProvider: Clock)
            {
                Hooks =
                {
                    HeartbeatVisited = () =>
                    {
                        SenderIsThreadPoolThread = Thread.CurrentThread.IsThreadPoolThread;
                        SenderIsBackground = Thread.CurrentThread.IsBackground;
                        _visits.Writer.TryWrite(true);
                    }
                }
            };
            return host;
        }

        // Each advance fires the sender's timer once; the next advance waits for that visit, so
        // two ticks never merge into one visit.
        public Task<bool> AdvanceOneIntervalAsync()
        {
            Clock.Advance(BrokerLiveness.HeartbeatInterval);
            return _visits.Reader.ReadAsync(cancellationToken).AsTask();
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
