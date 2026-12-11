using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A rescan whose scan produces no replacement leaves a root as its watch left it: a healthy
///     root keeps its running watch, a faulted root stays faulted with its fault, block and
///     checkpoint-loss report intact. The journal read is swapped out through
///     <c>JournalIsolation.OverrideJournalWindow</c>, a process-wide seam, hence
///     <see cref="DoNotParallelizeAttribute" />.
/// </summary>
[TestClass]
[DoNotParallelize]
public class FileIndexWatchFailedRescanTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    /// <summary>T's cursor has been trimmed out of its journal.</summary>
    static IDisposable LostCheckpointForT() =>
        JournalIsolation.OverrideJournalWindow(letter => letter == new VolumeKey('T')
            ? new SyntheticJournalWindow(WatchHarness.JournalIdentifier, FirstUsn: 5000, NextUsn: 8000,
                AllocationDelta: 64, MaximumSize: 128L * 1024 * 1024)
            : null);

    static void AssertStillFaulted(WatchHarness harness, RootStatus before, RootBlock original, int startCount)
    {
        var after = harness.RootFor('T');
        Assert.AreSame(original, harness.IndexFor('T').RootEntry(CancellationToken.None).RootBlock);
        Assert.AreEqual(before.Watch.FailureMessage, after.Watch.FailureMessage);
        Assert.AreEqual(WatchState.Faulted, after.Watch.State);
        Assert.AreEqual(before.Watch.CheckpointLoss, after.Watch.CheckpointLoss);
        Assert.HasCount(startCount, harness.Source.TargetsFor('T'), "the condemned cursor is never started again");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedRescan_PreservesFaultAndDoesNotRecover(bool thrownSwap)
    {
        using var journal = LostCheckpointForT();
        using var harness = new WatchHarness('T', 'U');
        harness.HoldEveryRecovery();
        await harness.IndexFor('T').StartWatchingAsync(Token);
        await harness.IndexFor('U').StartWatchingAsync(Token);
        harness.Source.WatchFor('T').FailVolume(new IOException("T lost its checkpoint"));
        var watchFault = await harness.WaitForFaultAsync(WatchFaultKind.Volume, 'T');

        var before = harness.RootFor('T');
        Assert.IsNotNull(before.Watch.CheckpointLoss);
        Assert.AreEqual(JournalCheckpointLossDetection.LiveWatch, before.Watch.CheckpointLoss.DetectedDuring);
        var original = harness.IndexFor('T').RootEntry(TestContext.CancellationToken).RootBlock;
        var startCount = harness.Source.TargetsFor('T').Count;
        Exception productionFailure = thrownSwap
            ? new OperationCanceledException("producer aborted before replacement")
            : new IOException("rescan producer failed");
        harness.FailNextProduction('T', productionFailure);
        var production = harness.HoldNextProduction('T');
        var rescan = harness.IndexFor('T').RescanAsync(Token);
        await production.Entered.WaitAsync(TestContext.CancellationToken);
        production.Release();
        if (thrownSwap)
        {
            var failure = await RootResultAssertions.FailureAsync<OperationCanceledException>(
                () => rescan.WaitAsync(TestContext.CancellationToken));
            Assert.AreSame(productionFailure, failure);
        }
        else
        {
            var failure = await RootResultAssertions.FailureAsync<InvalidOperationException>(
                () => rescan.WaitAsync(TestContext.CancellationToken));
            Assert.AreSame(productionFailure, failure.InnerException);
            Assert.AreEqual(productionFailure.Message, harness.RootFor('T').Failure?.Message);
        }

        AssertStillFaulted(harness, before, original, startCount);
        await harness.Source.WatchFor('U').Queue(WatchHarness.Batch(9, "sibling.txt", nextUsn: 900));
        Assert.AreEqual(900L, harness.IndexFor('U').RootEntry(TestContext.CancellationToken).RootBlock.Block.Header.UsnNextUsn);
        Assert.IsNull(harness.RootFor('U').Watch.FailureMessage);

        var stopFailure = await RootResultAssertions.FailureAsync<VolumeWatchFaultException>(
            () => harness.IndexFor('T').StopWatchingAsync(Token));
        Assert.AreSame(watchFault.Exception, stopFailure);
        await harness.IndexFor('U').StopWatchingAsync(Token);
    }

    [TestMethod]
    public async Task CancelledPublication_PreservesFaultAndDisposesUnpublishedBlock()
    {
        using var journal = LostCheckpointForT();
        using var harness = new WatchHarness('T', 'U');
        harness.HoldEveryRecovery();
        await harness.IndexFor('T').StartWatchingAsync(Token);
        harness.Source.WatchFor('T').FailVolume(new IOException("T lost its checkpoint"));
        var watchFault = await harness.WaitForFaultAsync(WatchFaultKind.Volume, 'T');

        var before = harness.RootFor('T');
        var original = harness.IndexFor('T').RootEntry(TestContext.CancellationToken).RootBlock;
        var startCount = harness.Source.TargetsFor('T').Count;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var production = harness.HoldNextProduction('T');
        var rescan = harness.IndexFor('T').RescanAsync(cancellation.Token);
        // The scan takes the write gate briefly before it produces, so the gate is held once it is producing.
        await production.Entered.WaitAsync(TestContext.CancellationToken);
        await harness.IndexFor('T').WaitForRootWriteGateForTest(TestContext.CancellationToken);
        var produced = harness.NextProducedBlockAsync('T');
        production.Release();
        try
        {
            var unpublished = await FileIndexWatchRescanTests.WaitForReplacementBlockAsync(
                produced, rescan, TestContext.CancellationToken);
            await cancellation.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => rescan.WaitAsync(TestContext.CancellationToken));
            Assert.ThrowsExactly<ObjectDisposedException>(() => _ = unpublished.Header);
            AssertStillFaulted(harness, before, original, startCount);
        }
        finally
        {
            harness.IndexFor('T').ReleaseRootWriteGateForTest();
        }

        var stopFailure = await RootResultAssertions.FailureAsync<VolumeWatchFaultException>(
            () => harness.IndexFor('T').StopWatchingAsync(Token));
        Assert.AreSame(watchFault.Exception, stopFailure);
    }

    [TestMethod]
    public async Task HealthyRoot_ProducerFailure_KeepsOldWatch()
    {
        using var harness = new WatchHarness('T', 'U');
        await harness.IndexFor('T').StartWatchingAsync(Token);
        await harness.IndexFor('U').StartWatchingAsync(Token);
        var original = harness.IndexFor('T').RootEntry(TestContext.CancellationToken).RootBlock;
        var firstHandle = harness.Source.WatchFor('T');
        var producerFailure = new IOException("rescan producer failed");
        harness.FailNextProduction('T', producerFailure);

        var failure = await RootResultAssertions.FailureAsync<InvalidOperationException>(() => harness.IndexFor('T').RescanAsync(Token));

        Assert.AreSame(producerFailure, failure.InnerException);
        Assert.AreSame(original, harness.IndexFor('T').RootEntry(TestContext.CancellationToken).RootBlock);
        Assert.AreEqual("rescan producer failed", harness.RootFor('T').Failure?.Message);
        Assert.IsNull(harness.RootFor('T').Watch.FailureMessage);
        Assert.AreEqual(0, firstHandle.DisposeCount, "the original watch is still running");
        var starts = harness.Source.TargetsFor('T');
        Assert.HasCount(1, starts);
        Assert.AreEqual(new IndexWatchTarget(new VolumeKey('T'), new UsnJournalCursor(WatchHarness.JournalIdentifier, WatchHarness.NextUsn)), starts[0]);
        Assert.HasCount(1, harness.Source.TargetsFor('U'));
        await harness.Source.WatchFor('T').Queue(WatchHarness.Batch(9, "still-watching.txt", nextUsn: 4500));
        Assert.AreEqual(4500L, harness.IndexFor('T').RootEntry(TestContext.CancellationToken).RootBlock.Block.Header.UsnNextUsn);
        await harness.IndexFor('T').StopWatchingAsync(Token);
        await harness.IndexFor('U').StopWatchingAsync(Token);
    }

    [TestMethod]
    public async Task SuccessfulRetry_AfterFailedProduction_ReplacesAndCatchesUp()
    {
        using var journal = LostCheckpointForT();
        using var harness = new WatchHarness('T', 'U');
        harness.HoldEveryRecovery();
        await harness.IndexFor('T').StartWatchingAsync(Token);
        harness.Source.WatchFor('T').FailVolume(new IOException("T lost its checkpoint"));
        await harness.WaitForFaultAsync(WatchFaultKind.Volume, 'T');
        var before = harness.RootFor('T');
        var original = harness.IndexFor('T').RootEntry(TestContext.CancellationToken).RootBlock;
        harness.FailNextProduction('T', new IOException("first attempt failed"));
        await RootResultAssertions.FailureAsync<InvalidOperationException>(() => harness.IndexFor('T').RescanAsync(Token));
        AssertStillFaulted(harness, before, original, startCount: 1);

        harness.SetNextProducedCursor('T', journalIdentifier: 13, nextUsn: 9000);
        await harness.IndexFor('T').RescanAsync(Token);

        var starts = harness.Source.TargetsFor('T');
        Assert.HasCount(2, starts);
        Assert.AreEqual(new IndexWatchTarget(new VolumeKey('T'), new UsnJournalCursor(13, 9000)), starts[1]);
        Assert.AreNotSame(original, harness.IndexFor('T').RootEntry(TestContext.CancellationToken).RootBlock);
        var root = harness.RootFor('T');
        Assert.IsNull(root.Failure);
        Assert.IsNull(root.Watch.FailureMessage);
        Assert.IsNull(root.Watch.CheckpointLoss);
        Assert.AreEqual(WatchState.CatchingUp, root.Watch.State);
        var handle = harness.Source.WatchFor('T');
        await handle.Queue(new JournalBatch([WatchHarness.Create(9, "recovered.txt")], new UsnJournalCursor(13, 9500), []));
        var caughtUp = harness.IndexFor('T').WaitForCatchUpAsync(Token);
        await handle.Queue(new VolumeCaughtUp());
        await caughtUp.WaitAsync(TestContext.CancellationToken);
        Assert.AreEqual(9500L, harness.IndexFor('T').RootEntry(TestContext.CancellationToken).RootBlock.Block.Header.UsnNextUsn);
        Assert.AreEqual(WatchState.CaughtUp, harness.RootFor('T').Watch.State);
        await harness.IndexFor('T').StopWatchingAsync(Token);
    }
}
