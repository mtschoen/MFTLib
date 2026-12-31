using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>Hard link changes reach the index through ordinary watch batches.</summary>
[TestClass]
public sealed class BrokerHardLinkWatchTests
{
    public TestContext TestContext { get; set; } = null!;

    const uint RootRecord = 5;
    const uint OldParentRecord = 20;
    const uint NewParentRecord = 21;
    const uint ChildRecord = 30;
    const uint OtherRecord = 31;
    const ushort ChildSequence = 6;
    const string ChildName = "AppIcon.scale-125.png";

    static readonly DateTime ChangeMoment = new(2026, 11, 18, 6, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public async Task LinkAddedInNewParentThenOldLinkRemoved_OverTheBroker_RootsTheRowUnderTheSurvivingParent()
    {
        using var roots = new TempDirectory("broker-hard-link-roots");
        using var cache = new TempDirectory("broker-hard-link-cache", create: false);
        await using var harness = new ScriptedWatchBrokerHarness(TestContext.CancellationToken,
            scanVolume: ScanWithChildUnderOldParent);
        var token = harness.CancellationToken;
        var source = new BrokerMftBlockProducer(harness.ConnectAsync).CreateIndexSource();
        var rootDirectory = Directory.CreateDirectory(Path.Combine(roots.Path, "T")).FullName;
        await using var index = await FileIndex.OpenAsync(new FileIndexOptions
        {
            CacheDirectory = cache.Path,
            CacheMode = CacheMode.Disabled,
            MftSource = new MftIndexSource(source.Producer, source.WatchSource)
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), rootDirectory, 123u)), token);
        await index.StartWatchingAsync(token);
        var run = await harness.Watch('T').RunAsync(1);
        var reused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        index.Changed += change =>
        {
            if (change.Name == "servicehub.config.json")
            {
                reused.TrySetResult();
            }
        };

        run.Push([
            Entry(ChildRecord, OldParentRecord, "temp", UsnReason.HardLinkChange | UsnReason.Close, usn: 101),
            Entry(ChildRecord, OldParentRecord, "temp", UsnReason.RenameOldName, usn: 102),
            Entry(ChildRecord, OldParentRecord, "renamed", UsnReason.RenameNewName, usn: 103),
            Entry(ChildRecord, OldParentRecord, "renamed", UsnReason.RenameOldName, usn: 104),
            Entry(ChildRecord, NewParentRecord, "moved", UsnReason.RenameNewName | UsnReason.Close, usn: 105),
            Entry(OtherRecord, NewParentRecord, "other", UsnReason.FileCreate | UsnReason.Close, usn: 106),
            Entry(ChildRecord, NewParentRecord, "moved", UsnReason.HardLinkChange | UsnReason.Close, usn: 107),
            Entry(OtherRecord, NewParentRecord, "other", UsnReason.RenameOldName, usn: 108),
            Entry(OtherRecord, NewParentRecord, "moved", UsnReason.RenameNewName | UsnReason.Close, usn: 109),
            Entry(ChildRecord, NewParentRecord, ChildName, UsnReason.HardLinkChange | UsnReason.Close, usn: 110),
            Entry(ChildRecord, OldParentRecord, ChildName, UsnReason.HardLinkChange | UsnReason.Close, usn: 111),
            Entry(OldParentRecord, RootRecord, "OldVersion", UsnReason.FileDelete | UsnReason.Close, sequence: 3,
                FileAttributes.Directory),
            Entry(OldParentRecord, NewParentRecord, "servicehub.config.json", UsnReason.FileCreate | UsnReason.Close,
                sequence: 4)
        ], nextUsn: 200);
        await reused.Task.WaitAsync(token);

        var child = index.Search(new SearchQuery(ChildName, NameMatchMode.Exact), token).Single();
        Assert.AreEqual(Path.Combine(rootDirectory, "NewVersion", ChildName), child.Path);
        Assert.AreEqual(OtherRecord, index.Find(Path.Combine(rootDirectory, "NewVersion", "moved"), token)!.Value.RecordKey.RecordNumber);
        Assert.AreEqual(3u, index.Status.Block!.LiveFileCount);
        Assert.AreEqual(5u, index.Status.Block.LiveRowCount);
        await index.StopWatchingAsync(token);
    }

    static IEnumerable<IReadOnlyList<MftRecord>> ScanWithChildUnderOldParent(VolumeKey volume,
        ParseThreadAllowance parseThreads, BlockWriteReporting reporting, MftScanOptions scanOptions,
        Action<long> recordsOmitted, CancellationToken cancellationToken)
    {
        const ushort inUseDirectory = 3;
        yield return
        [
            new MftRecord(RootRecord, RootRecord, new MftRecordFields(inUseDirectory, FileAttributes.Directory, sequenceNumber: 5), "."),
            new MftRecord(OldParentRecord, RootRecord,
                new MftRecordFields(inUseDirectory, FileAttributes.Directory, sequenceNumber: 3), "OldVersion"),
            new MftRecord(NewParentRecord, RootRecord,
                new MftRecordFields(inUseDirectory, FileAttributes.Directory, sequenceNumber: 25), "NewVersion"),
            new MftRecord(ChildRecord, OldParentRecord,
                new MftRecordFields(1, FileAttributes.Archive, size: 100, sequenceNumber: ChildSequence), ChildName)
        ];
    }

    static UsnJournalEntry Entry(ulong recordNumber, ulong parentRecordNumber, string fileName, UsnReason reason,
        ushort sequence = ChildSequence, FileAttributes attributes = FileAttributes.Archive, long usn = 1) =>
        new UsnJournalEntry(new UsnJournalEntryOptions
        {
            RecordNumber = recordNumber,
            ParentRecordNumber = parentRecordNumber,
            SequenceNumber = sequence,
            Usn = usn,
            TimestampUtc = ChangeMoment,
            Reason = reason,
            FileAttributes = attributes,
            FileName = fileName
        });

}
