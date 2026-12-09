using System.Collections.Concurrent;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A cancelled or failed scan into the canonical cache slot deletes the partial block it wrote,
///     while its index still holds the block's owner lock, and reports the delete through
///     <see cref="FileIndexOptions.Diagnostics" />. A rescan's previous block survives.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class FileIndexPartialCanonicalBlockTests : IndexTreeTestBase
{
    protected override bool UsesMemoryTree => true;

    // Real-file cleanup: partial canonical files, a directory in the block's place and a held file handle.
    protected override bool UsesDiskCache => true;

    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    const ulong VolumeSerial = 0x2970;
    string _canonicalPath = null!;

    [TestInitialize]
    public void Initialize()
    {
        CacheStore.PrepareDirectory(CacheDirectoryPath);
        _canonicalPath = TestBlocks.CanonicalPath(CacheDirectoryPath, new VolumeKey('T'), VolumeSerial);
    }

    [TestCleanup]
    public void Cleanup() => EnumerationWalkLimit.Hooks.ResetToDefaults();

    FileIndexOptions Options(MftBlockProducer producer, ConcurrentQueue<string> diagnostics, bool cacheOnly = false) =>
        Fixture.Options(volumeSerial: VolumeSerial, producer: ProducerSelection.MftOnly, cacheMode: cacheOnly ? CacheMode.ExistingOnly : CacheMode.Persistent) with
        {
            MftSource = new MftIndexSource(producer),
            Diagnostics = diagnostics.Enqueue
        };

    /// <summary>Leaves a half-written canonical file behind, as a producer killed mid-scan would.</summary>
    static void WritePartialFile(MftBlockProduceRequest request) =>
        File.WriteAllBytes(request.BlockPath, [1, 2, 3]);

    static MftBlockProduceResult CompleteBlock(MftBlockProduceRequest request)
    {
        SeededBlocks.Write(request.BlockPath, request.VolumeSerial, journalIdentifier: 7, nextUsn: 4096, moment: SeededBlocks.SeededMoment, store: request.Store);
        return new MftBlockProduceResult(BlockFile.Open(request.Store, request.BlockPath, request.VolumeSerial, out _)!, 0);
    }

    void AssertPartialDeleteLogged(ConcurrentQueue<string> diagnostics)
    {
        var line = diagnostics.SingleOrDefault(entry => entry.Contains(_canonicalPath) && entry.Contains("partial"));
        Assert.IsNotNull(line, $"the partial block's delete is reported with its path and reason. {DescribeCanonicalBlock(diagnostics)}");
        Assert.IsTrue(line.StartsWith("Deleted block file", StringComparison.Ordinal), line);
    }

    string DescribeCanonicalBlock(ConcurrentQueue<string> diagnostics)
    {
        using var block = BlockFile.Open(_canonicalPath, VolumeSerial, out var validation);
        return $"Canonical path: {_canonicalPath}; exists: {CacheStore.Exists(_canonicalPath)}; " +
               $"complete: {block is not null}; validation: {validation}. Diagnostics: " +
               string.Join(Environment.NewLine, diagnostics);
    }

    [TestMethod]
    public async Task OpenAsync_EnumerationScanCancelledMidScan_DeletesThePartialCanonicalBlock()
    {
        MemoryTree.AddDirectory(Path.Combine(TreeRoot, "Documents"));
        MemoryTree.AddFile(Path.Combine(TreeRoot, "Documents", "readme.md"), length: 5);
        using var cancellation = new CancellationTokenSource();
        var diagnostics = new ConcurrentQueue<string>();
        var producerCancellation = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        EnumerationWalkLimit.Hooks._directoryEntered = (_, _, token) => producerCancellation.TrySetResult(token);
        var options = Fixture.WithTree(new FileIndexOptions
        {

            CacheDirectory = CacheDirectoryPath,
            BlockStore = CacheStore,
            ScanProgress = new CancelingProgress(cancellation, producerCancellation.Task, TestContext.CancellationToken),
            Diagnostics = diagnostics.Enqueue
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), TreeRoot, VolumeSerial, ProducerKind.Enumeration)));

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => FileIndex.OpenAsync(options, cancellation.Token));

        Assert.IsFalse(CacheStore.Exists(_canonicalPath), $"the cancelled cold scan leaves no partial canonical block. {DescribeCanonicalBlock(diagnostics)}");
        AssertPartialDeleteLogged(diagnostics);
    }

    [TestMethod]
    public async Task OpenAsync_MftProducerCancelled_DeletesThePartialCanonicalBlock()
    {
        var diagnostics = new ConcurrentQueue<string>();
        var options = Options((request, _) =>
        {
            WritePartialFile(request);
            throw new OperationCanceledException();
        }, diagnostics);

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => FileIndex.OpenAsync(options, Token));

        Assert.IsFalse(CacheStore.Exists(_canonicalPath));
        AssertPartialDeleteLogged(diagnostics);
    }

    [TestMethod]
    public async Task OpenAsync_MftProducerFails_DeletesThePartialCanonicalBlockAndKeepsTheFailure()
    {
        var diagnostics = new ConcurrentQueue<string>();
        var options = Options((request, _) =>
        {
            WritePartialFile(request);
            throw new IOException("the producer lost the volume");
        }, diagnostics);

        await using var index = await FileIndex.OpenAsync(options, Token);

        var root = index.Status;
        Assert.AreEqual(RootState.Failed, root.State);
        Assert.AreEqual("the producer lost the volume", root.Failure?.Message);
        Assert.IsFalse(CacheStore.Exists(_canonicalPath));
        AssertPartialDeleteLogged(diagnostics);
    }

    [TestMethod]
    public async Task OpenAsync_MftProducerFailsBeforeCreatingAFile_LogsNoDelete()
    {
        var diagnostics = new ConcurrentQueue<string>();
        var options = Options((_, _) => throw new IOException("nothing was written"), diagnostics);

        await using var index = await FileIndex.OpenAsync(options, Token);

        Assert.AreEqual(RootState.Failed, index.Status.State);
        Assert.AreEqual(0, diagnostics.Count(entry => entry.Contains(_canonicalPath)),
            "no file existed, so no delete is reported");
    }

    [TestMethod]
    public async Task OpenAsync_PartialCanonicalBlockThatCannotBeDeleted_ReportsItAndKeepsTheOriginalFailure()
    {
        var diagnostics = new ConcurrentQueue<string>();
        var options = Options((request, _) =>
        {
            // File.Delete refuses a directory on every platform, standing in for a locked file.
            Directory.CreateDirectory(request.BlockPath);
            throw new IOException("the producer lost the volume");
        }, diagnostics);

        await using var index = await FileIndex.OpenAsync(options, Token);

        Assert.AreEqual("the producer lost the volume", index.Status.Failure?.Message);
        var line = diagnostics.SingleOrDefault(entry => entry.Contains(_canonicalPath));
        Assert.IsNotNull(line, "the failed delete is reported through Diagnostics");
        Assert.IsTrue(line.StartsWith("Could not delete block file", StringComparison.Ordinal), line);
    }

    [TestMethod]
    public async Task RescanAsync_OfABlocklessRootWhoseProducerFails_DeletesThePartialCanonicalBlock()
    {
        var diagnostics = new ConcurrentQueue<string>();
        var options = Options((request, _) =>
        {
            WritePartialFile(request);
            throw new IOException("the producer lost the volume");
        }, diagnostics, cacheOnly: true);
        await using var index = await FileIndex.OpenAsync(options, Token);
        Assert.AreEqual(RootState.Failed, index.Status.State);

        await RootResultAssertions.FailureAsync<InvalidOperationException>(() => index.RescanAsync(Token));

        Assert.IsFalse(CacheStore.Exists(_canonicalPath));
        AssertPartialDeleteLogged(diagnostics);
    }

    [TestMethod]
    public async Task RescanAsync_OfABlocklessRootCancelled_DeletesThePartialCanonicalBlock()
    {
        var diagnostics = new ConcurrentQueue<string>();
        var options = Options((request, _) =>
        {
            WritePartialFile(request);
            throw new OperationCanceledException();
        }, diagnostics, cacheOnly: true);
        await using var index = await FileIndex.OpenAsync(options, Token);

        await RootResultAssertions.FailureAsync<OperationCanceledException>(() => index.RescanAsync(Token));

        Assert.IsFalse(CacheStore.Exists(_canonicalPath));
        AssertPartialDeleteLogged(diagnostics);
    }

    [TestMethod]
    public async Task RescanAsync_CancelledOverAPublishedBlock_KeepsThePreviousBlockAndItsFile()
    {
        var diagnostics = new ConcurrentQueue<string>();
        var scans = 0;
        var options = Options((request, _) =>
        {
            if (++scans == 1)
            {
                return Task.FromResult(CompleteBlock(request));
            }

            WritePartialFile(request);
            throw new OperationCanceledException();
        }, diagnostics);
        await using var index = await FileIndex.OpenAsync(options, Token);
        var rowCount = index.HeaderOf().RowCount;

        await RootResultAssertions.FailureAsync<OperationCanceledException>(() => index.RescanAsync(Token));

        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.AreEqual(rowCount, index.HeaderOf().RowCount);
        Assert.IsGreaterThan(3, new FileInfo(_canonicalPath).Length,
            "the slot holds the complete previous block, not the partial replacement");
        Assert.IsEmpty(CacheFiles("*.retired-*"));
    }

    /// <summary>
    ///     Opens, then rescans with a producer that sabotages the canonical slot and is cancelled, so the
    ///     rescan's undo of its rename-aside cannot finish. Returns the rescan's diagnostics lines.
    /// </summary>
    async Task<ConcurrentQueue<string>> RescanWhoseRestoreFailsAsync(Action<MftBlockProduceRequest> sabotage,
        Func<FileIndex, Task> assertWhileOpen)
    {
        var diagnostics = new ConcurrentQueue<string>();
        var scans = 0;
        var options = Options((request, _) =>
        {
            if (++scans == 1)
            {
                return Task.FromResult(CompleteBlock(request));
            }

            sabotage(request);
            throw new OperationCanceledException();
        }, diagnostics);
        await using var index = await FileIndex.OpenAsync(options, Token);
        await RootResultAssertions.FailureAsync<OperationCanceledException>(() => index.RescanAsync(Token));
        await assertWhileOpen(index);
        return diagnostics;
    }

    [TestMethod]
    public async Task RescanAsync_CancelledWhenTheRetiredFileCannotBeMovedBack_ReportsItAndKeepsTheRetiredFileOwned()
    {
        var retiredWhileOpen = new System.Runtime.CompilerServices.StrongBox<int>();
        var diagnostics = await RescanWhoseRestoreFailsAsync(
            // File.Move refuses a directory at the destination, standing in for a refused rename.
            request => Directory.CreateDirectory(request.BlockPath),
            index =>
            {
                Assert.AreEqual(RootState.Ready, index.Status.State);
                retiredWhileOpen.Value = CacheFiles("*.retired-*").Length;
                return Task.CompletedTask;
            });

        var line = diagnostics.SingleOrDefault(entry => entry.Contains("Could not restore"));
        Assert.IsNotNull(line, $"the failed move back is reported. {string.Join(Environment.NewLine, diagnostics)}");
        Assert.IsTrue(line.Contains(_canonicalPath), line);
        var released = diagnostics.SingleOrDefault(entry =>
            entry.Contains("renamed-aside block file removed after its block was released", StringComparison.Ordinal));
        Assert.IsNotNull(released, $"releasing the block removes the retired file without claiming a rescan completed. {string.Join(Environment.NewLine, diagnostics)}");
        Assert.DoesNotContain(entry => entry.Contains("superseded by a completed rescan", StringComparison.Ordinal), diagnostics);
        Assert.AreEqual(1, retiredWhileOpen.Value, "the only complete copy is still on disk while its block is mapped");
        Assert.IsEmpty(CacheFiles("*.retired-*"),
            "the retired file stays scheduled for deletion, so releasing its block removes it and nothing is orphaned");
    }

    [TestMethod]
    public async Task RescanAsync_CancelledWhenTheRetiredFileCannotBeChecked_ReportsItWithoutDeletingCanonicalOrClearingScheduledDelete()
    {
        string? hiddenPath = null;
        string? retiredPath = null;
        var diagnostics = await RescanWhoseRestoreFailsAsync(
            request =>
            {
                WritePartialFile(request);
                retiredPath = CacheFiles("*.retired-*").Single();
                hiddenPath = retiredPath + ".hidden";
                File.Move(retiredPath, hiddenPath);
            },
            index =>
            {
                Assert.AreEqual(RootState.Ready, index.Status.State);
                // Put the retired file back after the failed restore, before index disposal runs release.
                File.Move(hiddenPath!, retiredPath!);
                return Task.CompletedTask;
            });

        var line = diagnostics.SingleOrDefault(entry =>
            entry.Contains("Could not restore block file", StringComparison.Ordinal) &&
            entry.Contains("checking the renamed-aside file", StringComparison.Ordinal));
        Assert.IsNotNull(line, $"the failed source check is reported. {string.Join(Environment.NewLine, diagnostics)}");
        Assert.IsTrue(CacheStore.Exists(_canonicalPath),
            "the canonical slot is not deleted before checking the renamed-aside source");
        Assert.DoesNotContain(entry => entry.Contains($"Deleted block file '{_canonicalPath}':", StringComparison.Ordinal),
            diagnostics);
        Assert.IsEmpty(CacheFiles("*.retired-*"),
            "the scheduled delete stayed armed, so releasing the block cleaned up the retired file once accessible");
    }

    [TestMethod]
    public async Task RescanAsync_CancelledWhenThePartialReplacementCannotBeDeleted_ReportsItAndKeepsTheRetiredFileOwned()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Deleting a file held with FileShare.None is a Windows sharing-violation case.");
        }

        FileStream? holder = null;
        try
        {
            var diagnostics = await RescanWhoseRestoreFailsAsync(
                // An open handle with no sharing makes File.Delete fail on Windows, like antivirus holding the file.
                // aislop-ignore-next-line dotnet/IDISP001 -- held in holder, which the finally disposes
                request => holder = new FileStream(request.BlockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None),
                _ => Task.CompletedTask);

            Assert.IsNotNull(diagnostics.SingleOrDefault(entry =>
                    entry.Contains("Could not restore block file") && entry.Contains("deleting the partial replacement") && entry.Contains(_canonicalPath)),
                $"the failed delete is reported. {string.Join(Environment.NewLine, diagnostics)}");
            Assert.IsEmpty(CacheFiles("*.retired-*"),
                "the retired file stays scheduled for deletion, so releasing its block removes it and nothing is orphaned");
        }
        finally
        {
            if (holder is not null)
            {
                await holder.DisposeAsync();
            }

        }
    }

    [TestMethod]
    public async Task OpenAsync_FailedScanWithoutDiagnostics_StillDeletesOrToleratesThePartialBlock()
    {
        var deletable = new System.Runtime.CompilerServices.StrongBox<bool>(true);
        var options = Options((request, _) =>
        {
            if (deletable.Value)
            {
                WritePartialFile(request);
            }
            else
            {
                Directory.CreateDirectory(request.BlockPath);
            }

            throw new IOException("the producer lost the volume");
        }, new()) with
        { Diagnostics = null };

        await using (var index = await FileIndex.OpenAsync(options, Token))
        {
            Assert.AreEqual(RootState.Failed, index.Status.State);
        }

        Assert.IsFalse(CacheStore.Exists(_canonicalPath));

        deletable.Value = false;
        await using var second = await FileIndex.OpenAsync(options, Token);
        Assert.AreEqual("the producer lost the volume", second.Status.Failure?.Message,
            "a delete that fails with no Diagnostics callback still leaves the scan's failure intact");
    }

    [TestMethod]
    public async Task OpenAsync_ThrowingDiagnosticsAfterASuccessfulDelete_KeepsTheProducersFailure()
    {
        var options = Options((request, _) =>
        {
            WritePartialFile(request);
            throw new IOException("the producer lost the volume");
        }, new()) with
        { Diagnostics = _ => throw new IOException("the log destination closed") };

        await using var index = await FileIndex.OpenAsync(options, Token);

        Assert.AreEqual("the producer lost the volume", index.Status.Failure?.Message);
        Assert.IsFalse(CacheStore.Exists(_canonicalPath));
    }

    [TestMethod]
    public async Task OpenAsync_ThrowingDiagnosticsAfterAFailedDelete_KeepsTheProducersCancellation()
    {
        var options = Options((request, _) =>
        {
            Directory.CreateDirectory(request.BlockPath);
            throw new OperationCanceledException();
        }, new()) with
        { Diagnostics = _ => throw new InvalidOperationException("the log destination closed") };

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => FileIndex.OpenAsync(options, Token));
    }

    /// <summary>
    ///     Seeds a complete cached block, then opens again with a journal that no longer holds its
    ///     checkpoint so the block is rejected without being deleted and the scan's producer runs
    ///     over the still-present file. Returns the seeded bytes.
    /// </summary>
    async Task<byte[]> OpenOverUnresumableCacheAsync(Func<MftBlockProduceRequest, Exception> scanFailure,
        ConcurrentQueue<string> diagnostics, Func<Task<FileIndex>, Task> assertOutcome)
    {
        var failTheScan = new System.Runtime.CompilerServices.StrongBox<bool>(false);
        var options = Options((request, _) => failTheScan.Value
            ? throw scanFailure(request)
            : Task.FromResult(CompleteBlock(request)), diagnostics);
        using (JournalIsolation.OverrideJournalWindow(
                   _ => new SyntheticJournalWindow(7, 0, 4096, 64, 128L * 1024 * 1024)))
        {
            await using var seeded = await FileIndex.OpenAsync(options, Token);
        }

        var seededBytes = await File.ReadAllBytesAsync(_canonicalPath, Token);
        failTheScan.Value = true;
        using (JournalIsolation.OverrideJournalWindow(
                   _ => new SyntheticJournalWindow(7, 10_000, 20_000, 64, 128L * 1024 * 1024)))
        {
            await assertOutcome(FileIndex.OpenAsync(options, Token));
        }

        return seededBytes;
    }

    [TestMethod]
    public async Task OpenAsync_UnresumableCachedBlockAndAProducerThatFailsBeforeWriting_KeepsTheCachedFile()
    {
        var diagnostics = new ConcurrentQueue<string>();
        var seededBytes = await OpenOverUnresumableCacheAsync(_ => new IOException("the broker could not connect"),
            diagnostics, async opening =>
            {
                await using var index = await opening;
                Assert.AreEqual(RootState.Failed, index.Status.State);
            });

        Assert.AreSequenceEqual(seededBytes, await File.ReadAllBytesAsync(_canonicalPath, Token), "a scan that never wrote leaves the cached block it did not touch");
        Assert.AreEqual(0, diagnostics.Count(entry => entry.Contains("partial")));
    }

    [TestMethod]
    public async Task OpenAsync_UnresumableCachedBlockOverwrittenThenTheProducerFails_DeletesThePartialReplacement()
    {
        var diagnostics = new ConcurrentQueue<string>();
        await OpenOverUnresumableCacheAsync(request =>
            {
                WritePartialFile(request);
                return new IOException("the scan failed after truncating the cache");
            }, diagnostics, async opening =>
            {
                await using var index = await opening;
                Assert.AreEqual(RootState.Failed, index.Status.State);
            });

        Assert.IsFalse(CacheStore.Exists(_canonicalPath), "the failed scan's partial replacement is deleted");
        AssertPartialDeleteLogged(diagnostics);
    }

    [TestMethod]
    public async Task OpenAsync_UnresumableCachedBlockOverwrittenThenTheProducerIsCancelled_DeletesThePartialReplacement()
    {
        var diagnostics = new ConcurrentQueue<string>();
        await OpenOverUnresumableCacheAsync(request =>
            {
                WritePartialFile(request);
                return new OperationCanceledException();
            }, diagnostics,
            opening => Assert.ThrowsExactlyAsync<OperationCanceledException>(() => opening));

        Assert.IsFalse(CacheStore.Exists(_canonicalPath), "the cancelled scan's partial replacement is deleted");
        AssertPartialDeleteLogged(diagnostics);
    }

    sealed class CancelingProgress(CancellationTokenSource cancellation, Task<CancellationToken> producerCancellation,
        CancellationToken testToken)
        : IProgress<IndexScanProgress>
    {
        public void Report(IndexScanProgress value)
        {
            if (value.Phase != IndexScanPhase.Enumerating)
            {
                return;
            }

            // Caller cancellation only stops the view's wait. Keep production here until
            // last-detach teardown cancels its separate token, before it can complete the block.
            TestGate.WaitSynchronously(producerCancellation, testToken);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = producerCancellation.GetAwaiter().GetResult().Register(() => stopped.TrySetResult());
            cancellation.Cancel();
            TestGate.WaitSynchronously(stopped.Task, testToken);
        }
    }
}
