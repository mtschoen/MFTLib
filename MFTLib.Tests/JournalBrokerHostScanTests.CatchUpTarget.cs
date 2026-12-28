using System.Runtime.CompilerServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// Catch-up on a volume that is written to during every journal read: it ends at the tip captured when it
// starts, and the watch that resumes from the armed cursor delivers everything on both sides of that target.
public partial class JournalBrokerHostScanTests
{
    [TestMethod]
    public async Task ScanChannel_VolumeWrittenDuringEveryCatchUpRead_CompletesAtTheTipCapturedAfterTheScan()
    {
        using var window = JournalIsolation.OverrideJournalWindow(_ => null);
        var journal = new BusyJournal(Armed);

        var frames = await ScanAsync(HostOver(journal), new CountingBlockSectionWriter());

        AssertCompletedWithoutError(frames);
        Assert.AreSequenceEqual([1000L, 1100L, 1200L], journal.ReadPositions,
            "Catch-up reads the scan's three changes and none of the changes written while it reads.");
        Assert.AreEqual(1600L, journal.Tip.NextUsn, "Three changes landed during the scan and one during each read.");
    }

    [TestMethod]
    public async Task ScanChannel_VolumeWrittenDuringEveryCatchUpRead_WatchDeliversEveryChangeExactlyOnce()
    {
        using var window = JournalIsolation.OverrideJournalWindow(_ => null);
        var journal = new BusyJournal(Armed);
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken,
            host: HostOver(journal), blockSectionWriter: new CountingBlockSectionWriter());
        var frames = await ScanFramesAsync(harness);
        AssertCompletedWithoutError(frames);

        var watch = await harness.OpenWatchChannelAsync('C', ((CursorFrame)frames[0]).Cursor);
        var delivered = new List<long>();
        BrokerFrame? frame;
        while ((frame = await HostChannelHarness.ReadFrameAsync(watch, TestContext.CancellationToken))
               is JournalBatchFrame or WatchCatchUpProgressFrame)
        {
            if (frame is JournalBatchFrame batch)
            {
                delivered.AddRange(batch.Entries.Select(entry => entry.Usn));
            }
        }

        Assert.IsInstanceOfType<CaughtUpFrame>(frame);
        Assert.AreSequenceEqual([1000L, 1100L, 1200L, 1300L, 1400L, 1500L], delivered,
            "The watch replays from the armed cursor, across the catch-up target, with no gap and no repeat.");
    }

    [TestMethod]
    public async Task ScanChannel_SessionEndsBeforeTheCatchUpTargetIsReached_StopsReading()
    {
        var cursorQueries = 0;
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = BrokerHostFactory.Create(new()
        {
            // The target is out of reach, so only cancellation can end catch-up.
            QueryCursor = _ => Interlocked.Increment(ref cursorQueries) == 1 ? Armed : Armed with { NextUsn = long.MaxValue },
            ReadJournal = (_, since, _) =>
            {
                reading.TrySetResult();
                return ([], since with { NextUsn = since.NextUsn + 1 });
            }
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host,
            blockSectionWriter: new CountingBlockSectionWriter());
        var pipe = await harness.OpenScanChannelAsync('C');
        await reading.Task.WaitAsync(TestContext.CancellationToken);

        await harness.CloseControlAsync();
        await harness.Serve.WaitAsync(TestContext.CancellationToken);

        var frames = await HostChannelHarness.ReadToEndAsync(pipe, TestContext.CancellationToken);
        Assert.AreEqual(BrokerFrameKind.ScanReady, frames[^1].Kind, "A cancelled catch-up writes no terminal frame.");
    }

    [TestMethod]
    [DataRow(5000L, BrokerFrameKind.CatchUpLost, DisplayName = "the journal trimmed past the armed cursor")]
    [DataRow(500L, BrokerFrameKind.Error, DisplayName = "the journal still holds the armed cursor")]
    public async Task ScanChannel_CatchUpTargetCannotBeQueried_IsClassifiedByTheLiveJournal(long firstUsn, object terminal)
    {
        using var window = JournalIsolation.OverrideJournalWindow(_ => new SyntheticJournalWindow(7, firstUsn, 9000, 4096, 32768));
        var cursorQueries = 0;
        var reads = 0;
        var host = BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => Interlocked.Increment(ref cursorQueries) == 1
                ? Armed
                : throw new IOException("target query failed"),
            ReadJournal = (_, since, _) =>
            {
                Interlocked.Increment(ref reads);
                return ([], since);
            }
        });

        var frames = await ScanAsync(host, new CountingBlockSectionWriter());

        AssertScanReadyThen(frames, (BrokerFrameKind)terminal);
        Assert.AreEqual(0, reads, "Catch-up never reads without a target.");
    }

    [TestMethod]
    public async Task ScanChannel_CatchUpTargetIsInARecreatedJournal_IsLostAsRecreated()
    {
        using var window = JournalIsolation.OverrideJournalWindow(_ => new SyntheticJournalWindow(8, 0, 9000, 4096, 32768));
        var cursorQueries = 0;
        var readFrom = new List<UsnJournalCursor>();
        var host = BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => Interlocked.Increment(ref cursorQueries) == 1 ? Armed : new UsnJournalCursor(8, 500),
            ReadJournal = (_, since, _) =>
            {
                readFrom.Add(since);
                throw new IOException("the journal identifier does not match");
            }
        });

        var frames = await ScanAsync(host, new CountingBlockSectionWriter());

        AssertScanReadyThen(frames, BrokerFrameKind.CatchUpLost);
        Assert.AreEqual(JournalCheckpointLossCause.JournalRecreated, ((CatchUpLostFrame)frames[^1]).Loss.Cause);
        Assert.AreSequenceEqual([Armed], readFrom, "Catch-up reads from the armed cursor, not from the new journal's.");
    }

    static void AssertCompletedWithoutError(List<BrokerFrame> frames)
    {
        var error = frames.OfType<ErrorFrame>().SingleOrDefault();
        Assert.IsNull(error, error?.Message);
        Assert.AreEqual(BrokerFrameKind.ScanCompleted, frames[^1].Kind);
    }

    static JournalBrokerHost HostOver(BusyJournal journal) => BrokerHostFactory.Create(new()
    {
        QueryCursor = _ => journal.Tip,
        ScanVolume = (_, _, _, _, _, _) => journal.WriteDuringScan([[BrokerHostFactory.Record(5, ".", 3)]]),
        ReadJournal = (_, since, _) => journal.ReadOneRecord(since),
        WatchVolume = (_, since, _, cancellationToken) => journal.WatchAsync(since, cancellationToken)
    });

    /// <summary>
    ///     A journal of one record every 100 positions. The scan adds three, and every catch-up read returns one
    ///     record and adds another, so a reader that waits for the tip to stop moving never finishes.
    /// </summary>
    sealed class BusyJournal(UsnJournalCursor armed)
    {
        const long RecordLength = 100;

        // Ends a catch-up that has no target with an Error frame, so the test fails instead of hanging.
        const int ReadLimit = 50;

        readonly List<long> _readPositions = [];

        public UsnJournalCursor Tip { get; private set; } = armed;

        public IReadOnlyList<long> ReadPositions => _readPositions;

        public IEnumerable<IReadOnlyList<MftRecord>> WriteDuringScan(IEnumerable<IReadOnlyList<MftRecord>> batches)
        {
            foreach (var batch in batches)
            {
                yield return batch;
            }

            Append();
            Append();
            Append();
        }

        public (UsnJournalEntry[] Entries, UsnJournalCursor Updated) ReadOneRecord(UsnJournalCursor since)
        {
            if (_readPositions.Count == ReadLimit)
            {
                throw new InvalidOperationException($"Catch-up was still reading after {ReadLimit} reads.");
            }

            _readPositions.Add(since.NextUsn);
            var result = RecordAt(since);
            Append();
            return result;
        }

        public async IAsyncEnumerable<(UsnJournalEntry[] Entries, UsnJournalCursor Cursor)> WatchAsync(
            UsnJournalCursor since, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            while (since != Tip)
            {
                var batch = RecordAt(since);
                since = batch.Updated;
                yield return batch;
            }

            await CancellationWaits.UntilCancelledAsync(cancellationToken).ConfigureAwait(false);
        }

        static (UsnJournalEntry[] Entries, UsnJournalCursor Updated) RecordAt(UsnJournalCursor since) =>
            ([JournalEntries.Create((ulong)since.NextUsn, since.NextUsn, "file.txt")],
                since with { NextUsn = since.NextUsn + RecordLength });

        void Append() => Tip = Tip with { NextUsn = Tip.NextUsn + RecordLength };
    }
}
