using System.Collections;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>A current watch's apply fault during production remains a real fault of the root.</summary>
[TestClass]
[DoNotParallelize]
public class FileIndexWatchRescanFaultDuringProductionTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    static IDisposable LostCheckpointForT() =>
        JournalIsolation.OverrideJournalWindow(letter => letter == 'T'
            ? new SyntheticJournalWindow(WatchHarness.JournalIdentifier, FirstUsn: 5000, NextUsn: 8000,
                AllocationDelta: 64, MaximumSize: 128L * 1024 * 1024)
            : null);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ApplyFailureDuringProduction_RecoversOnlyAfterAFailedScan(bool scanFails)
    {
        using var journal = LostCheckpointForT();
        using var harness = new WatchHarness('T', 'U');
        await harness.IndexFor('T').StartWatchingAsync(Token);
        await harness.IndexFor('U').StartWatchingAsync(Token);
        var production = harness.HoldNextProduction('T');
        if (scanFails)
        {
            harness.FailNextProduction('T', new IOException("rescan producer failed"));
        }

        var rescan = harness.IndexFor('T').RescanAsync(Token);
        await production.Entered.WaitAsync(TestContext.CancellationToken);
        var handle = harness.Source.WatchFor('T');
        Assert.AreEqual(0, handle.DisposeCount);
        var applyFailure = new IOException("T's in-flight batch could not be applied");
        var applyGate = harness.TrackGate();
        var consumed = handle.Queue(new JournalBatch(new GatedFailingEntries(applyGate, applyFailure, Token),
            new UsnJournalCursor(WatchHarness.JournalIdentifier, WatchHarness.NextUsn + 300), []));
        await applyGate.Entered.WaitAsync(TestContext.CancellationToken);
        applyGate.Release();
        var fault = await harness.WaitForFaultAsync(WatchFaultKind.Apply, 'T');
        Assert.AreSame(applyFailure, fault.Exception);
        Assert.AreEqual(JournalCheckpointLossDetection.LiveWatch, harness.RootFor('T').Watch.CheckpointLoss!.DetectedDuring);
        production.Release();
        if (scanFails)
        {
            await RootResultAssertions.FailureAsync<InvalidOperationException>(() => rescan);
        }
        else
        {
            await rescan;
        }

        await consumed.WaitAsync(TestContext.CancellationToken);
        await harness.WaitForRecoveryAsync('T');
        Assert.AreEqual(scanFails ? 3 : 2, harness.ProductionCount('T'));
        Assert.ContainsSingle(item => item.Kind == WatchFaultKind.Apply, harness.Faults);
        Assert.IsNull(harness.RootFor('T').Watch.FailureMessage);
        Assert.AreEqual(WatchState.CatchingUp, harness.RootFor('T').Watch.State);
        Assert.HasCount(2, harness.Source.TargetsFor('T'));
        await harness.Source.WatchFor('T').Queue(WatchHarness.Batch(9, "after.txt", nextUsn: 4500));
        Assert.AreEqual(4500L, harness.BlockFor('T').Header.UsnNextUsn);
        await harness.Source.WatchFor('U').Queue(WatchHarness.Batch(9, "sibling.txt"));
        await harness.IndexFor('T').StopWatchingAsync(Token);
        await harness.IndexFor('U').StopWatchingAsync(Token);
    }

    /// <summary>
    ///     Journal entries whose first read parks on a gate and then throws, so the pump is held
    ///     inside the apply of an item it has already accepted, and the apply then fails.
    /// </summary>
    sealed class GatedFailingEntries(TestGate gate, Exception failure, CancellationToken testToken) : IReadOnlyList<UsnJournalEntry>
    {
        public int Count => 1;

        public UsnJournalEntry this[int index]
        {
            get
            {
                gate.MarkEntered();
                gate.WaitForRelease(testToken);
                throw failure;
            }
        }

        public IEnumerator<UsnJournalEntry> GetEnumerator() => throw failure;

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
