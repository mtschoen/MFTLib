using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Disposal in the order spec section 5 gives it: cancel the disposal token, which every rescan
///     is linked to; retire every watch and await its drain; take every lifecycle gate, then every
///     write gate, in ascending drive-letter order; release the snapshots; and leave no gate held.
/// </summary>
[TestClass]
public class FileIndexDisposalOrderTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task Dispose_DuringGatedRescans_CancelsThemAwaitsPumpsReleasesGates()
    {
        using var harness = new WatchHarness('T', 'U', 'V');
        await harness.IndexFor('V').StartWatchingAsync(Token);
        var watchOfV = harness.Source.WatchFor('V');
        var heldT = harness.HoldNextProduction('T');
        var heldU = harness.HoldNextProduction('U');
        var rescanT = harness.IndexFor('T').RescanAsync(Token);
        var rescanU = harness.IndexFor('U').RescanAsync(Token);
        await Task.WhenAll(heldT.Entered, heldU.Entered).WaitAsync(TestContext.CancellationToken);

        await Task.WhenAll(
            harness.IndexFor('T').DisposeAsync().AsTask(),
            harness.IndexFor('U').DisposeAsync().AsTask(),
            harness.IndexFor('V').DisposeAsync().AsTask()).WaitAsync(TestContext.CancellationToken);

        await RootResultAssertions.FailureAsync<OperationCanceledException>(() => rescanT.WaitAsync(TestContext.CancellationToken));
        await RootResultAssertions.FailureAsync<OperationCanceledException>(() => rescanU.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual(1, watchOfV.DisposeCount, "disposal awaited V's pump, which disposed its handle");
        foreach (var driveLetter in "TUV")
        {
            Assert.IsTrue(harness.IndexFor(driveLetter).AreRootGatesFreeForTest(),
                $"a gate of {driveLetter} is still held");
        }
    }

    [TestMethod]
    public async Task Rescan_TokenLinkedToDisposal()
    {
        using var harness = new WatchHarness('T');
        var held = harness.HoldNextProduction('T');
        var rescan = harness.IndexFor('T').RescanAsync(CancellationToken.None);
        await held.Entered.WaitAsync(TestContext.CancellationToken);

        var disposal = harness.Index.DisposeAsync().AsTask();

        await RootResultAssertions.FailureAsync<OperationCanceledException>(() => rescan.WaitAsync(TestContext.CancellationToken));
        await disposal.WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task Dispose_TakesLifecycleGatesThenWaitsForABatchHoldingItsWriteGate()
    {
        using var harness = new WatchHarness('T', 'U');
        var batch = harness.TrackGate();
        harness.Index.Hooks.ApplyJournalEntriesInsideWriteGate = () =>
        {
            batch.MarkEntered();
            batch.WaitForRelease(TestContext.CancellationToken);
        };
        var index = harness.Index;
        var apply = Task.Run(() => index.ApplyJournalEntriesAsync('T', [WatchHarness.Create(9, "last.txt")],
            new UsnJournalCursor(WatchHarness.JournalIdentifier, 600)), TestContext.CancellationToken);
        await batch.Entered.WaitAsync(TestContext.CancellationToken);
        var lifecycleGatesTaken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        index.Hooks.LifecycleGatesTakenForDisposal = () => lifecycleGatesTaken.TrySetResult();

        var disposal = index.DisposeAsync().AsTask();
        await lifecycleGatesTaken.Task.WaitAsync(TestContext.CancellationToken);

        Assert.IsFalse(index.AreRootGatesFreeForTest(), "disposal holds every lifecycle gate");
        Assert.IsFalse(disposal.IsCompleted, "disposal waits for the batch that holds T's write gate");
        batch.Release();
        var changes = await apply.WaitAsync(TestContext.CancellationToken);
        Assert.HasCount(1, changes, "the batch finished against a block that was still mapped");
        await disposal.WaitAsync(TestContext.CancellationToken);
    }
}
