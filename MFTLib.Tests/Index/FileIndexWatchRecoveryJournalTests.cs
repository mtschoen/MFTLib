using System.Runtime.CompilerServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.Index.FileIndexWatchRecoveryTests;

namespace MFTLib.Tests.Index;

/// <summary>
///     The recovery cases that read or write the process-wide journal override
///     (<c>JournalIsolation.OverrideJournalWindow</c>).
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class FileIndexWatchRecoveryJournalTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task RootFault_RecoversByRescan_ReachesCaughtUp_LiveWatchLossSurvives()
    {
        using var journal = JournalIsolation.OverrideJournalWindow(letter => letter == new VolumeKey('T')
            ? new SyntheticJournalWindow(WatchHarness.JournalIdentifier, FirstUsn: 5000, NextUsn: 8000,
                AllocationDelta: 64, MaximumSize: 128L * 1024 * 1024)
            : null);
        using var harness = new WatchHarness('T', 'U');
        await harness.IndexFor('T').StartWatchingAsync(Token);
        var producedBefore = harness.ProductionCount('T');
        harness.SetNextProducedCursor('T', journalIdentifier: 13, nextUsn: 9500);

        harness.Source.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        await harness.WaitForFaultAsync(WatchFaultKind.Volume, 'T');
        await harness.WaitForRecoveryAsync('T');

        Assert.AreEqual(1, harness.ProductionCount('T') - producedBefore);
        Assert.AreEqual(new IndexWatchTarget(new VolumeKey('T'), 13, 9500), harness.Source.TargetsFor('T')[^1],
            "the watch restarts from the recovered block's cursor");
        Assert.HasCount(2, harness.Source.TargetsFor('T'));
        var root = harness.RootFor('T');
        Assert.AreEqual(WatchState.CatchingUp, root.Watch.State);
        Assert.IsNull(root.Watch.FailureMessage);
        Assert.AreEqual(JournalCheckpointLossDetection.LiveWatch, root.Watch.CheckpointLoss?.DetectedDuring,
            "a recovery rescan keeps the live-watch loss that explains it");

        await harness.Source.WatchFor('T').Publish(new VolumeCaughtUp());
        Assert.AreEqual(WatchState.CaughtUp, harness.RootFor('T').Watch.State);
        Assert.AreSequenceEqual([WatchFaultKind.Volume], FaultKinds(harness, 'T'));
        await harness.IndexFor('T').StopWatchingAsync(Token);
    }

    [TestMethod]
    public async Task CatchUpWait_FaultsOnlyOnceTheRootReadsRecoveringWithItsCheckpointLoss()
    {
        var indexBox = new StrongBox<FileIndex?>();
        bool? faultVisibleDuringCheckpointCheck = null;
        using var journal = JournalIsolation.OverrideJournalWindow(_ =>
        {
            // Runs after the fault is recorded and before the recovery is queued. A wait issued
            // here must not have settled yet, or a consumer's fault path could read Faulted.
            faultVisibleDuringCheckpointCheck ??= indexBox.Value!.WaitForCatchUpAsync(CancellationToken.None).IsCompleted;
            return new SyntheticJournalWindow(WatchHarness.JournalIdentifier, FirstUsn: 5000, NextUsn: 8000,
                AllocationDelta: 64, MaximumSize: 128L * 1024 * 1024);
        });
        using var harness = new WatchHarness('T');
        var index = harness.Index;
        indexBox.Value = index;
        await index.StartWatchingAsync(Token).WaitAsync(HangGuard, TestContext.CancellationToken);
        var wait = index.WaitForCatchUpAsync(Token);
        var observedWhenSettled = wait.ContinueWith(_ => index.Status,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        var held = harness.HoldNextProduction('T');

        harness.Source.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        var observed = await observedWhenSettled.WaitAsync(HangGuard, TestContext.CancellationToken);

        Assert.IsFalse(faultVisibleDuringCheckpointCheck, "the wait faulted before the root read Recovering");
        Assert.AreEqual(RootOperationOutcome.Failed, (await wait).Outcome);
        Assert.AreEqual(WatchState.Recovering, observed.Watch.State);
        Assert.AreEqual(JournalCheckpointLossDetection.LiveWatch, observed.Watch.CheckpointLoss?.DetectedDuring);
        Assert.AreEqual("T's journal wrapped", observed.Watch.FailureMessage);
        held.Release();
        await harness.WaitForFaultAsync(WatchFaultKind.Volume, 'T');
        await harness.WaitForRecoveryAsync('T');
        await harness.Index.StopWatchingAsync(Token);
    }
}
