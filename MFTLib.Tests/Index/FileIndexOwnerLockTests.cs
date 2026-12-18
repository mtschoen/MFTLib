using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Two <see cref="FileIndex" /> instances over one cache directory: the second opener can
///     never validate, rename, sweep, or delete a block the first index owns. A cache-only
///     second open reports <see cref="RootFailureKind.InUse" />; a non-cache-only second open
///     scans into a private block and leaves the canonical cache alone.
/// </summary>
[TestClass]
public sealed class FileIndexOwnerLockTests : IndexTreeTestBase
{
    protected override bool UsesMemoryTree => true;

    // Real-file ownership: the canonical file and its lock file are observed on disk.
    protected override bool UsesDiskCache => true;

    FileIndexOptions Options(bool cacheOnly = false, IProgress<IndexScanProgress>? progress = null,
        Action<string>? diagnostics = null) =>
        Fixture.Options(volumeSerial: UniqueVolumeSerial,
            cacheMode: cacheOnly ? CacheMode.ExistingOnly : CacheMode.Persistent) with
        {
            ScanProgress = progress,
            Diagnostics = diagnostics
        };

    string CanonicalPath => TestBlocks.CanonicalPath(CacheDirectoryPath, new VolumeKey('T'), UniqueVolumeSerial);

    [TestMethod]
    public async Task OpenAsync_CacheOnly_SecondIndexReportsInUseAndLeavesTheFirstIndexsBlockAlone()
    {
        await using (var first = await FileIndex.OpenAsync(Options(), CancellationToken.None))
        {
            Assert.AreEqual(CacheLocation.OwnedCanonical, first.Status.Block!.CacheLocation);
            Assert.AreEqual(BlockOrigin.ProducedByScan, first.Status.Block!.Origin);
            Assert.IsTrue(CacheStore.Exists(CanonicalPath));

            await using (var second = await FileIndex.OpenAsync(Options(cacheOnly: true), CancellationToken.None))
            {
                var status = second.Status;
                Assert.AreEqual(RootState.Failed, status.State);
                Assert.IsNull(status.Block);
                Assert.AreEqual(RootFailureKind.InUse, status.Failure?.Kind);
                Assert.AreEqual(
                    "Root T: cache block is in use by another FileIndex and CacheMode.ExistingOnly forbids a scan.",
                    status.Failure?.Message);
                Assert.IsTrue(CacheStore.Exists(CanonicalPath),
                    "the second opener must not delete the first index's live block");
                Assert.AreEqual(RootState.Ready, first.Status.State);
            }

            Assert.IsTrue(CacheStore.Exists(CanonicalPath),
                "disposing the declined opener leaves the owner's block in place");
        }

        // The lock died with the first index, so a later open takes the slot and warm-starts.
        await using var third = await FileIndex.OpenAsync(Options(cacheOnly: true), CancellationToken.None);
        Assert.AreEqual(RootState.Ready, third.Status.State);
        Assert.AreEqual(BlockOrigin.WarmStartedFromCache, third.Status.Block!.Origin);
        Assert.AreEqual(CacheLocation.OwnedCanonical, third.Status.Block!.CacheLocation);
    }

    [TestMethod]
    public async Task OpenAsync_NonCacheOnly_SecondIndexScansAPrivateBlockAndNeverTouchesTheCanonicalCache()
    {
        await using var first = await FileIndex.OpenAsync(Options(), CancellationToken.None);
        var canonicalBytes = await SharedFileReader.ReadAllBytesAsync(CanonicalPath);

        string secondBlockPath;
        await using (var second = await FileIndex.OpenAsync(Options(), CancellationToken.None))
        {
            var status = second.Status;
            Assert.AreEqual(RootState.Ready, status.State);
            Assert.AreEqual(BlockOrigin.ProducedByScan, status.Block!.Origin);
            Assert.AreEqual(CacheLocation.PrivateFallback, status.Block.CacheLocation);
            secondBlockPath = second.CurrentBlock!.Block.Path;
            Assert.AreEqual(OperatingSystem.IsWindows(), File.Exists(secondBlockPath),
                "Windows keeps a delete-on-close block's directory entry while it is open; other platforms unlink it at creation");
            Assert.AreSequenceEqual(canonicalBytes, await SharedFileReader.ReadAllBytesAsync(CanonicalPath), "the owning index's canonical cache is not replaced, truncated, or deleted");
            Assert.IsNotNull(second.Find(Path.Combine(TreeRoot, "Documents", "readme.md"), TestContext.CancellationToken));
        }

        Assert.IsFalse(File.Exists(secondBlockPath),
            "the private block is delete-on-close, so disposing the second index removes it");
        Assert.AreEqual(RootState.Ready, first.Status.State);
    }

    [TestMethod]
    public async Task RescanAsync_SecondIndexDuringBlockedRescan_ReportsInUseAndTheRestoredCanonicalWarmStartsTheNextOpen()
    {
        using var cancellationTokenSource = new CancellationTokenSource();
        var progress = new BlockOnFirstArmedReport();
        uint rowsBefore;
        DateTime timestampBefore;

        await using (var first = await FileIndex.OpenAsync(Options(progress: progress), CancellationToken.None))
        {
            rowsBefore = first.HeaderOf().RowCount;
            timestampBefore = first.Status.Block!.ScanTimestamp;

            MemoryTree.AddFile(Path.Combine(TreeRoot, "Documents", "second.md"), length: 6);
            progress.Armed = true;
            var rescan = first.RescanAsync(cancellationTokenSource.Token);
            await progress.Reported;

            // The rescan is blocked mid-scan with the canonical file renamed aside. The second
            // opener cannot take the owner lock, so it reports InUse instead of validating the
            // half-written replacement or sweeping the renamed-aside file.
            await using (var second = await FileIndex.OpenAsync(Options(cacheOnly: true), CancellationToken.None))
            {
                Assert.AreEqual(RootState.Failed, second.Status.State);
                Assert.AreEqual(RootFailureKind.InUse, second.Status.Failure?.Kind);
            }

            await cancellationTokenSource.CancelAsync();
            progress.Release();
            await AssertThrowsCancellation(() => rescan);

            Assert.IsTrue(CacheStore.Exists(CanonicalPath), "the canonical file must be restored");
            Assert.IsEmpty(Directory.EnumerateFiles(CacheDirectoryPath,
                BlockFile.BlockFileName(new VolumeKey('T'), UniqueVolumeSerial) + ".retired-*"));
        }

        await using var third = await FileIndex.OpenAsync(Options(), CancellationToken.None);
        Assert.AreEqual(RootState.Ready, third.Status.State);
        Assert.AreEqual(rowsBefore, third.HeaderOf().RowCount);
        Assert.AreEqual(timestampBefore, third.Status.Block!.ScanTimestamp);
        Assert.AreEqual(BlockOrigin.WarmStartedFromCache, third.Status.Block!.Origin);
    }

    [TestMethod]
    public async Task RescanAsync_Completed_SecondIndexKeepsItsPrivateBlockWhenTheFirstIndexIsDisposed()
    {
        var deletions = new List<string>();
        var first = await FileIndex.OpenAsync(Options(diagnostics: deletions.Add), CancellationToken.None);
        try
        {
            var oldSnapshot = first.CurrentBlock;

            MemoryTree.AddFile(Path.Combine(TreeRoot, "Documents", "second.md"), length: 6);
            await first.RescanAsync(CancellationToken.None);

            var retiredPaths = Directory
                .EnumerateFiles(CacheDirectoryPath, BlockFile.BlockFileName(new VolumeKey('T'), UniqueVolumeSerial) + ".retired-*")
                .ToList();
            Assert.HasCount(1, retiredPaths);

            string secondBlockPath;
            await using (var second = await FileIndex.OpenAsync(Options(), CancellationToken.None))
            {
                secondBlockPath = second.CurrentBlock!.Block.Path;
                Assert.Contains("mftlib-private-", secondBlockPath);
                Assert.IsTrue(File.Exists(retiredPaths[0]),
                    "the second opener must not sweep the first index's retired sibling");

                await first.DisposeAsync();

                Assert.AreEqual(OperatingSystem.IsWindows(), File.Exists(secondBlockPath),
                    "the first index's disposal deletes its own retired file and never touches the second index's private block");
                Assert.IsFalse(File.Exists(retiredPaths[0]));
                Assert.AreEqual(RootState.Ready, second.Status.State);
                Assert.IsNotNull(second.Find(Path.Combine(TreeRoot, "Documents", "readme.md"), TestContext.CancellationToken));
            }

            Assert.Contains(entry => entry.Contains(".retired-") && entry.Contains("after its block was released", StringComparison.Ordinal), deletions,
                "the owning index logged its retired file's delete at release");
            GC.KeepAlive(oldSnapshot);
        }
        finally
        {
            await first.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task RescanAsync_PrivateBlockWhileCanonicalIsOwned_RescansPrivatelyAndTakesTheCanonicalSlotOnceItIsFree()
    {
        var first = await FileIndex.OpenAsync(Options(), CancellationToken.None);
        try
        {
            var canonicalBytes = await SharedFileReader.ReadAllBytesAsync(CanonicalPath);

            await using var second = await FileIndex.OpenAsync(Options(), CancellationToken.None);
            var initialStatus = second.Status;
            Assert.AreEqual(CacheLocation.PrivateFallback, initialStatus.Block!.CacheLocation);
            var firstPrivatePath = second.CurrentBlock!.Block.Path;

            // While the first index owns the slot, the second index's rescan must not rename the
            // canonical file aside: it scans privately again.
            MemoryTree.AddFile(Path.Combine(TreeRoot, "Documents", "second.md"), length: 6);
            await second.RescanAsync(CancellationToken.None);

            var secondPrivatePath = second.CurrentBlock!.Block.Path;
            Assert.AreEqual(CacheLocation.PrivateFallback, second.Status.Block!.CacheLocation);
            Assert.AreNotEqual(firstPrivatePath, secondPrivatePath);
            Assert.AreSequenceEqual(canonicalBytes, await SharedFileReader.ReadAllBytesAsync(CanonicalPath), "the canonical cache still belongs to the first index, untouched by the rescan");
            Assert.IsEmpty(Directory.EnumerateFiles(CacheDirectoryPath,
                BlockFile.BlockFileName(new VolumeKey('T'), UniqueVolumeSerial) + ".retired-*"));
            Assert.AreEqual(RootState.Ready, first.Status.State);

            // Once the owner is gone, the second index's next rescan takes the slot: the leftover
            // canonical file is renamed aside under the now-held lock and the new block takes the
            // canonical name, so later opens warm-start it.
            await first.DisposeAsync();

            Assert.AreEqual(CacheLocation.PrivateFallback, second.Status.Block!.CacheLocation);

            await second.RescanAsync(CancellationToken.None);

            Assert.AreEqual(CacheLocation.OwnedCanonical, second.Status.Block!.CacheLocation);
            Assert.AreEqual(BlockOrigin.ProducedByScan, second.Status.Block!.Origin);
            Assert.AreEqual(CacheLocation.PrivateFallback, initialStatus.Block.CacheLocation);
            Assert.AreEqual(RootState.Ready, second.Status.State);
        }
        finally
        {
            await first.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task RescanAsync_InUseFailedRoot_ScansIntoAPrivateBlockWhileTheOwnerStaysLive()
    {
        await using var first = await FileIndex.OpenAsync(Options(), CancellationToken.None);
        var canonicalBytes = await SharedFileReader.ReadAllBytesAsync(CanonicalPath);

        await using var second = await FileIndex.OpenAsync(Options(cacheOnly: true), CancellationToken.None);
        Assert.AreEqual(RootFailureKind.InUse, second.Status.Failure?.Kind);
        Assert.IsNull(second.Status.Block);

        await second.RescanAsync(CancellationToken.None);

        var status = second.Status;
        Assert.AreEqual(RootState.Ready, status.State);
        Assert.IsNull(status.Failure);
        Assert.AreEqual(CacheLocation.PrivateFallback, status.Block!.CacheLocation);
        Assert.AreSequenceEqual(canonicalBytes, await SharedFileReader.ReadAllBytesAsync(CanonicalPath));
    }

    [TestMethod]
    public async Task OpenAsync_DisabledCacheMode_CacheSlotStaysNullAfterRescan()
    {
        await using var index = await FileIndex.OpenAsync(
            Options() with { CacheMode = CacheMode.Disabled }, CancellationToken.None);
        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.IsNull(index.Status.Block!.CacheLocation);
        Assert.AreEqual(BlockOrigin.ProducedByScan, index.Status.Block!.Origin);

        await index.RescanAsync(CancellationToken.None);

        Assert.IsNull(index.Status.Block!.CacheLocation);
        Assert.IsFalse(CacheStore.Exists(CanonicalPath));
    }

    [TestMethod]
    public async Task OpenAsync_Offline_HasNoBlock()
    {
        var options = Options().WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), Path.Combine(TreeRoot, "missing"), UniqueVolumeSerial));
        await using var index = await FileIndex.OpenAsync(options, CancellationToken.None);
        Assert.AreEqual(RootState.Offline, index.Status.State);
        Assert.IsNull(index.Status.Block);
    }

    [TestMethod]
    public async Task RescanAsync_CacheDeclinedRoot_PublishesCanonicalCacheLocation()
    {
        await using var index = await FileIndex.OpenAsync(Options(cacheOnly: true), CancellationToken.None);
        Assert.AreEqual(RootState.Failed, index.Status.State);
        Assert.IsNull(index.Status.Block);

        await index.RescanAsync(CancellationToken.None);

        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.AreEqual(CacheLocation.OwnedCanonical, index.Status.Block!.CacheLocation);
        Assert.AreEqual(BlockOrigin.ProducedByScan, index.Status.Block!.Origin);
    }

    [TestMethod]
    public async Task OpenAsync_ProducerFailure_HasNoBlock()
    {
        var options = (Options() with
        {

            MftSource = new MftIndexSource((_, _) => throw new IOException("Synthetic production failure"))
        }).WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), TreeRoot, UniqueVolumeSerial));
        await using var index = await FileIndex.OpenAsync(options, CancellationToken.None);
        Assert.AreEqual(RootState.Failed, index.Status.State);
        Assert.AreEqual(RootFailureKind.ProducerFailed, index.Status.Failure?.Kind);
        Assert.IsNull(index.Status.Block);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RescanAsync_PrivateTakeover_ChangesCacheSlotOnlyAfterPublication(bool cancel)
    {
        var first = await FileIndex.OpenAsync(Options(), CancellationToken.None);
        try
        {
            var progress = new BlockOnFirstArmedReport();
            await using var second = await FileIndex.OpenAsync(Options(progress: progress), CancellationToken.None);
            var before = second.Status;
            var rowCountBefore = second.HeaderOf().RowCount;
            Assert.AreEqual(CacheLocation.PrivateFallback, before.Block!.CacheLocation);
            await first.DisposeAsync();

            using var cancellation = new CancellationTokenSource();
            progress.Armed = true;
            var rescan = second.RescanAsync(cancellation.Token);
            try
            {
                await progress.Reported.WaitAsync(TestContext.CancellationToken);
                Assert.AreEqual(CacheLocation.PrivateFallback, second.Status.Block!.CacheLocation);
                Assert.AreEqual(rowCountBefore, second.HeaderOf().RowCount);
            }
            finally
            {
                if (cancel)
                {
                    await cancellation.CancelAsync();
                }

                progress.Release();
                if (cancel)
                {
                    await AssertThrowsCancellation(() => rescan);
                }
                else
                {
                    await rescan;
                }
            }

            Assert.AreEqual(cancel ? CacheLocation.PrivateFallback : CacheLocation.OwnedCanonical,
                second.Status.Block!.CacheLocation);
            Assert.AreEqual(CacheLocation.PrivateFallback, before.Block.CacheLocation);
            Assert.AreEqual(RootState.Ready, second.Status.State);
            Assert.IsNotNull(second.Find(Path.Combine(TreeRoot, "Documents", "readme.md"), TestContext.CancellationToken));

            if (cancel)
            {
                progress.Armed = false;
                await second.RescanAsync(CancellationToken.None);
                Assert.AreEqual(CacheLocation.OwnedCanonical, second.Status.Block!.CacheLocation);
            }
        }
        finally
        {
            await first.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task RescanAsync_PrivateTakeoverCancelledDuringProduction_ReleasesCanonicalOwnerLock()
    {
        var progress = new BlockOnFirstArmedReport();
        await using var second = await OpenPrivateAfterFirstOwnerDisposesAsync(() => Options(), () => Options(progress: progress));
        using var cancellation = new CancellationTokenSource();
        progress.Armed = true;
        var rescan = second.RescanAsync(cancellation.Token);
        try
        {
            await progress.Reported.WaitAsync(TestContext.CancellationToken);
        }
        finally
        {
            await cancellation.CancelAsync();
            progress.Release();
        }

        await AssertThrowsCancellation(() => rescan);
        AssertPrivateBlockIntactWithCanonicalRestored(second);
        await AssertCanonicalSlotIsFreeAsync(cacheOnly => Options(cacheOnly: cacheOnly));
    }

    [TestMethod]
    public async Task RescanAsync_PrivateTakeoverCancelledDuringPublication_ReleasesCanonicalOwnerLock()
    {
        var producerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var producerReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var secondSource = new MftIndexSource(async (request, cancellationToken) =>
        {
            var result = ProduceSeededBlock(request);
            if (Interlocked.Increment(ref calls) == 2)
            {
                producerEntered.TrySetResult();
                await gateHeld.Task.WaitAsync(cancellationToken);
                producerReturned.TrySetResult();
            }

            return result;
        });

        await using var second = await OpenPrivateAfterFirstOwnerDisposesAsync(
            () => MftOptions(NewSeededMftSource()), () => MftOptions(secondSource));
        using var cancellation = new CancellationTokenSource();
        var rescan = second.RescanAsync(cancellation.Token);
        await producerEntered.Task.WaitAsync(TestContext.CancellationToken);
        await second.WaitForRootWriteGateForTest(TestContext.CancellationToken);
        gateHeld.TrySetResult();
        try
        {
            await producerReturned.Task.WaitAsync(TestContext.CancellationToken);
            await cancellation.CancelAsync();
            await AssertThrowsCancellation(() => rescan);
        }
        finally
        {
            second.ReleaseRootWriteGateForTest();
        }

        AssertPrivateBlockIntactWithCanonicalRestored(second);
        await AssertCanonicalSlotIsFreeAsync(cacheOnly => MftOptions(NewSeededMftSource(), cacheOnly));
    }

    [TestMethod]
    public async Task RescanAsync_PrivateTakeoverProducerFails_ReleasesCanonicalOwnerLock()
    {
        var producerFailure = new IOException("Synthetic private-takeover production failure");
        var calls = 0;
        var secondSource = new MftIndexSource((request, _) =>
            Interlocked.Increment(ref calls) == 1 ? Task.FromResult(ProduceSeededBlock(request)) : throw producerFailure);

        await using var second = await OpenPrivateAfterFirstOwnerDisposesAsync(
            () => MftOptions(NewSeededMftSource()), () => MftOptions(secondSource));
        var failure = await RootResultAssertions.FailureAsync<InvalidOperationException>(
            () => second.RescanAsync(TestContext.CancellationToken));
        Assert.AreSame(producerFailure, failure.InnerException);

        AssertPrivateBlockIntactWithCanonicalRestored(second);
        await AssertCanonicalSlotIsFreeAsync(cacheOnly => MftOptions(NewSeededMftSource(), cacheOnly));
    }

    [TestMethod]
    public async Task RescanAsync_PrivateTakeoverSetupFails_ReleasesCanonicalOwnerLock()
    {
        var faultingStore = new FaultingBlockStore(CacheStore);
        var setupFailure = new IOException("Synthetic rename-aside failure");
        await using var second = await OpenPrivateAfterFirstOwnerDisposesAsync(
            () => Options(), () => Options() with { BlockStore = faultingStore });
        faultingStore.FailMove = (_, _) => setupFailure;
        var failure = await RootResultAssertions.FailureAsync<IOException>(
            () => second.RescanAsync(TestContext.CancellationToken));
        Assert.AreSame(setupFailure, failure);

        AssertPrivateBlockIntactWithCanonicalRestored(second);
        await AssertCanonicalSlotIsFreeAsync(cacheOnly => Options(cacheOnly: cacheOnly));
    }

    FileIndexOptions MftOptions(MftIndexSource source, bool cacheOnly = false) =>
        (Options(cacheOnly: cacheOnly) with { MftSource = source })
            .WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), TreeRoot, UniqueVolumeSerial));

    static MftIndexSource NewSeededMftSource() => new((request, _) => Task.FromResult(ProduceSeededBlock(request)));

    static MftBlockProduceResult ProduceSeededBlock(MftBlockProduceRequest request)
    {
        SeededBlocks.Write(request.BlockPath, request.VolumeSerial, journalIdentifier: 7, nextUsn: 4096,
            moment: SeededBlocks.SeededMoment, store: request.Store);
        return new MftBlockProduceResult(BlockFile.Open(request.Store, request.BlockPath, request.VolumeSerial, out _)!, 0);
    }

    async Task<FileIndex> OpenPrivateAfterFirstOwnerDisposesAsync(
        Func<FileIndexOptions> firstOptions, Func<FileIndexOptions> secondOptions)
    {
        FileIndex second;
        await using (var first = await FileIndex.OpenAsync(firstOptions(), TestContext.CancellationToken))
        {
            Assert.AreEqual(CacheLocation.OwnedCanonical, first.Status.Block!.CacheLocation);
            second = await FileIndex.OpenAsync(secondOptions(), TestContext.CancellationToken);
            Assert.AreEqual(CacheLocation.PrivateFallback, second.Status.Block!.CacheLocation);
        }

        return second;
    }

    void AssertPrivateBlockIntactWithCanonicalRestored(FileIndex privateIndex)
    {
        Assert.AreEqual(RootState.Ready, privateIndex.Status.State);
        Assert.AreEqual(CacheLocation.PrivateFallback, privateIndex.Status.Block!.CacheLocation);
        Assert.IsTrue(CacheStore.Exists(CanonicalPath), "the canonical file must remain intact");
        Assert.IsEmpty(Directory.EnumerateFiles(CacheDirectoryPath,
            BlockFile.BlockFileName(new VolumeKey('T'), UniqueVolumeSerial) + ".retired-*"));
    }

    async Task AssertCanonicalSlotIsFreeAsync(Func<bool, FileIndexOptions> makeOptions)
    {
        await using (var cacheOnly = await FileIndex.OpenAsync(makeOptions(true), TestContext.CancellationToken))
        {
            Assert.AreEqual(RootState.Ready, cacheOnly.Status.State,
                $"expected canonical warm start, got failure: {cacheOnly.Status.Failure?.Kind} ({cacheOnly.Status.Failure?.Message})");
            Assert.AreEqual(BlockOrigin.WarmStartedFromCache, cacheOnly.Status.Block!.Origin);
            Assert.AreEqual(CacheLocation.OwnedCanonical, cacheOnly.Status.Block!.CacheLocation);
        }

        await using var persistent = await FileIndex.OpenAsync(makeOptions(false), TestContext.CancellationToken);
        Assert.AreEqual(RootState.Ready, persistent.Status.State);
        Assert.AreEqual(CacheLocation.OwnedCanonical, persistent.Status.Block!.CacheLocation);
    }

    static async Task AssertThrowsCancellation(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            return;
        }

        Assert.Fail("Expected an OperationCanceledException (or a derived type such as TaskCanceledException).");
    }

    public TestContext TestContext { get; set; } = null!;
}
