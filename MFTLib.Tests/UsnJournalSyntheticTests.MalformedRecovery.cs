using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class UsnJournalSyntheticTests
{
    /// <summary>
    ///     A malformed record met by a live watch, read by the native parser behind the broker host, faults the
    ///     root; the recovery rescans, arms a fresh cursor past the unread records and catches up from it.
    /// </summary>
    [TestMethod]
    public async Task Watch_MalformedRecord_FaultsRescansFromAFreshCursorAndCatchesUp()
    {
        var token = TestContext.CancellationToken;
        UseFakeHandle();
        FileUtilities.Hooks._getWatchVolumeHandle = _ => FakeVolumeHandle.Create();
        QueueSuccess(BuildBufferWithShortRecord(8));

        using var rootDirectory = new TempDirectory();
        var watchedFrom = new List<UsnJournalCursor>();
        var scanCount = 0;
        var restartedWatches = new ScriptedHostWatch(token);
        await using var harness = new ScriptedWatchBrokerHarness(token,
            scanVolume: (_, _, _, _, _, _) =>
            [
                [
                    new MftRecord(5, 5, new MftRecordFields(3), "."),
                    new MftRecord(20, 5, new MftRecordFields(1), $"scan-{Interlocked.Increment(ref scanCount)}.txt")
                ]
            ],
            seams: new ScriptedBrokerSeams
            {
                WatchJournal = (volume, since, operation, watchToken) =>
                {
                    watchedFrom.Add(since);
                    return watchedFrom.Count == 1
                        ? NativeWatch(volume, since, watchToken)
                        : restartedWatches.RunAsync(since, operation, watchToken);
                }
            });
        var source = new BrokerMftBlockProducer(harness.ConnectAsync).CreateIndexSource();
        await using var index = await FileIndex.OpenAsync(new FileIndexOptions
        {
            CacheMode = CacheMode.Disabled,
            MftSource = new MftIndexSource(source.Producer, source.WatchSource)
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), rootDirectory.Path, 123u)), token);
        var armedCursor = ScriptedWatchBrokerHarness.DefaultTip;
        var tipAfterMalformedRecord = new UsnJournalCursor(armedCursor.JournalIdentifier, 2000);
        harness.SetTip('T', tipAfterMalformedRecord);
        var recorder = new WatchStateRecorder(index);
        var faulted = recorder.WaitForFaultAsync(WatchFaultKind.Volume, 'T');
        var caughtUp = recorder.WaitForStateAsync('T', change => change.Watch.State == WatchState.CaughtUp);

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.StartWatchingAsync(token)).Outcome);
        var fault = await faulted.WaitAsync(token);
        await caughtUp.WaitAsync(token);

        Assert.IsTrue(fault.IsRecovering);
        Assert.Contains("Malformed USN record", fault.Exception.Message);
        Assert.AreSequenceEqual([armedCursor, tipAfterMalformedRecord], watchedFrom);
        Assert.HasCount(1, index.Search(new SearchQuery("scan-2.txt", NameMatchMode.Exact), token));
        Assert.IsEmpty(index.Search(new SearchQuery("before.txt", NameMatchMode.Exact), token));
        Assert.IsNull(index.Status.Watch.CheckpointLoss);
        Assert.AreEqual(1, recorder.Events.Count(change => change.Fault is not null));
    }

    static async IAsyncEnumerable<(UsnJournalEntry[] Entries, UsnJournalCursor Cursor)> NativeWatch(
        VolumeKey volume, UsnJournalCursor since,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var mftVolume = MftVolume.Open(volume);
        await foreach (var batch in mftVolume.Journal.WatchUsnJournal(since, cancellationToken))
        {
            yield return batch;
        }
    }
}
