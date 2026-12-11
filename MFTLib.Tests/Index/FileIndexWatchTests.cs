using System.Collections.Concurrent;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class FileIndexWatchTests : IndexTreeTestBase, IAsyncDisposable
{
    protected override bool UsesMemoryTree => true;

    static readonly DateTime ChangeMoment = new(2026, 9, 2, 6, 0, 0, DateTimeKind.Utc);

    MemoryDirectoryTree? _enumerationTree;
    string EnumerationRoot => _enumerationTree!.RootPath;
    FileIndex? _index;
    FileIndex? _enumIndex;
    FileIndex? _offlineIndex;

    [TestInitialize]
    public async Task Initialize()
    {
        _enumerationTree = AddMemoryTree();

        // Seed a warm-start MFT block for volume 'T' so journal mutations are supported on it.
        CacheStore.PrepareDirectory(CacheDirectoryPath);
        var blockPath = TestBlocks.CanonicalPath(CacheDirectoryPath, new VolumeKey('T'), 0x0BADF00D);
        using (var block = TestBlocks.Create(blockPath, ProducerKind.Mft, 256, 4096, store: CacheStore))
        {
            var writer = new BlockWriter(block);
            writer.TryWriteRow(0, "", new RowColumns(0, RowFlags.InUse | RowFlags.Directory, 16, 0, ChangeMoment.Ticks, 0));
            writer.TryWriteRow(1, "Documents", new RowColumns(0, RowFlags.InUse | RowFlags.Directory, 16, 0, ChangeMoment.Ticks, 0));
            writer.TryWriteRow(2, "readme.md", new RowColumns(1, RowFlags.InUse, 32, 100, ChangeMoment.Ticks, 0));
            writer.Complete(ChangeMoment, null, cancellationToken: TestContext.CancellationToken);
        }

        var source = SyntheticIndexSource.Create(new SyntheticMftProducer(_ =>
        [
            new SyntheticRow(5, ".", 5) { IsDirectory = true },
            new SyntheticRow(6, "Documents", 5) { IsDirectory = true },
            new SyntheticRow(7, "readme.md", 6)
        ])
        { ScanTimestamp = ChangeMoment });

        _index = await FileIndex.OpenAsync(Fixture.WithTree(new FileIndexOptions
        {

            CacheDirectory = CacheDirectoryPath,
            BlockStore = CacheStore,
            MftSource = source
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), TreeRoot, 0x0BADF00D))), CancellationToken.None);
        _enumIndex = await FileIndex.OpenAsync(new FileIndexOptions
        {

            CacheDirectory = CacheDirectoryPath,
            BlockStore = CacheStore,
            MftSource = source,
            DirectorySource = _enumerationTree
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('E'), EnumerationRoot, 0x0E0E0E0E, ProducerKind.Enumeration)), CancellationToken.None);
        _offlineIndex = await FileIndex.OpenAsync(Fixture.WithTree(new FileIndexOptions
        {

            CacheDirectory = CacheDirectoryPath,
            BlockStore = CacheStore,
            MftSource = source
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('Z'), Path.Combine(TreeRoot, "does-not-exist"), 0xDEAD0000, ProducerKind.Enumeration))), CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_index is not null)
            {
                await _index.DisposeAsync();
            }

            if (_enumIndex is not null)
            {
                await _enumIndex.DisposeAsync();
            }

            if (_offlineIndex is not null)
            {
                await _offlineIndex.DisposeAsync();
            }
        }
        finally
        {
            Dispose();
        }
    }

    static UsnJournalEntry Entry(ulong recordNumber, ulong parentRecordNumber, string fileName,
        UsnReason reason)
    {
        return JournalEntries.Create(recordNumber, 1, fileName, reason, FileAttributes.Archive, parentRecordNumber,
            timestampUtc: ChangeMoment);
    }

    [TestMethod]
    public async Task StartWatchingAsync_OnAMixedIndexWithoutASource_ReportsNotApplicable()
    {
        Assert.IsFalse(_enumIndex!.Status.Watch.IsSupported);
        Assert.IsFalse(_index!.Status.Watch.IsSupported, "no source offers a watch source");
        await RootResultAssertions.NotApplicableAsync(
            () => _index!.StartWatchingAsync(CancellationToken.None));
        await RootResultAssertions.NotApplicableAsync(
            () => _enumIndex!.StartWatchingAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task StartWatchingAsync_OnAnEnumerationRoot_ReportsNotApplicableWithoutCallingSource()
    {
        var source = new FailIfCalledWatchSource();

        await using var index = await FileIndex.OpenAsync(Fixture.WithTree(new FileIndexOptions
        {

            CacheDirectory = Path.Combine(CacheDirectoryPath, "enumeration-only"),
            BlockStore = CacheStore,
            MftSource = TestMftSources.WatchOnly(source)
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('E'), TreeRoot, 0x0E0E0E0E, ProducerKind.Enumeration))), CancellationToken.None);

        await RootResultAssertions.NotApplicableAsync(
            () => index.StartWatchingAsync(CancellationToken.None));

        Assert.IsFalse(source.WasCalled);
    }

    [TestMethod]
    public async Task ApplyJournalEntries_OnEnumerationRoot_ThrowsInvalidOperation()
    {
        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _enumIndex!.ApplyJournalEntriesAsync('E', [Entry(20, 0, "injected.txt", UsnReason.FileCreate | UsnReason.Close)], new UsnJournalCursor(5, 100)));

        Assert.Contains("enumeration producer", exception.Message);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ApplyJournalEntries_CreatesARowAndRaisesChanged(bool throughTestExtensions)
    {
        var observed = new List<FileChange>();
        _index!.Changed += observed.Add;

        UsnJournalEntry[] entries = [Entry(20, 0, "injected.txt", UsnReason.FileCreate | UsnReason.Close)];
        SyntheticJournalRecord[] synthetic =
        [
            new()
            {
                RecordNumber = 20,
                ParentRecordNumber = 0,
                Usn = 1,
                Timestamp = ChangeMoment,
                Reason = SyntheticJournalReason.FileCreate | SyntheticJournalReason.Close,
                FileAttributes = FileAttributes.Archive,
                FileName = "injected.txt"
            }
        ];
        var applied = throughTestExtensions
            ? await FileIndexTestAccess.ApplyJournalEntriesAsync(_index!, 'T', synthetic, new SyntheticJournalCursor(5, 100))
            : await _index!.ApplyJournalEntriesAsync('T', entries, cursor: new UsnJournalCursor(5, 100));

        Assert.HasCount(1, applied);
        Assert.HasCount(1, observed);
        Assert.AreEqual(FileChangeKind.Created, observed[0].Kind);
        Assert.AreEqual("injected.txt", observed[0].Entry.Name);
        Assert.AreEqual(observed[0], applied[0]);
        var root = _index!.RootEntry(TestContext.CancellationToken);
        Assert.AreEqual(5UL, root.RootBlock.Block.Header.UsnJournalIdentifier);
        Assert.AreEqual(100L, root.RootBlock.Block.Header.UsnNextUsn);
        Assert.HasCount(1, _index!.Search(new SearchQuery("injected"), TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task ApplyJournalEntries_TestExtensionRejectsNullIndex()
    {
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(() =>
            FileIndexTestAccess.ApplyJournalEntriesAsync(null!, 'T', [], new SyntheticJournalCursor(5, 100)));
    }

    [TestMethod]
    public async Task ApplyJournalEntries_MakesTheNewRowVisibleToSearch()
    {
        await _index!.ApplyJournalEntriesAsync('T',
            [Entry(20, 0, "injected.txt", UsnReason.FileCreate | UsnReason.Close)],
            cursor: new UsnJournalCursor(5, 100));

        Assert.HasCount(1, _index!.Search(new SearchQuery("injected"), TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task ApplyJournalEntries_DeleteMakesTheEntryReadAsDeletedButKeepsItsName()
    {
        var target = _index!.Find(Path.Combine(TreeRoot, "Documents", "readme.md"), TestContext.CancellationToken)!.Value;
        var recordNumber = target.RecordKey.RecordNumber;

        var applied = await _index!.ApplyJournalEntriesAsync('T',
            [Entry(recordNumber, 0, "readme.md", UsnReason.FileDelete | UsnReason.Close)],
            cursor: new UsnJournalCursor(5, 200));

        Assert.AreEqual(FileChangeKind.Deleted, applied[0].Kind);
        Assert.IsTrue(target.IsDeleted);
        Assert.AreEqual("readme.md", target.Name);
    }

    sealed class ConcurrentReaderState
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Finished;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ApplyJournalEntries_ConcurrentHeldHandleReaderSeesOnlyCompleteNames(bool cancelBeforeStartup = false)
    {
        var target = _index!.Find(Path.Combine(TreeRoot, "Documents", "readme.md"), TestContext.CancellationToken)!.Value;
        var recordNumber = target.RecordKey.RecordNumber;
        const string shortName = "x";
        const string longName = "journal-renamed-document.txt";
        var state = new ConcurrentReaderState();
        var unexpectedNames = new ConcurrentQueue<string>();

        using var startupCancellation = cancelBeforeStartup
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        if (cancelBeforeStartup)
        {
            await startupCancellation.CancelAsync();
        }

        var reader = Task.Run(() =>
        {
            state.Started.TrySetResult();
            while (!state.Finished)
            {
                var name = target.Name;
                if (name is not "readme.md" and not shortName and not longName)
                {
                    unexpectedNames.Enqueue(name);
                }

                Thread.Yield();
            }
        }, startupCancellation.Token);

        try
        {
            var completed = await Task.WhenAny(state.Started.Task, reader).WaitAsync(startupCancellation.Token);
            if (completed == state.Started.Task)
            {
                await state.Started.Task;
                for (var iteration = 0; iteration < 64; iteration++)
                {
                    var name = iteration % 2 == 0 ? shortName : longName;
                    await _index!.ApplyJournalEntriesAsync('T',
                        [Entry(recordNumber, 1, name, UsnReason.RenameNewName | UsnReason.Close)],
                        cursor: new UsnJournalCursor(5, iteration + 1));
                    Thread.Yield();
                }
            }
        }
        catch (OperationCanceledException) when (cancelBeforeStartup)
        {
        }
        finally
        {
            state.Finished = true;
            try
            {
                await reader;
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (!cancelBeforeStartup)
        {
            Assert.IsEmpty(unexpectedNames,
                $"Reader observed torn names: {string.Join(", ", unexpectedNames)}");
            Assert.AreEqual(longName, target.Name);
        }
    }

    [TestMethod]
    public async Task ApplyJournalEntries_ARecordNoGrowthCanStoreReportsReadyWithCapacityExhausted()
    {
        await _index!.ApplyJournalEntriesAsync('T',
            [Entry((ulong)uint.MaxValue + 1, 0, "far.txt", UsnReason.FileCreate | UsnReason.Close)],
            cursor: new UsnJournalCursor(5, 300));

        Assert.AreEqual(RootState.Ready, _index!.Status.State);
        Assert.IsTrue(_index!.Status.Block!.IsCapacityExhausted);
        Assert.IsNotNull(_index!.Find(Path.Combine(TreeRoot, "Documents", "readme.md"), TestContext.CancellationToken));

        await _index!.RescanAsync(CancellationToken.None);

        var replaced = _index!.Status;
        Assert.AreEqual(RootState.Ready, replaced.State);
        Assert.IsFalse(replaced.Block!.IsCapacityExhausted);
        Assert.IsNotNull(_index!.Find(Path.Combine(TreeRoot, "Documents", "readme.md"), TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task ApplyJournalEntries_UnknownRootThrows()
    {
        var batch = _index!.ApplyJournalEntriesAsync('Q', [], new UsnJournalCursor(0, 0));
        var exception = await Assert.ThrowsExactlyAsync<ArgumentException>(() => batch);

        Assert.AreEqual("root", exception.ParamName);
    }

    [TestMethod]
    public async Task ApplyJournalEntries_ConfiguredButOfflineRootThrowsInvalidOperation()
    {
        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _offlineIndex!.ApplyJournalEntriesAsync('Z', [], new UsnJournalCursor(0, 0)));

        Assert.Contains("offline", exception.Message);
    }

    [TestMethod]
    public async Task ApplyJournalEntries_HandlerException_StillDeliversEveryChangeToOtherSubscribersThenSurfaces()
    {
        var firstSubscriberCallCount = 0;
        _index!.Changed += _ =>
        {
            firstSubscriberCallCount++;
            if (firstSubscriberCallCount == 1)
            {
                throw new InvalidOperationException("boom");
            }
        };

        var secondSubscriberChanges = new List<FileChange>();
        _index!.Changed += secondSubscriberChanges.Add;

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _index!.ApplyJournalEntriesAsync('T',
            [
                Entry(20, 0, "first.txt", UsnReason.FileCreate | UsnReason.Close),
                Entry(21, 0, "second.txt", UsnReason.FileCreate | UsnReason.Close)
            ],
            cursor: new UsnJournalCursor(5, 100)));

        Assert.AreEqual("boom", thrown.Message);
        Assert.HasCount(2, secondSubscriberChanges);
        Assert.AreSequenceEqual(["first.txt", "second.txt"], [.. secondSubscriberChanges.Select(change => change.Entry.Name)], SequenceOrder.InAnyOrder);
    }

    [TestMethod]
    public async Task ApplyJournalEntries_MultipleHandlerExceptions_ThrowsAggregateException()
    {
        _index!.Changed += _ => throw new InvalidOperationException("first boom");
        _index!.Changed += _ => throw new InvalidOperationException("second boom");

        var thrown = await Assert.ThrowsExactlyAsync<AggregateException>(() => _index!.ApplyJournalEntriesAsync('T',
            [Entry(20, 0, "first.txt", UsnReason.FileCreate | UsnReason.Close)],
            cursor: new UsnJournalCursor(5, 100)));

        Assert.HasCount(2, thrown.InnerExceptions);
        Assert.AreSequenceEqual(["first boom", "second boom"], [.. thrown.InnerExceptions.Select(exception => exception.Message)], SequenceOrder.InAnyOrder);
    }

    [TestMethod]
    public async Task ApplyJournalEntries_SingleHandlerException_KeepsTheStackTraceOfTheHandlerThatThrew()
    {
        _index!.Changed += ThrowingSubscriber;

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _index!.ApplyJournalEntriesAsync('T',
            [Entry(20, 0, "first.txt", UsnReason.FileCreate | UsnReason.Close)],
            cursor: new UsnJournalCursor(5, 100)));

        // Rethrowing the caught instance directly would replace this frame with the throw site
        // inside MFTLib, leaving a consumer no way to find the handler that actually failed.
        Assert.Contains(nameof(ThrowingSubscriber), thrown.StackTrace ?? string.Empty);
    }

    [TestMethod]
    public async Task ApplyJournalEntries_CreateClosePairAcrossBatches_RaisesExactlyOneCreated()
    {
        var observed = new List<FileChange>();
        _index!.Changed += observed.Add;

        var first = await _index!.ApplyJournalEntriesAsync('T',
            [Entry(20, 0, "injected.txt", UsnReason.FileCreate)], cursor: new UsnJournalCursor(5, 100));
        var second = await _index!.ApplyJournalEntriesAsync('T',
            [Entry(20, 0, "injected.txt", UsnReason.FileCreate | UsnReason.Close)], cursor: new UsnJournalCursor(5, 101));

        Assert.HasCount(1, first);
        Assert.IsEmpty(second);
        Assert.HasCount(1, observed);
        Assert.AreEqual(FileChangeKind.Created, observed[0].Kind);
    }

    [TestMethod]
    public async Task ApplyJournalEntries_CloseCarryingAnUnreportedReason_StillRaisesOneChange()
    {
        var target = _index!.Find(Path.Combine(TreeRoot, "Documents", "readme.md"), TestContext.CancellationToken)!.Value;
        var recordNumber = target.RecordKey.RecordNumber;
        await _index!.ApplyJournalEntriesAsync('T',
            [Entry(recordNumber, 1, "readme.md", UsnReason.DataExtend)], cursor: new UsnJournalCursor(5, 100));

        var second = await _index!.ApplyJournalEntriesAsync('T',
            [Entry(recordNumber, 1, "readme.md", UsnReason.DataExtend | UsnReason.DataTruncation | UsnReason.Close)],
            cursor: new UsnJournalCursor(5, 101));

        Assert.HasCount(1, second);
        Assert.AreEqual(FileChangeKind.Modified, second[0].Kind);
    }

    static void ThrowingSubscriber(FileChange change)
    {
        throw new InvalidOperationException("boom");
    }

    /// <summary>Every member fails the test, so an index with nothing watchable proves it.</summary>
    sealed class FailIfCalledWatchSource : IIndexWatchSource
    {
        public bool WasCalled { get; private set; }

        public Task<IIndexVolumeWatch> StartAsync(IndexWatchTarget target, CancellationToken cancellationToken)
        {
            WasCalled = true;
            throw new AssertFailedException(
                $"Source was asked to start root {target.Volume} with cancellation {cancellationToken.CanBeCanceled}.");
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
