using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     The rescan failure paths around the root's write gate and the renamed-aside cache file: a
///     commit cancelled at the write gate restores the canonical file, a restore that cannot
///     delete a locked replacement stays best-effort, a blockless root's cancelled adoption
///     leaves it blockless.
/// </summary>
[TestClass]
public sealed class FileIndexRescanCleanupTests : IndexTreeTestBase
{
    protected override bool UsesMemoryTree => true;

    // Real-file publication: a locked replacement file and the rename-aside restore on disk.
    protected override bool UsesDiskCache => true;

    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    protected override bool SeedDocuments => false;

    [TestInitialize]
    public void Initialize() => CacheStore.PrepareDirectory(CacheDirectoryPath);

    [TestMethod]
    public async Task RescanAsync_CancelledAtTheWriteGate_RestoresTheRenamedAsideCacheFile()
    {
        var producedBlocks = new List<BlockFile>();
        var producerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var producerReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = Fixture.WithTree(new FileIndexOptions
        {

            CacheDirectory = CacheDirectoryPath,
            BlockStore = CacheStore,
            MftSource = new MftIndexSource(async (request, cancellationToken) =>
            {
                SeededBlocks.Write(request.BlockPath, request.VolumeSerial, journalIdentifier: 7, nextUsn: 4096, moment: SeededBlocks.SeededMoment, store: request.Store);
                var block = BlockFile.Open(request.Store, request.BlockPath, request.VolumeSerial, out _)!;
                producedBlocks.Add(block);
                if (producedBlocks.Count == 2)
                {
                    producerEntered.TrySetResult();
                    await gateHeld.Task.WaitAsync(cancellationToken);
                    producerReturned.TrySetResult();
                }

                return new MftBlockProduceResult(block, SkippedRecordCount: 0);
            })
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), TreeRoot, 1)));
        await using var index = await FileIndex.OpenAsync(options, Token);
        var canonicalPath = TestBlocks.CanonicalPath(CacheDirectoryPath, new VolumeKey('T'), 1);
        Assert.IsTrue(CacheStore.Exists(canonicalPath), "the cold scan wrote the canonical cache file");

        using var rescanCancellation = new CancellationTokenSource();
        var rescan = index.RescanAsync(rescanCancellation.Token);
        // The scan takes the write gate briefly before it produces, so the gate is held once it is producing.
        await producerEntered.Task.WaitAsync(TestContext.CancellationToken);
        await index.WaitForRootWriteGateForTest(TestContext.CancellationToken);
        gateHeld.TrySetResult();
        try
        {
            // The rescan has produced its replacement block and is parked at the write gate.
            await producerReturned.Task.WaitAsync(TestContext.CancellationToken);
            await rescanCancellation.CancelAsync();

            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => rescan);

            var produced = producedBlocks[1];
            Assert.ThrowsExactly<ObjectDisposedException>(() => _ = produced.Header,
                "the unpublished replacement block is disposed by the failed commit");
            Assert.IsTrue(CacheStore.Exists(canonicalPath), "the renamed-aside file was moved back");
            Assert.IsEmpty(CacheFiles("*.retired-*"),
                "no retired sibling is left behind");
            Assert.AreEqual(RootState.Ready, index.Status.State);
        }
        finally
        {
            index.ReleaseRootWriteGateForTest();
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")] // FileShare.None only blocks a delete on Windows
    public async Task RescanAsync_FailedScanWithALockedReplacementFile_RecordsTheFailureAndLeavesTheRetiredFileAside()
    {
        // The failed rescan's replacement file stays locked by this test, so the restore's
        // delete of it fails: the restore is best-effort and must not mask the real failure.
        var producerFailure = new IOException("the producer lost the volume");
        var failTheScan = new System.Runtime.CompilerServices.StrongBox<bool>(false);
        var lockedReplacement = new ExclusiveFileLock();
        var options = Fixture.WithTree(new FileIndexOptions
        {

            CacheDirectory = CacheDirectoryPath,
            BlockStore = CacheStore,
            MftSource = new MftIndexSource((request, cancellationToken) =>
            {
                if (failTheScan.Value)
                {
                    File.WriteAllBytes(request.BlockPath, [1, 2, 3]);
                    lockedReplacement.Lock(request.BlockPath);
                    throw producerFailure;
                }

                SeededBlocks.Write(request.BlockPath, request.VolumeSerial, journalIdentifier: 7, nextUsn: 4096, moment: SeededBlocks.SeededMoment, store: request.Store);
                return Task.FromResult(new MftBlockProduceResult(
                    BlockFile.Open(request.Store, request.BlockPath, request.VolumeSerial, out _)!,
                    SkippedRecordCount: 0));
            })
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), TreeRoot, 1)));
        await using var index = await FileIndex.OpenAsync(options, Token);
        var canonicalPath = TestBlocks.CanonicalPath(CacheDirectoryPath, new VolumeKey('T'), 1);
        Assert.IsTrue(CacheStore.Exists(canonicalPath));

        try
        {
            failTheScan.Value = true;
            var failure = await RootResultAssertions.FailureAsync<InvalidOperationException>(
                () => index.RescanAsync(Token));

            Assert.AreSame(producerFailure, failure.InnerException);
            var root = index.Status;
            Assert.AreEqual("the producer lost the volume", root.Failure?.Message);
            Assert.AreEqual(RootState.Ready, root.State,
                "the root keeps its previous block when its rescan's producer fails");
            Assert.HasCount(1, CacheFiles("*.retired-*"),
                "the restore could not move the renamed-aside file back over the locked replacement");
        }
        finally
        {
            await lockedReplacement.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task RescanAsync_FailedScanWithAThrowingDiagnosticsCallback_RestoresThePreviousBlockAndKeepsTheFailure()
    {
        // The restore reports deleting the partial replacement through Diagnostics; a callback
        // that throws there must neither replace the scan's failure nor skip moving the
        // renamed-aside previous block back into the canonical slot.
        var producerFailure = new IOException("the producer lost the volume");
        var failTheScan = new System.Runtime.CompilerServices.StrongBox<bool>(false);
        var options = Fixture.WithTree(new FileIndexOptions
        {

            CacheDirectory = CacheDirectoryPath,
            BlockStore = CacheStore,
            Diagnostics = _ =>
            {
                if (failTheScan.Value)
                {
                    throw new InvalidOperationException("the log destination closed");
                }
            },
            MftSource = new MftIndexSource((request, cancellationToken) =>
            {
                if (failTheScan.Value)
                {
                    File.WriteAllBytes(request.BlockPath, [1, 2, 3]);
                    throw producerFailure;
                }

                SeededBlocks.Write(request.BlockPath, request.VolumeSerial, journalIdentifier: 7, nextUsn: 4096, moment: SeededBlocks.SeededMoment, store: request.Store);
                return Task.FromResult(new MftBlockProduceResult(
                    BlockFile.Open(request.Store, request.BlockPath, request.VolumeSerial, out _)!,
                    SkippedRecordCount: 0));
            })
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), TreeRoot, 1)));
        var canonicalPath = TestBlocks.CanonicalPath(CacheDirectoryPath, new VolumeKey('T'), 1);
        byte[] previousBlockBytes;
        await using (var index = await FileIndex.OpenAsync(options, Token))
        {
            previousBlockBytes = await ReadSharedAsync(canonicalPath);

            failTheScan.Value = true;
            try
            {
                var failure = await RootResultAssertions.FailureAsync<InvalidOperationException>(
                    () => index.RescanAsync(Token));

                Assert.AreSame(producerFailure, failure.InnerException,
                    "the scan's own failure is reported, not the callback's exception");
                Assert.AreEqual(RootState.Ready, index.Status.State);
                Assert.IsTrue(CacheStore.Exists(canonicalPath), "the renamed-aside previous block was moved back");
                CollectionAssert.AreEqual(previousBlockBytes, await ReadSharedAsync(canonicalPath));
                Assert.IsEmpty(CacheFiles("*.retired-*"),
                    "no retired sibling is left behind");
            }
            finally
            {
                // Disposal reports through the same callback; it must not mask the assertions above.
                failTheScan.Value = false;
            }
        }

        // Releasing the previous block on dispose must not delete the restored canonical file.
        Assert.IsTrue(CacheStore.Exists(canonicalPath), "the restored file is no longer scheduled for deletion");
        CollectionAssert.AreEqual(previousBlockBytes, await ReadSharedAsync(canonicalPath));
    }

    [TestMethod]
    public async Task RescanAsync_ThrowingDiagnosticsOnTheSupersededBlockDeletion_SucceedsAndDisposesCleanly()
    {
        // The superseded block's file is deleted when its last borrow is released and the deletion
        // is reported through Diagnostics; a throwing callback must not escape the release.
        var options = Fixture.WithTree(new FileIndexOptions
        {

            CacheDirectory = CacheDirectoryPath,
            BlockStore = CacheStore,
            Diagnostics = line =>
            {
                if (line.Contains("renamed-aside block file removed after its block was released", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("the log destination closed");
                }
            },
            MftSource = new MftIndexSource((request, cancellationToken) =>
            {
                SeededBlocks.Write(request.BlockPath, request.VolumeSerial, journalIdentifier: 7, nextUsn: 4096, moment: SeededBlocks.SeededMoment, store: request.Store);
                return Task.FromResult(new MftBlockProduceResult(
                    BlockFile.Open(request.Store, request.BlockPath, request.VolumeSerial, out _)!,
                    SkippedRecordCount: 0));
            })
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), TreeRoot, 1)));
        var index = await FileIndex.OpenAsync(options, Token);
        try
        {
            var result = await index.RescanAsync(Token);

            Assert.AreEqual(RootOperationOutcome.Succeeded, result.Outcome);
        }
        finally
        {
            await index.DisposeAsync();
        }

        Assert.IsEmpty(CacheFiles("*.retired-*"),
            "the superseded block's file was deleted");
    }

    // The published block keeps its file mapped, so a plain read is refused while the index is open.
    async Task<byte[]> ReadSharedAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, Token);
        return copy.ToArray();
    }

    // Owns the handle that blocks deletion of a path, so the test disposes it however the assertions end.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")] // FileShare.None only blocks a delete on Windows
    sealed class ExclusiveFileLock : IAsyncDisposable
    {
        FileStream? _handle;

        internal void Lock(string path)
        {
            _handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        }

        public ValueTask DisposeAsync() => _handle?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    [TestMethod]
    public async Task RescanAsync_CacheDeclinedRootCancelledAtTheWriteGate_StaysBlockless()
    {
        var producerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var producerMayReturn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = Fixture.WithTree(new FileIndexOptions
        {

            CacheDirectory = CacheDirectoryPath,
            BlockStore = CacheStore,
            CacheMode = CacheMode.ExistingOnly,
            MftSource = new MftIndexSource(async (request, cancellationToken) =>
            {
                producerEntered.TrySetResult();
                await producerMayReturn.Task;
                SeededBlocks.Write(request.BlockPath, request.VolumeSerial, journalIdentifier: 7, nextUsn: 4096, moment: SeededBlocks.SeededMoment, store: request.Store);
                return new MftBlockProduceResult(
                    BlockFile.Open(request.Store, request.BlockPath, request.VolumeSerial, out _)!,
                    SkippedRecordCount: 0);
            })
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), TreeRoot, 1)));
        await using var index = await FileIndex.OpenAsync(options, Token);
        var declined = index.Status;
        Assert.AreEqual(RootState.Failed, declined.State);
        Assert.AreEqual(RootFailureKind.CacheDeclined, declined.Failure?.Kind);

        var gateHeld = false;
        try
        {
            using var rescanCancellation = new CancellationTokenSource();
            var rescan = index.RescanAsync(rescanCancellation.Token);

            // The scan takes the write gate briefly before it produces, so the gate is held once it is producing.
            await producerEntered.Task.WaitAsync(TestContext.CancellationToken);
            await index.WaitForRootWriteGateForTest(TestContext.CancellationToken);
            gateHeld = true;
            // Cancel before the producer returns: the scan completes normally, and the
            // cancellation is observed by the commit's write-gate wait.
            await rescanCancellation.CancelAsync();
            producerMayReturn.TrySetResult();

            await Assert.ThrowsAsync<OperationCanceledException>(() => rescan);

            var root = index.Status;
            Assert.AreEqual(RootState.Failed, root.State);
            Assert.AreEqual(RootFailureKind.CacheDeclined, root.Failure?.Kind,
                "the rolled-back adoption leaves the root blockless");
        }
        finally
        {
            // Safety net for a failure before the try block's own release (a WaitAsync
            // timeout, a thrown CancelAsync, or a failed assertion): TrySetResult is
            // idempotent, so this is a no-op on the normal path where line 205 already
            // released it. Without this, a stranded producer leaves the rescan permanently
            // awaiting it, and DisposeAsync then hangs waiting on that rescan instead of the
            // test reporting the real failure.
            producerMayReturn.TrySetResult();
            if (gateHeld)
            {
                index.ReleaseRootWriteGateForTest();
            }
        }
    }

    /// <summary>
    ///     A root whose watch ended without a stop reads faulted; a rescan replaces its block and,
    ///     since the watch is still requested, restarts it from the fresh cursor, which clears the
    ///     faulted catch-up and the failure message.
    /// </summary>
    [TestMethod]
    public async Task RescanAsync_AfterTheSourceEndedWithoutAStop_ClearsTheStaleFaultedCatchUp()
    {
        using var harness = new WatchHarness();
        await harness.IndexFor('T').StartWatchingAsync(Token);
        harness.Source.WatchFor('T').End();
        await harness.WaitForFaultAsync(WatchFaultKind.Channel, 'T');
        Assert.AreEqual(WatchState.Faulted, harness.RootFor('T').Watch.State);
        Assert.IsNotNull(harness.RootFor('T').Watch.FailureMessage);

        harness.SetNextProducedCursor('T', journalIdentifier: 13, nextUsn: 9000);
        await harness.IndexFor('T').RescanAsync(Token);

        var root = harness.RootFor('T');
        Assert.AreEqual(RootState.Ready, root.State);
        Assert.AreEqual(WatchState.CatchingUp, root.Watch.State,
            "the rescan replaced the faulted watch with one started from the fresh cursor");
        Assert.IsNull(root.Watch.FailureMessage);
        Assert.AreEqual(new IndexWatchTarget(new VolumeKey('T'), new UsnJournalCursor(13, 9000)), harness.Source.TargetsFor('T')[^1]);
    }
}
