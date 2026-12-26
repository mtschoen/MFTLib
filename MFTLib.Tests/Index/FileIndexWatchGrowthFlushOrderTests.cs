using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.WatchGrowthFixture;

namespace MFTLib.Tests.Index;

/// <summary>
///     MFTLib issue 1660: a grown block is published before it is flushed, so its file stays incomplete in the canonical
///     slot until the background flush has written everything else. A growth that a disposal ends after the renames
///     completes the file before it unmaps it.
/// </summary>
[TestClass]
public sealed class FileIndexWatchGrowthFlushOrderTests : IndexTreeTestBase
{
    protected override bool UsesMemoryTree => true;

    // Only a store that persists its blocks flushes them.
    protected override bool UsesDiskCache => true;

    protected override bool SeedDocuments => false;

    public TestContext TestContext { get; set; } = null!;

    Task<WatchGrowthFixture> OpenAsync(string cacheDirectory) =>
        WatchGrowthFixture.OpenAsync(cacheDirectory, TreeRoot, UniqueVolumeSerial, directorySource: MemoryTree,
            cancellationToken: TestContext.CancellationToken);

    [TestMethod]
    public async Task AGrownBlock_IsFlushedWithTheFlagClearAndThenMarkedComplete()
    {
        await using var fixture = await OpenAsync(CacheDirectoryPath);
        var index = fixture.Index;
        FlushRecorder? recorder = null;
        var completeAtPublication = true;
        index.Hooks.WatchGrowthStepReached = (step, _) =>
        {
            if (step == FileIndex.WatchGrowthStep.Published)
            {
                var replacement = index.CurrentBlock!.Block;
                completeAtPublication = replacement.Header.IsComplete;
                recorder = FlushRecorder.Attach(replacement);
            }
        };

        await fixture.GrowAsync();
        await index.GrowthFlushForTest().WaitAsync(TestContext.CancellationToken);

        Assert.IsFalse(completeAtPublication, "the canonical file claimed to be complete before its flush");
        Assert.AreSequenceEqual(
            [
                new FlushRecorder.Flush(0, fixture.Block.Length, false), FlushRecorder.Flush.OfFile(flagSet: false),
                FlushRecorder.Flush.OfCompleteHeader
            ], recorder!.Flushes);
        Assert.IsTrue(fixture.Block.Header.IsComplete);
    }

    [TestMethod]
    public async Task AGrowthADisposalEndsBeforePublication_LeavesACompleteFile()
    {
        await using (var fixture = await OpenAsync(CacheDirectoryPath))
        {
            Task? disposal = null;
            var index = fixture.Index;
            index.Hooks.WatchGrowthStepReached = (step, cancellationToken) =>
            {
                if (step == FileIndex.WatchGrowthStep.RenamedIntoPlace)
                {
                    disposal = index.DisposeAsync().AsTask();
                    // the disposal reached the growth
                    cancellationToken.WaitHandle.WaitOne();
                }
            };

            try
            {
                await fixture.ApplyAsync(5000, Create(100, "far.txt", 4200));
            }
            catch (Exception exception) when (exception is ObjectDisposedException or OperationCanceledException)
            {
                // The disposal ended the batch.
            }

            await disposal!.WaitAsync(TestContext.CancellationToken);
        }

        await using var reopened = await OpenAsync(CacheDirectoryPath);
        Assert.AreEqual(BlockOrigin.WarmStartedFromCache, reopened.Index.Status.Block!.Origin);
        Assert.AreEqual(4200L, reopened.Block.Header.UsnNextUsn);
    }

    /// <summary>The slot as a kill or a power loss leaves it while the flush runs, and once it has ended.</summary>
    [TestMethod]
    public async Task ACrashDuringTheFlush_LeavesARejectedFile_AndOneAfterItAWarmStart()
    {
        using var crashed = new TempDirectory("mftlib-growth-flush-crash");
        var during = Path.Combine(crashed.Path, "during");
        var after = Path.Combine(crashed.Path, "after");
        var flushGate = new TestGate();
        await using (var fixture = await OpenAsync(CacheDirectoryPath))
        {
            var index = fixture.Index;
            // Held so that no collection deletes the renamed-aside file while a snapshot copies it.
            var retired = fixture.RootBlock.Mapped.Current;
            index.Hooks.WatchGrowthStepReached = (step, _) =>
            {
                if (step == FileIndex.WatchGrowthStep.Published)
                {
                    var hooks = index.CurrentBlock!.Block.Hooks;
                    hooks._flushViewRange = (_, _) => Hold();
                    hooks._synchronizeViewRange = (_, _, _) => Hold();
                }
            };

            try
            {
                await fixture.GrowAsync();
                await flushGate.Entered.WaitAsync(TestContext.CancellationToken);
                SnapshotCacheTo(CacheDirectoryPath, during);
            }
            finally
            {
                flushGate.Release();
            }

            await index.GrowthFlushForTest().WaitAsync(TestContext.CancellationToken);
            SnapshotCacheTo(CacheDirectoryPath, after);
            GC.KeepAlive(retired);
        }

        using (var rejected = BlockFile.Open(CanonicalPathIn(during, UniqueVolumeSerial), UniqueVolumeSerial, out var validation))
        {
            Assert.IsNull(rejected);
            Assert.AreEqual(BlockValidationResult.Incomplete, validation);
        }

        await using var rescanned = await OpenAsync(during);
        Assert.AreEqual(BlockOrigin.ProducedByScan, rescanned.Index.Status.Block!.Origin);
        await using var warm = await OpenAsync(after);
        Assert.AreEqual(BlockOrigin.WarmStartedFromCache, warm.Index.Status.Block!.Origin);
        Assert.IsNotNull(warm.Index.Find(Path.Combine(TreeRoot, "far-64.txt"), TestContext.CancellationToken));

        int Hold()
        {
            flushGate.MarkEntered();
            flushGate.WaitForRelease(TestContext.CancellationToken);
            return 0;
        }
    }
}
