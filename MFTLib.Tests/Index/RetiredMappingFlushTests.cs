using System.Collections.Concurrent;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     MFTLib issue 1638: the disk writes around a retired mapping. The background flush of a grown block holds the block's
///     mapping, so a later growth never leaves the finalizer thread waiting for it, and a block whose file is about to be
///     deleted is unmapped without being written out.
/// </summary>
[TestClass]
public sealed class RetiredMappingFlushTests : IndexTreeTestBase
{
    protected override bool UsesMemoryTree => true;

    // Only a store that persists its blocks flushes them.
    protected override bool UsesDiskCache => true;

    protected override bool SeedDocuments => false;

    public TestContext TestContext { get; set; } = null!;

    Task<WatchGrowthFixture> OpenAsync() =>
        WatchGrowthFixture.OpenAsync(CacheDirectoryPath, TreeRoot, UniqueVolumeSerial, store: CacheStore,
            directorySource: MemoryTree, cancellationToken: TestContext.CancellationToken);

    /// <summary>Records whether each release of the current block's view flushes it first.</summary>
    static ConcurrentQueue<bool> RecordViewReleases(WatchGrowthFixture fixture)
    {
        var flushes = new ConcurrentQueue<bool>();
        fixture.Block.Hooks._viewReleased = flushes.Enqueue;
        return flushes;
    }

    [TestMethod]
    public async Task ARetiredBlockWhoseFileIsDeleted_IsUnmappedWithoutAFlush()
    {
        await using var fixture = await OpenAsync();
        var flushes = RecordViewReleases(fixture);
        await fixture.GrowAsync();

        Finalization.CollectAndFinalize();

        CollectionAssert.AreEqual(new[] { false }, flushes);
        Assert.IsEmpty(CacheFiles("*.retired-*"));
    }

    [TestMethod]
    public async Task ABlockARescanRenamedAside_IsUnmappedWithoutAFlush()
    {
        var fixture = await OpenAsync();
        try
        {
            var flushes = RecordViewReleases(fixture);
            await fixture.Index.RescanAsync(TestContext.CancellationToken);

            await fixture.DisposeAsync();

            CollectionAssert.AreEqual(new[] { false }, flushes);
            Assert.IsEmpty(CacheFiles("*.retired-*"));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task ASecondGrowthDuringTheFirstOnesFlush_NeverBlocksTheFinalizerThread()
    {
        await using var fixture = await OpenAsync();
        var flushGate = new TestGate();
        try
        {
            HoldTheNextGrowthsFlush(fixture, flushGate);
            await fixture.GrowAsync();
            await flushGate.Entered.WaitAsync(TestContext.CancellationToken);
            var flush = fixture.Index.GrowthFlushForTest();
            var flushing = fixture.CurrentRelease();
            var flushes = RecordViewReleases(fixture);
            var finalizerBlocked = SignalWhenADisposalWaits(fixture);

            await fixture.GrowAsync();
            var collected = Task.Run(Finalization.CollectAndFinalize, TestContext.CancellationToken);
            await Task.WhenAny(collected, finalizerBlocked);

            Assert.IsFalse(finalizerBlocked.IsCompleted, "the finalizer thread waited for the flush");
            await collected;
            Assert.IsFalse(flushing.IsReleaseStarted, "the flush did not hold the mapping it writes out");

            flushGate.Release();
            await flush.WaitAsync(TestContext.CancellationToken);
            Finalization.CollectAndFinalize();

            Assert.IsTrue(flushing.IsReleaseComplete, "the finished flush still held its mapping");
            CollectionAssert.AreEqual(new[] { false }, flushes);
            Assert.IsEmpty(CacheFiles("*.retired-*"));
        }
        finally
        {
            flushGate.Release();
            await fixture.Index.GrowthFlushForTest();
        }
    }

    void HoldTheNextGrowthsFlush(WatchGrowthFixture fixture, TestGate flushGate)
    {
        var cancellationToken = TestContext.CancellationToken;
        fixture.Index.Hooks.WatchGrowthStepReached = (step, _) =>
        {
            if (step != FileIndex.WatchGrowthStep.Published)
            {
                return;
            }

            fixture.Index.Hooks.WatchGrowthStepReached = null;
            var hooks = fixture.Block.Hooks;
            hooks._flushViewRange = (_, _) => Hold();
            hooks._synchronizeViewRange = (_, _, _) => Hold();
        };

        int Hold()
        {
            flushGate.MarkEntered();
            flushGate.WaitForRelease(cancellationToken);
            return 0;
        }
    }

    static Task SignalWhenADisposalWaits(WatchGrowthFixture fixture)
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Block.Hooks._disposeStarted = waits =>
        {
            if (waits)
            {
                waiting.TrySetResult();
            }
        };
        return waiting.Task;
    }
}
