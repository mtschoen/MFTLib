using System.Runtime.CompilerServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The catch-up loss test installs JournalCheckpointCheck's process-wide journal override.
[TestClass]
[DoNotParallelize]
public sealed class MftProducerEndToEndTests : BrokerBlockTestBase, IDisposable
{
    static readonly DateTime Modified = new(2026, 9, 3, 12, 30, 0, DateTimeKind.Utc);
    static readonly UsnJournalCursor RearmedCursor = new(71, 13000);
    static readonly SyntheticJournalWindow TrimmedWindow = new(71, 20000, 30000, 4096, 32768);
    TempDirectory _rootOwner = null!;
    string _rootDirectory = null!;
    MemoryCacheDirectory _cache = null!;

    [TestInitialize]
    public void Initialize()
    {
        _rootOwner = new TempDirectory("mft-end-to-end");
        _rootDirectory = _rootOwner.Path;
        _cache = new MemoryCacheDirectory(new FakeTimeProvider());
    }

    [TestCleanup]
    public void Cleanup()
    {
        _cache.Dispose();
        MemoryCacheGuard.RequireNothingOnDisk(_cache);
        _rootOwner.Dispose();
    }

    public void Dispose() => Cleanup();

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task PersistentBrokerScan_FirstWatchBatchCommitsBootMarkAndCloseClearsIt()
    {
        var token = TestContext.CancellationToken;
        var clock = new FakeTimeProvider();
        var watch = new ScriptedHostWatch(token);
        var host = BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            ScanVolume = (_, _, _, _, _, _) => Records(),
            WatchVolume = (_, since, operation, stop) => watch.RunAsync(since, operation, stop),
            TimeProvider = clock
        });
        var pipes = new InMemoryBrokerPipes(new BrokerTestHarnessOptions { TimeProvider = clock }, null);
        var (client, server) = pipes.CreatePair(InMemoryBrokerPipes.ControlPipeName);
        var serving = host.ServeAsync(server, pipes.ConnectAsync, new RealBlockSectionWriter(clock), token);
        try
        {
            await using var process = new BrokerProcess(client, pipes, BrokerProcess.CreateRealVolumeBlockSection, clock);
            var options = new FileIndexOptions
            {
                MftSource = new BrokerMftBlockProducer(Connect(process)).CreateIndexSource(),
                CacheMode = CacheMode.Persistent,
                CacheDirectory = At("cache")
            }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('C'), _rootDirectory, 123));
            await using (var index = await FileIndex.OpenAsync(options, token))
            {
                AssertReady(index);
                Assert.AreEqual(BlockOrigin.ProducedByScan, index.Status.Block!.Origin);
                var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                index.Changed += change =>
                {
                    if (change.Name == "added.txt")
                    {
                        applied.TrySetResult();
                    }
                };
                index.OnWatchFault(fault => applied.TrySetException(fault.Exception));
                Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.StartWatchingAsync(token)).Outcome);
                var run = await watch.RunAsync(1);
                run.Push([JournalEntry(20, "added.txt", UsnReason.HardLinkChange | UsnReason.Close, 12400)],
                    AdvancedCursor.NextUsn);
                await applied.Task.WaitAsync(token);
                Assert.AreEqual(BootIdentity.Current, index.CurrentBlock!.Block.Header.OpenBootIdentity);
                Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.StopWatchingAsync(token)).Outcome);
            }
            await using var reopened = await FileIndex.OpenAsync(options with { CacheMode = CacheMode.ExistingOnly }, token);
            Assert.AreEqual(BlockOrigin.WarmStartedFromCache, reopened.Status.Block?.Origin);
            Assert.AreEqual(0UL, reopened.CurrentBlock!.Block.Header.OpenBootIdentity);
            Assert.AreEqual(20UL, reopened.Find(At("documents", "added.txt"), token)!.Value.RecordKey.RecordNumber);
        }
        finally
        {
            try
            {
                watch.ReleaseAll();
                await client.DisposeAsync();
                await serving.WaitAsync(token);
            }
            finally
            {
                pipes.CloseHostEnds();
            }
        }
    }

    [TestMethod]
    public async Task OpenAsync_AdoptsBrokerBlockAndAppliesCatchUpAtRecordNumbers()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            QueryVolumeInformation = _ => VolumeInformation,
            ScanVolume = (_, _, _, _, _, _) => Records(),
            ReadJournal = CatchUpSources.ToTip(AdvancedCursor, CatchUpEntries())
        }));
        var source = new BrokerMftBlockProducer(Connect(broker.Process)).CreateIndexSource();
        await using var index = await FileIndex.OpenAsync(Options(source), CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        AssertReady(index);
        Assert.AreEqual(24u, index.HeaderOf('C').RowCount);
        Assert.AreEqual(_rootDirectory, index.RootEntry(TestContext.CancellationToken).Path);
        var notes = index.Find(At("documents", "notes.txt"), TestContext.CancellationToken)!.Value;
        Assert.AreEqual(20UL, notes.RecordKey.RecordNumber);
        Assert.AreEqual(4096L, notes.Size);
        Assert.IsTrue(notes.IsSizeKnown);
        Assert.AreEqual(Modified, notes.LastWriteTime);
        Assert.AreSequenceEqual(new ulong[] { 20, 22 }, [.. index.Search(new SearchQuery("notes.txt"), TestContext.CancellationToken).Select(entry => entry.RecordKey.RecordNumber)], SequenceOrder.InAnyOrder);
        var duplicates = CollectFileRows(index).GroupBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .Single(group => group.Count() > 1);
        Assert.AreEqual("notes.txt", duplicates.Key);
        Assert.HasCount(2, duplicates);
        var deleted = index.Find(At("documents", "obsolete.txt"), TestContext.CancellationToken)!.Value;
        var renamed = index.Find(At("documents", "draft.txt"), TestContext.CancellationToken)!.Value;
        Assert.IsNull(index.Status.Watch.CheckpointLoss);
        var block = index.RootEntry(TestContext.CancellationToken).RootBlock.Block;
        Assert.AreEqual(ArmedCursor.NextUsn, block.Header.UsnNextUsn);
        Assert.IsNull(index.Find(At("documents", "created.txt"), TestContext.CancellationToken));

        var changes = await index.ApplyJournalEntriesAsync('C', CatchUpEntries(), new UsnJournalCursor(AdvancedCursor.JournalIdentifier, AdvancedCursor.NextUsn));

        Assert.AreSequenceEqual([FileChangeKind.Created, FileChangeKind.Deleted, FileChangeKind.Renamed], [.. changes.Select(change => change.Kind)]);
        Assert.AreEqual(30UL, index.Find(At("documents", "created.txt"), TestContext.CancellationToken)!.Value.RecordKey.RecordNumber);
        Assert.IsTrue(deleted.IsDeleted);
        Assert.IsTrue(block.Rows[21].IsDeleted);
        Assert.IsNull(index.Find(At("documents", "obsolete.txt"), TestContext.CancellationToken));
        Assert.AreEqual("published.txt", renamed.Name);
        Assert.AreEqual(23UL, index.Find(At("documents", "published.txt"), TestContext.CancellationToken)!.Value.RecordKey.RecordNumber);
        Assert.IsNull(index.Find(At("documents", "draft.txt"), TestContext.CancellationToken));
        Assert.AreEqual(AdvancedCursor.JournalIdentifier, block.Header.UsnJournalIdentifier);
        Assert.AreEqual(AdvancedCursor.NextUsn, block.Header.UsnNextUsn);
        Assert.IsGreaterThan(ArmedCursor.NextUsn, block.Header.UsnNextUsn);
    }

    [TestMethod]
    public async Task OpenAsync_BlockProgressAndEveryNameSurviveTheProtocol()
    {
        var parsingReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new List<IndexScanProgress>();
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            QueryVolumeInformation = _ => VolumeInformation,
            ScanVolume = (_, _, reporting, _, _, cancellationToken) =>
            {
                reporting.Progress?.Report(BlockWriteProgress.Scanning(6, 6));
                parsingReceived.Task.Wait(cancellationToken);
                return Records();
            }
        }));
        var source = new BrokerMftBlockProducer(Connect(broker.Process)).CreateIndexSource();
        var options = Options(source) with
        {
            ScanProgress = new SynchronousProgress<IndexScanProgress>(value =>
            {
                progress.Add(value);
                if (value.Phase == IndexScanPhase.Scanning)
                {
                    parsingReceived.TrySetResult();
                }
            })
        };
        await using var index = await FileIndex.OpenAsync(options, CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        AssertReady(index);
        var scanning = progress.FindLast(value => value.Phase == IndexScanPhase.Scanning);
        Assert.IsNotNull(scanning);
        Assert.AreEqual(6u, scanning.WrittenRowCount);
        Assert.AreEqual(6u, scanning.ExpectedRowCount);
        Assert.IsTrue(progress.All(value => value.Root == new VolumeKey('C')));
        Assert.Contains(value => value.Phase == IndexScanPhase.Indexing && value.ExpectedRowCount is null, progress);
        Assert.IsLessThan(progress.FindIndex(value => value.Phase == IndexScanPhase.Indexing),
            progress.FindLastIndex(value => value.Phase == IndexScanPhase.Scanning), "Indexing follows every Scanning sample");
        Assert.IsTrue(index.Find(At("documents"), TestContext.CancellationToken)!.Value.IsDirectory);
        Assert.IsNotNull(index.Find(At("documents", "notes.txt"), TestContext.CancellationToken));
        Assert.IsNotNull(index.Find(At("notes.txt"), TestContext.CancellationToken));
        Assert.IsNotNull(index.Find(At("documents", "obsolete.txt"), TestContext.CancellationToken));
        Assert.IsNotNull(index.Find(At("documents", "draft.txt"), TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task OpenAsync_RecordBeyondPlannedCapacityReportsReadyWithCapacityExhausted()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            ScanVolume = (_, _, _, _, _, _) => Records().Append([Record(1_000_000, 5, "beyond.txt")]),
            QueryVolumeInformation = _ => new NtfsVolumeInformation(1024, 1024)
        }));
        var source = new BrokerMftBlockProducer(Connect(broker.Process)).CreateIndexSource();
        await using var index = await FileIndex.OpenAsync(Options(source), CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        var created = broker.Sections.Single().Block;
        Assert.IsLessThan(1_000_000u, created.Header.SlotCapacity);
        Assert.IsTrue(created.Header.IsComplete);
        Assert.IsTrue(created.Header.IsCapacityExhausted);
        Assert.IsTrue(index.Status.Block!.IsCapacityExhausted);
        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.AreEqual(ProducerKind.Mft, index.HeaderOf('C').ProducerKind);
        Assert.IsNotNull(index.Find(At("documents", "notes.txt"), TestContext.CancellationToken));
        Assert.IsNull(index.Find(At("beyond.txt"), TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task BlockSession_ReplacesParkedWatchCursorAndIndexRescanPreservesOldHandles()
    {
        // The watch a root runs is armed from its published block's cursor, not from the cursor
        // catch-up advanced to (WatchCatchUp.cs, BuildWatchTarget). A rescan publishes a
        // block with a fresh armed cursor, and the restarted watch follows it.
        var rearmed = new StrongBox<int>();
        var scanCount = new StrongBox<int>();
        var watchSource = new ScriptedWatchSource();
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryVolumeInformation = _ => VolumeInformation,
            QueryCursor = _ => Volatile.Read(ref rearmed.Value) == 0 ? ArmedCursor : RearmedCursor,
            ScanVolume = (_, _, _, _, _, _) => Interlocked.Increment(ref scanCount.Value) == 1
                ? Records()
                : [[Record(5, 5, ".", directory: true), Record(40, 5, "replacement.txt")]],
            ReadJournal = (_, since, _) => ([], Volatile.Read(ref rearmed.Value) == 0 ? AdvancedCursor : since)
        }));
        var producer = new BrokerMftBlockProducer(Connect(broker.Process)).CreateIndexSource().Producer;
        await using var index = await FileIndex.OpenAsync(Options(new MftIndexSource(producer, watchSource.IndexSource)),
            CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        var previous = index.Find(At("documents", "notes.txt"), TestContext.CancellationToken)!.Value;
        var previousBlock = previous.RootBlock.Block;
        var firstBlockCursor = new UsnJournalCursor(previousBlock.Header.UsnJournalIdentifier, previousBlock.Header.UsnNextUsn);

        await index.StartWatchingAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual(ArmedCursor, firstBlockCursor);
        Assert.AreNotEqual(AdvancedCursor, firstBlockCursor, "catch-up advanced past the armed cursor");
        var firstStart = watchSource.Starts.Single();
        Assert.AreEqual(new ScriptedWatchStart('C', firstBlockCursor.ToSynthetic()), firstStart);

        Volatile.Write(ref rearmed.Value, 1);
        await index.RescanAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual(2, scanCount.Value);
        var replacementBlock = index.RootEntry(TestContext.CancellationToken).RootBlock.Block;
        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.AreNotSame(previousBlock, replacementBlock);
        Assert.AreEqual(RearmedCursor.NextUsn, replacementBlock.Header.UsnNextUsn);
        Assert.AreEqual(40UL, index.Find(At("replacement.txt"), TestContext.CancellationToken)!.Value.RecordKey.RecordNumber);
        Assert.IsNull(index.Find(At("documents", "notes.txt"), TestContext.CancellationToken));
        Assert.HasCount(2, watchSource.Starts);
        Assert.AreEqual(new ScriptedWatchStart('C', RearmedCursor.ToSynthetic()), watchSource.Starts[1]);
        Assert.AreEqual(Path.Combine(_rootDirectory, "documents", "notes.txt"), previous.Path);
        Assert.AreEqual("notes.txt", previous.Name);
        Assert.AreEqual(4096L, previous.Size);
        Assert.AreEqual(Modified, previous.LastWriteTime);
        Assert.IsFalse(previous.IsDeleted);
    }

    [TestMethod]
    public async Task OpenAsync_CatchUpLossAdoptsCompleteBlockWithTheArmedCursor()
    {
        using var journal = JournalIsolation.OverrideJournalWindow(_ => TrimmedWindow);
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            QueryVolumeInformation = _ => VolumeInformation,
            ScanVolume = (_, _, _, _, _, _) => Records(),
            ReadJournal = (_, _, _) => throw new IOException("journal wrapped during scan")
        }));
        var source = new BrokerMftBlockProducer(Connect(broker.Process)).CreateIndexSource();
        await using var index = await FileIndex.OpenAsync(Options(source), CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        var loss = index.Status.Watch.CheckpointLoss;
        Assert.IsNotNull(loss);
        Assert.AreEqual(JournalCheckpointLossDetection.ScanCatchUp, loss.DetectedDuring);
        var block = index.RootEntry(TestContext.CancellationToken).RootBlock.Block;
        Assert.IsTrue(block.Header.IsComplete);
        Assert.AreEqual(ArmedCursor.NextUsn, block.Header.UsnNextUsn);
        Assert.AreEqual(ProducerKind.Mft, index.HeaderOf('C').ProducerKind);
        Assert.IsNotNull(index.Find(At("documents", "notes.txt"), TestContext.CancellationToken));
    }

    static List<(string Name, FileEntry Entry)> CollectFileRows(FileIndex index)
    {
        var rows = new List<(string Name, FileEntry Entry)>();
        foreach (var row in index.EnumerateRows(new SearchQuery(null) { IsDirectory = false }, CancellationToken.None))
        {
            rows.Add((row.Name.ToString(), row.ToEntry()));
        }

        return rows;
    }

    string At(params string[] segments) => Path.Combine([_rootDirectory, .. segments]);

    FileIndexOptions Options(MftIndexSource source) => _cache.Apply(new FileIndexOptions
    {
        MftSource = source
    }).WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('C'), _rootDirectory, 123));

    static void AssertReady(FileIndex index)
    {
        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.AreEqual(ProducerKind.Mft, index.HeaderOf('C').ProducerKind);
        Assert.IsTrue(index.Status.Watch.IsSupported);
        Assert.IsFalse(index.Status.Block!.IsCapacityExhausted);
        Assert.IsNull(index.Status.Failure);
    }

    static IEnumerable<IReadOnlyList<MftRecord>> Records() =>
    [
        [Record(5, 5, ".", directory: true), Record(10, 5, "documents", directory: true)],
        [Record(20, 10, "notes.txt"), Record(21, 10, "obsolete.txt"),
            Record(22, 5, "notes.txt"), Record(23, 10, "draft.txt")]
    ];

    static MftRecord Record(ulong recordNumber, ulong parentRecordNumber, string name, bool directory = false) =>
        new(recordNumber, parentRecordNumber,
            new MftRecordFields(directory ? (ushort)3 : (ushort)1,
                directory ? FileAttributes.Directory : FileAttributes.Normal,
                directory ? 0 : 4096, Modified.ToFileTimeUtc()), name);

    static UsnJournalEntry[] CatchUpEntries() =>
    [
        JournalEntry(30, "created.txt", UsnReason.FileCreate, 12400),
        JournalEntry(21, "obsolete.txt", UsnReason.FileDelete, 12410),
        JournalEntry(23, "published.txt", UsnReason.RenameNewName, 12420)
    ];

    static UsnJournalEntry JournalEntry(ulong recordNumber, string name, UsnReason reason, long journalPosition) =>
        new UsnJournalEntry(new UsnJournalEntryOptions
        {
            RecordNumber = recordNumber,
            ParentRecordNumber = 10,
            FileName = name,
            Reason = reason,
            Usn = journalPosition,
            TimestampUtc = Modified,
            FileAttributes = FileAttributes.Normal
        });

    public TestContext TestContext { get; set; } = null!;
}
