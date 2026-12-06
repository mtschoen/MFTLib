using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     What <see cref="FileIndex.Status" /> reports: online and offline states, an offline
///     root's rescan contract, and <see cref="RootBlockStatus.AccessDeniedSubtreeCount" />
///     reflecting the most recent scan.
/// </summary>
[TestClass]
public sealed class FileIndexRootStatusTests : IndexTreeTestBase
{
    public TestContext TestContext { get; set; } = null!;

    FileIndexOptions Options(IProgress<IndexScanProgress>? progress = null) =>
        Fixture.Options() with
        {
            ScanProgress = progress
        };

    [TestMethod]
    [DataRow(0xFEDC_BA98_89AB_CDEFul)]
    [DataRow(0ul)]
    public async Task Status_ReportsResolvedVolumeSerialOrNull(ulong serial)
    {
        await using var index = await FileIndex.OpenAsync(
            Fixture.Options(volumeSerial: serial), TestContext.CancellationToken);

        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.AreEqual(serial == 0 ? null : serial, index.Status.VolumeSerial);
        Assert.AreEqual(new VolumeKey('T'), index.Status.Volume);
    }

    [TestMethod]
    [DataRow(0xFEDC_BA98_89AB_CDEFul)]
    [DataRow(0ul)]
    public async Task Status_FailedWithoutABlock_ReportsResolvedVolumeSerialOrNull(ulong serial)
    {
        await using var index = await FileIndex.OpenAsync(
            Fixture.Options(volumeSerial: serial, cacheMode: CacheMode.ExistingOnly), TestContext.CancellationToken);

        Assert.AreEqual(RootState.Failed, index.Status.State);
        Assert.AreEqual(serial == 0 ? null : serial, index.Status.VolumeSerial);
        Assert.AreEqual(new VolumeKey('T'), index.Status.Volume);
    }

    [TestMethod]
    public async Task Status_ReportsOfflineWhenRootDirectoryIsAbsent()
    {
        var options = new FileIndexOptions
        {

            CacheDirectory = CacheDirectoryPath
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('Z'), Path.Combine(TreeRoot, "absent"), 1, ProducerKind.Enumeration));

        await using var index = await FileIndex.OpenAsync(options, CancellationToken.None);

        Assert.AreEqual(new VolumeKey('Z'), index.Status.Root);
        Assert.AreEqual(RootState.Offline, index.Status.State);
        Assert.IsNull(index.Status.VolumeSerial);
        Assert.IsNull(index.Status.Volume, "a blockless root absent at open never reached selection, so it reports no volume");
        Assert.IsNull(index.Status.Block);
        Assert.AreEqual(WatchState.NotStarted, index.Status.Watch.State);
        Assert.IsFalse(index.Status.Watch.IsSupported);
        Assert.IsNull(index.Status.Failure);
    }

    [TestMethod]
    public async Task RootStatus_ReportsLiveRowCountFromTheHeader()
    {
        Directory.Delete(Path.Combine(TreeRoot, "Documents"), recursive: true);
        await File.WriteAllTextAsync(Path.Combine(TreeRoot, "one.txt"), "1",
            TestContext.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(TreeRoot, "two.txt"), "2",
            TestContext.CancellationToken);
        await using var index = await FileIndex.OpenAsync(new FileIndexOptions
        {

            CacheDirectory = CacheDirectoryPath
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), TreeRoot, 4242, ProducerKind.Enumeration)), TestContext.CancellationToken);

        var status = index.Status;
        Assert.AreEqual(3u, status.Block!.LiveRowCount);
        Assert.IsLessThanOrEqualTo(index.HeaderOf().RowCount, status.Block.LiveRowCount);
        Assert.IsNull(status.Failure);
    }

    [TestMethod]
    public async Task RootStatus_ReportsLiveFileCountFromTheHeaderAfterAWalkAndAWarmStart()
    {
        Directory.Delete(Path.Combine(TreeRoot, "Documents"), recursive: true);
        var nested = Path.Combine(TreeRoot, "nested");
        Directory.CreateDirectory(nested);
        Directory.CreateDirectory(Path.Combine(TreeRoot, "empty"));
        await File.WriteAllTextAsync(Path.Combine(TreeRoot, "one.txt"), "1", TestContext.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(nested, "two.txt"), "2", TestContext.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(nested, "three.txt"), "3", TestContext.CancellationToken);
        var options = new FileIndexOptions
        {
            CacheDirectory = CacheDirectoryPath
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), TreeRoot, 4242, ProducerKind.Enumeration));

        await using (var walked = await FileIndex.OpenAsync(options, TestContext.CancellationToken))
        {
            var block = walked.Status.Block!;
            Assert.AreEqual(BlockOrigin.ProducedByScan, block.Origin);
            Assert.AreEqual(6u, block.LiveRowCount);
            Assert.AreEqual(3u, block.LiveFileCount);
            Assert.AreEqual(LiveFileCountTests.CountLiveFiles(walked.CurrentBlock!.Block), block.LiveFileCount);
        }

        await using var warm = await FileIndex.OpenAsync(options, TestContext.CancellationToken);
        Assert.AreEqual(BlockOrigin.WarmStartedFromCache, warm.Status.Block!.Origin);
        Assert.AreEqual(3u, warm.Status.Block.LiveFileCount);
    }

    [TestMethod]
    public async Task RescanAsync_OfflineRoot_ReportsFailureBecauseItHasNoBlock()
    {
        var options = new FileIndexOptions
        {

            CacheDirectory = CacheDirectoryPath
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('Z'), Path.Combine(TreeRoot, "absent"), 1, ProducerKind.Enumeration));

        await using var index = await FileIndex.OpenAsync(options, CancellationToken.None);

        var exception = await RootResultAssertions.FailureAsync<ArgumentException>(
            () => index.RescanAsync(CancellationToken.None));
        Assert.Contains("has no block", exception.Message);
    }

    /// <summary>
    ///     Deletes <paramref name="directoryToDelete" /> the moment progress reports the walk
    ///     just finished <paramref name="triggerDirectory" />, which is exactly the point between
    ///     that directory being enumerated (queuing its child for a later pass) and the child
    ///     actually being dequeued and opened. Deterministic and admin-free: it provokes a real
    ///     DirectoryNotFoundException from the production access-denied handling path without
    ///     touching an ACL.
    /// </summary>
    sealed class DeleteSubtreeOnReport(string triggerDirectory, string directoryToDelete)
        : IProgress<IndexScanProgress>
    {
        public void Report(IndexScanProgress value)
        {
            // A rescan reuses the same FileIndexOptions.ScanProgress instance as the original open,
            // so this must be a no-op on any pass where the directory is not there yet to delete.
            if (value.CurrentDirectory == triggerDirectory && Directory.Exists(directoryToDelete))
            {
                Directory.Delete(directoryToDelete, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task OpenAsync_ASubtreeVanishesMidScan_CountsItAndSurfacesOnRootStatus()
    {
        var documentsPath = Path.Combine(TreeRoot, "Documents");
        var vanishingPath = Path.Combine(documentsPath, "Vanishing");
        Directory.CreateDirectory(vanishingPath);
        await File.WriteAllTextAsync(Path.Combine(vanishingPath, "inner.txt"), "gone soon", TestContext.CancellationToken);

        var options = Options(progress: new DeleteSubtreeOnReport(documentsPath, vanishingPath));
        await using var index = await FileIndex.OpenAsync(options, CancellationToken.None);

        Assert.AreEqual(1, index.Status.Block!.AccessDeniedSubtreeCount);
        Assert.AreEqual(0, index.Status.Block!.SkippedRecordCount);
    }

    [TestMethod]
    public async Task OpenAsync_WarmStart_ReportsTheAccessDeniedCountOfTheScanThatBuiltTheBlock()
    {
        var documentsPath = Path.Combine(TreeRoot, "Documents");
        var vanishingPath = Path.Combine(documentsPath, "Vanishing");
        Directory.CreateDirectory(vanishingPath);
        await File.WriteAllTextAsync(Path.Combine(vanishingPath, "inner.txt"), "gone soon", TestContext.CancellationToken);
        await using (var scanned = await FileIndex.OpenAsync(
            Options(progress: new DeleteSubtreeOnReport(documentsPath, vanishingPath)), CancellationToken.None))
        {
            Assert.AreEqual(1, scanned.Status.Block!.AccessDeniedSubtreeCount);
        }

        await using var warm = await FileIndex.OpenAsync(Options(), CancellationToken.None);

        Assert.AreEqual(BlockOrigin.WarmStartedFromCache, warm.Status.Block!.Origin);
        Assert.AreEqual(1, warm.Status.Block!.AccessDeniedSubtreeCount);
    }

    [TestMethod]
    public async Task RescanAsync_ASubtreeVanishesMidScan_UpdatesTheAccessDeniedCountOnRootStatus()
    {
        var documentsPath = Path.Combine(TreeRoot, "Documents");
        var vanishingPath = Path.Combine(documentsPath, "Vanishing");
        var progress = new DeleteSubtreeOnReport(documentsPath, vanishingPath);

        await using var index = await FileIndex.OpenAsync(Options(progress: progress), CancellationToken.None);
        Assert.AreEqual(0, index.Status.Block!.AccessDeniedSubtreeCount);
        Assert.AreEqual(0, index.Status.Block!.SkippedRecordCount);

        Directory.CreateDirectory(vanishingPath);
        await File.WriteAllTextAsync(Path.Combine(vanishingPath, "inner.txt"), "gone soon", TestContext.CancellationToken);
        await index.RescanAsync(CancellationToken.None);

        Assert.AreEqual(1, index.Status.Block!.AccessDeniedSubtreeCount);
        Assert.AreEqual(0, index.Status.Block!.SkippedRecordCount);
    }

    /// <summary>
    ///     A read of <see cref="FileIndex.Status" /> that a disposal overtakes before the read
    ///     takes the index's state lock reports the disposal, not a root the disposal already
    ///     unpublished.
    /// </summary>
    [TestMethod]
    public async Task Status_DisposalCompletesBeforeTheReadTakesTheStateLock_ThrowsObjectDisposed()
    {
        var index = await FileIndex.OpenAsync(Options(), TestContext.CancellationToken)
            .WaitAsync(HangGuard * 3, TestContext.CancellationToken);
        var disposals = 0;
        index.Hooks.RootsReadBeforeLock = () =>
        {
            if (Interlocked.Increment(ref disposals) == 1)
            {
                index.DisposeAsync().AsTask().WaitAsync(HangGuard, TestContext.CancellationToken).GetAwaiter().GetResult();
            }
        };

        Assert.ThrowsExactly<ObjectDisposedException>(() => index.Status);
        Assert.AreEqual(1, disposals);
    }
}
