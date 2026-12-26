using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BrokerProcessTests
{
    [TestMethod]
    public async Task ScriptedVolumes_ReadJournalAndGrowAreServed()
    {
        var readCursors = new System.Collections.Concurrent.ConcurrentQueue<SyntheticJournalCursor>();
        var advanced = new SyntheticJournalCursor(7, 1500);
        var cursorQueries = 0;
        var volumes = ScriptedVolumes(_ => [[SyntheticRecord(5, ".", 3)]]) with
        {
            // The target lies past what the journal returns, so the read that finds nothing new ends catch-up.
            QueryJournalCursor = _ => Interlocked.Increment(ref cursorQueries) == 1 ? ArmedSynthetic : new SyntheticJournalCursor(7, 1600),
            ReadJournal = (_, since, _) =>
            {
                readCursors.Enqueue(since);
                return since == advanced ? ([], since) : ([], advanced);
            },
            GrowUsnJournal = (_, target, _) => new UsnJournalGrowthResult
            {
                Outcome = UsnJournalGrowthOutcome.GrewAsRequested,
                RequestedMaximumSize = target.MaximumSize,
                MaximumRecommendedSize = target.MaximumSize,
                JournalSettings = target
            }
        };
        await using var handle = BrokerTestHarness.StartInProcess(volumes, new FakeTimeProvider());

        var scan = await handle.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
            null, CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        var growth = await handle.Process.GrowUsnJournalAsync('C', new UsnJournalSettings { MaximumSize = 0x08000000, AllocationDelta = 0x01000000 }, false, CancellationToken.None)
            .WaitAsync(TestContext.CancellationToken);

        Assert.AreSequenceEqual([ArmedSynthetic, advanced], [.. readCursors]);
        Assert.AreEqual(Armed, scan.ArmedCursor);
        Assert.IsNull(scan.CatchUpLoss);
        Assert.AreEqual(UsnJournalGrowthOutcome.GrewAsRequested, growth.Outcome);
        Assert.AreEqual(0x08000000L, growth.JournalSettings.MaximumSize);
        Assert.AreEqual(0x01000000L, growth.JournalSettings.AllocationDelta);
    }

    [TestMethod]
    public async Task ScriptedVolumes_WithoutGrowRefuseTheRequest()
    {
        await using var handle = BrokerTestHarness.StartInProcess(ScriptedVolumes(), new FakeTimeProvider());

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            handle.Process.GrowUsnJournalAsync('C', new UsnJournalSettings { MaximumSize = 0x08000000, AllocationDelta = 0x01000000 }, false, CancellationToken.None)
                .WaitAsync(TestContext.CancellationToken));
    }

    static async IAsyncEnumerable<(IReadOnlyList<SyntheticJournalRecord> Entries, SyntheticJournalCursor Cursor)> OneBatchThenEnd(
        SyntheticJournalRecord[] entries, SyntheticJournalCursor cursor, TaskCompletionSource ended)
    {
        yield return (entries, cursor);
        await Task.Yield();
        ended.SetResult();
    }

    [TestMethod]
    public async Task ScriptedVolumes_WatchVolumeStreamsItsBatchesToTheClient()
    {
        var entry = new SyntheticJournalRecord
        {
            RecordNumber = 20,
            ParentRecordNumber = 5,
            Usn = 1200,
            FileName = "file.txt"
        };
        var cursor = new SyntheticJournalCursor(7, 1500);
        var volumes = ScriptedVolumes() with
        {
            WatchVolume = (_, _, cancellationToken) => ScriptedJournalStreams.OneBatchThenQuiet([entry], cursor, cancellationToken)
        };
        await using var handle = BrokerTestHarness.StartInProcess(volumes, new FakeTimeProvider());

        await using var channel = await handle.Process.OpenWatchChannelAsync(new IndexWatchTarget('C', new UsnJournalCursor(7, 1000)),
            TestContext.CancellationToken);
        var reader = channel.ReadAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        await using var readerLifetime = reader;
        JournalBatch? batch = null;
        while (batch is null && await reader.MoveNextAsync())
        {
            batch = reader.Current as JournalBatch;
        }

        Assert.IsNotNull(batch);
        Assert.HasCount(1, batch.Entries);
        Assert.AreEqual(cursor.NextUsn, batch.Cursor.NextUsn);
    }

    [TestMethod]
    public async Task ScriptedVolumes_WatchVolumeThatEndsAfterItsBatchIsEnumeratedToTheEnd()
    {
        var entry = new SyntheticJournalRecord
        {
            RecordNumber = 20,
            ParentRecordNumber = 5,
            Usn = 1200,
            FileName = "file.txt"
        };
        var cursor = new SyntheticJournalCursor(7, 1500);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var volumes = ScriptedVolumes() with
        {
            WatchVolume = (_, _, _) => OneBatchThenEnd([entry], cursor, ended)
        };
        await using var handle = BrokerTestHarness.StartInProcess(volumes, new FakeTimeProvider());

        await using var channel = await handle.Process.OpenWatchChannelAsync(new IndexWatchTarget('C', new UsnJournalCursor(7, 1000)),
            TestContext.CancellationToken);

        await ended.Task.WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task ScriptedVolumes_WithoutWatchVolumeRefuseTheWatch()
    {
        await using var handle = BrokerTestHarness.StartInProcess(ScriptedVolumes(), new FakeTimeProvider());

        await using var channel = await handle.Process.OpenWatchChannelAsync(new IndexWatchTarget('C', new UsnJournalCursor(7, 1000)),
            TestContext.CancellationToken);
        var reader = channel.ReadAsync(TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        await using var readerLifetime = reader;

        var failure = await Assert.ThrowsExactlyAsync<VolumeWatchFaultException>(async () =>
            await reader.MoveNextAsync());
        Assert.Contains("no watch source", failure.Message);
    }
}
