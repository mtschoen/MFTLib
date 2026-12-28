using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class JournalBrokerHostTests
{
    [TestMethod]
    public async Task StartWatch_WithNoBacklog_WritesCaughtUpBeforeTheFirstBatch()
    {
        var host = CreateWatchHost(
            queryCursor: _ => new UsnJournalCursor(7UL, 100L),
            watchVolume: (_, _, _, _) => FiniteWatch([([WatchEntry()], new UsnJournalCursor(7UL, 110L))]));
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);

        var pipe = await harness.OpenWatchChannelAsync('C', new UsnJournalCursor(7UL, 100L));
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.AreSequenceEqual([BrokerFrameKind.CaughtUp, BrokerFrameKind.JournalBatch], [.. frames.Select(frame => frame.Kind)]);
    }

    [TestMethod]
    public async Task StartWatch_WithBacklog_WritesCaughtUpAfterTheBatchThatPassesTheTip()
    {
        var clock = new FakeTimeProvider();
        var host = CreateWatchHost(
            queryCursor: _ => new UsnJournalCursor(7UL, 500L),
            watchVolume: (_, _, _, _) => CatchUpBatches(),
            timeProvider: clock);
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);

        var pipe = await harness.OpenWatchChannelAsync('C', new UsnJournalCursor(7UL, 100L));
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.AreSequenceEqual(
            [BrokerFrameKind.JournalBatch, BrokerFrameKind.WatchCatchUpProgress,
                BrokerFrameKind.JournalBatch,
                BrokerFrameKind.JournalBatch, BrokerFrameKind.WatchCatchUpProgress,
                BrokerFrameKind.JournalBatch, BrokerFrameKind.WatchCatchUpProgress, BrokerFrameKind.CaughtUp,
                BrokerFrameKind.JournalBatch], [.. frames.Select(frame => frame.Kind)]);
        Assert.AreSequenceEqual([0.25, 0.625, 1.0],
            [.. frames.OfType<WatchCatchUpProgressFrame>().Select(frame => frame.Fraction)]);
        var batches = frames.OfType<JournalBatchFrame>().ToArray();
        Assert.AreSequenceEqual([200L, 250L, 350L, 550L, 600L], [.. batches.Select(batch => batch.Cursor.NextUsn)]);
        foreach (var batch in batches)
        {
            Assert.AreEqual(7UL, batch.Cursor.JournalIdentifier);
            var entry = batch.Entries.Single();
            Assert.AreEqual("a.txt", entry.FileName);
            Assert.AreEqual(110L, entry.Usn);
        }

        async IAsyncEnumerable<(UsnJournalEntry[], UsnJournalCursor)> CatchUpBatches()
        {
            yield return ([WatchEntry()], new(7UL, 200L));
            clock.Advance(TimeSpan.FromMilliseconds(100));
            yield return ([WatchEntry()], new(7UL, 250L));
            clock.Advance(TimeSpan.FromMilliseconds(150));
            yield return ([WatchEntry()], new(7UL, 350L));
            yield return ([WatchEntry()], new(7UL, 550L));
            yield return ([WatchEntry()], new(7UL, 600L));
            await Task.CompletedTask;
        }
    }

    [TestMethod]
    public async Task StartWatch_WhileBelowTheTip_WritesNoCaughtUp()
    {
        var host = CreateWatchHost(
            queryCursor: _ => new UsnJournalCursor(7UL, 150L),
            watchVolume: (_, _, _, _) => FiniteWatch([([WatchEntry()], new UsnJournalCursor(7UL, 140L))]));
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);

        var pipe = await harness.OpenWatchChannelAsync('C', new UsnJournalCursor(7UL, 100L));
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.AreSequenceEqual([BrokerFrameKind.JournalBatch, BrokerFrameKind.WatchCatchUpProgress],
            [.. frames.Select(frame => frame.Kind)]);
        Assert.AreEqual(0.8, ((WatchCatchUpProgressFrame)frames[1]).Fraction);
    }

    [TestMethod]
    public async Task StartWatch_LargeSpan_ReportsIncreasingFractionsWithoutRoundingUpEarly()
    {
        var clock = new FakeTimeProvider();
        var host = CreateWatchHost(
            queryCursor: _ => new UsnJournalCursor(7UL, long.MaxValue),
            watchVolume: (_, _, _, _) => CatchUpBatches(),
            timeProvider: clock);
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);

        var pipe = await harness.OpenWatchChannelAsync('C', new UsnJournalCursor(7UL, long.MinValue));
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.HasCount(9, frames);
        Assert.AreSequenceEqual([0.5, Math.BitDecrement(1.0), 1.0],
            [.. frames.OfType<WatchCatchUpProgressFrame>().Select(frame => frame.Fraction)]);
        Assert.IsInstanceOfType<CaughtUpFrame>(frames[^1]);

        async IAsyncEnumerable<(UsnJournalEntry[], UsnJournalCursor)> CatchUpBatches()
        {
            yield return ([WatchEntry()], new(7UL, 0));
            clock.Advance(TimeSpan.FromMilliseconds(250));
            yield return ([WatchEntry()], new(7UL, 0));
            yield return ([WatchEntry()], new(7UL, long.MinValue / 2));
            yield return ([WatchEntry()], new(7UL, long.MaxValue - 1));
            yield return ([WatchEntry()], new(7UL, long.MaxValue));
            await Task.CompletedTask;
        }
    }

    [TestMethod]
    [DataRow(8, 7, true)]
    [DataRow(7, 8, false)]
    public async Task StartWatch_IncomparableGenerations_KeepMarkerPolicyWithoutNumericProgress(
        int startJournal, int batchJournal, bool expectsCaughtUp)
    {
        var host = CreateWatchHost(
            queryCursor: _ => new UsnJournalCursor(7UL, 150L),
            watchVolume: (_, _, _, _) => FiniteWatch([([WatchEntry()], new UsnJournalCursor((ulong)batchJournal, 160L))]));
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);

        var pipe = await harness.OpenWatchChannelAsync('C', new UsnJournalCursor((ulong)startJournal, 100L));
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        BrokerFrameKind[] expected = expectsCaughtUp
            ? [BrokerFrameKind.JournalBatch, BrokerFrameKind.CaughtUp]
            : [BrokerFrameKind.JournalBatch];
        Assert.AreSequenceEqual(expected, [.. frames.Select(frame => frame.Kind)]);
    }

    [TestMethod]
    public async Task StartWatch_ZeroCursorSentinel_WritesCaughtUpImmediately()
    {
        var host = CreateWatchHost(
            queryCursor: _ => new UsnJournalCursor(8UL, 50L),
            watchVolume: (_, _, _, _) => FiniteWatch([]));
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);

        var pipe = await harness.OpenWatchChannelAsync('C', default);
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.AreSequenceEqual([BrokerFrameKind.CaughtUp], [.. frames.Select(frame => frame.Kind)]);
    }

    [TestMethod]
    public async Task StartWatch_QueriesTheJournalTipOncePerArm()
    {
        var queryCallCount = 0;
        var host = CreateWatchHost(
            queryCursor: _ =>
            {
                queryCallCount++;
                return new UsnJournalCursor(7UL, 150L);
            },
            watchVolume: (_, _, _, _) => FiniteWatch([([WatchEntry()], new UsnJournalCursor(7UL, 140L))]));
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);

        var pipe = await harness.OpenWatchChannelAsync('C', new UsnJournalCursor(7UL, 100L));
        await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.AreEqual(1, queryCallCount);
    }

    [TestMethod]
    public async Task StartWatch_TipQueryFailure_EndsTheVolumesStreamWithAnError()
    {
        var host = CreateWatchHost(
            queryCursor: _ => throw new UnauthorizedAccessException("Access is denied"),
            watchVolume: (_, _, _, _) => FiniteWatch([([WatchEntry()], new UsnJournalCursor(7UL, 110L))]));
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host);

        var pipe = await harness.OpenWatchChannelAsync('C', new UsnJournalCursor(7UL, 100L));
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.HasCount(1, frames);
        Assert.AreEqual("Access is denied", ((ErrorFrame)frames[0]).Message);
    }
}
