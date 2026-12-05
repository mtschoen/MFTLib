using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.Index.FileIndexWatchStateChangedTests;

namespace MFTLib.Tests.Index;

/// <summary>The state-change case that writes the process-wide journal override.</summary>
[TestClass]
[DoNotParallelize]
public sealed class FileIndexWatchStateChangedJournalTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task CheckpointCheckThrowingAfterAFault_StillDeliversTheFaultedState()
    {
        using var journal = JournalIsolation.OverrideJournalWindow(
            _ => throw new IOException("the journal query failed"));
        using var harness = new WatchHarness('T');
        var recorder = new WatchStateRecorder(harness.Index);
        await harness.IndexFor('T').StartWatchingAsync(Token).WaitAsync(HangGuard, TestContext.CancellationToken);

        harness.Source.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        var faulted = await recorder.WaitForStateAsync('T', state => state.Watch.State == WatchState.Faulted);

        Assert.AreEqual(2, faulted.Watch.StateVersion);
        Assert.AreEqual(WatchFaultKind.Volume, faulted.Fault?.Kind);
        AssertStatusMatchesLastEvent(harness, recorder, 'T');
        await RootResultAssertions.FailureAsync<VolumeWatchFaultException>(() => harness.IndexFor('T').StopWatchingAsync(Token));
    }
}
