using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.CatchUpLossTestSupport;

namespace MFTLib.Tests.Index;

/// <summary>
///     A recovery's admission compares the block the recovery owns, not the block its faulted watch was armed
///     from: a recovery that published a lost block owns that block, so a revival after it gave up on an absent
///     volume is admitted against it.
/// </summary>
public partial class FileIndexWatchRecoveryTests
{
    [TestMethod]
    [DataRow(false, DisplayName = "Arrival revives recovery against its retargeted block")]
    [DataRow(true, DisplayName = "A refused start preserves standing arrival revival")]
    public async Task ArrivalAfterExhaustionOverOwnLostPublication_RevivesAgainstTheRetargetedBlock(bool tryStart)
    {
        using var harness = new WatchHarness('T');
        await harness.IndexFor('T').StartWatchingAsync(Token);
        var armed = harness.IndexFor('T').RootEntry(Token).RootBlock;
        var delays = FileIndex.VolumeScan.RecoveryRetryDelays;
        harness.ScriptScans('T', [Lost('T'), .. Enumerable.Range(0, delays.Length + 1).Select(attempt =>
            new WatchHarnessScan(Failure: new IOException($"T was detached (scan {attempt})")))]);
        harness.SetVolumeAbsent('T', absent: true);
        harness.Source.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        foreach (var delay in delays)
        {
            await harness.Clock.WaitForPauseAsync(Token).WaitAsync(Token);
            harness.Clock.Advance(delay);
        }

        await harness.WaitForFaultAsync(WatchFaultKind.Recovery, 'T');
        await harness.WaitForRecoveryAsync('T');
        Assert.AreNotSame(armed, harness.IndexFor('T').RootEntry(Token).RootBlock,
            "the recovery published its lost block before the volume went away");
        Assert.AreEqual(WatchState.Faulted, harness.RootFor('T').Watch.State);
        Assert.IsTrue(harness.ArrivalRegistration.IsHeld, "the exhausted recovery keeps listening for its volume");

        if (tryStart)
        {
            await RootResultAssertions.FailureAsync<InvalidOperationException>(
                () => harness.Index.StartWatchingAsync(Token).WaitAsync(Token));
            Assert.IsTrue(harness.ArrivalRegistration.IsHeld, "the refused start leaves standing revival in place");
        }

        harness.SetVolumeAbsent('T', absent: false);
        harness.RaiseVolumeArrival();
        await harness.WaitForRecoveryAsync('T');

        Assert.AreEqual(2, harness.RecoveryCount('T'), "the arrival revived the recovery against the block it owns");
        Assert.AreEqual(WatchState.CatchingUp, harness.RootFor('T').Watch.State);
        Assert.AreSequenceEqual([WatchFaultKind.Volume, WatchFaultKind.CatchUpLost, WatchFaultKind.Recovery],
            FaultKinds(harness, 'T'));
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());
        Assert.AreEqual(WatchState.CaughtUp, harness.RootFor('T').Watch.State);
        await harness.IndexFor('T').StopWatchingAsync(Token);
    }
}
