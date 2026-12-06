using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     <see cref="RootStatus.Volume" /> is the volume every <see cref="WatchStateChange" /> of the root names, before,
///     during and after the changes a start, a rescan and a stop make, including on a bound directory view whose
///     directory is absent from the published block.
/// </summary>
public partial class FileIndexWatchStateChangedTests
{
    [TestMethod]
    public async Task StatusVolume_MatchesEveryDeliveredEvent_ThroughStartRescanAndStop()
    {
        using var harness = new WatchHarness('T');
        var recorder = new WatchStateRecorder(harness.Index);
        var expected = new VolumeKey('T');
        Assert.AreEqual(expected, harness.RootFor('T').Volume, "the volume is known before any watch change");

        await harness.IndexFor('T').StartWatchingAsync(Token).WaitAsync(HangGuard, TestContext.CancellationToken);
        await harness.Source.WatchFor('T').Publish(new VolumeCaughtUp());
        Assert.AreEqual(expected, harness.RootFor('T').Volume);

        await harness.IndexFor('T').RescanAsync(Token).WaitAsync(HangGuard, TestContext.CancellationToken);
        Assert.AreEqual(expected, harness.RootFor('T').Volume, "replacement publication keeps the volume");
        await harness.Source.WatchFor('T').Publish(new VolumeCaughtUp());

        await harness.IndexFor('T').StopWatchingAsync(Token).WaitAsync(HangGuard, TestContext.CancellationToken);
        var states = recorder.Events.OfType<WatchStateChange>().ToArray();
        Assert.IsNotEmpty(states);
        foreach (var state in states)
        {
            Assert.AreEqual(expected, state.Volume, $"event {state.Watch.State}:{state.Watch.StateVersion}");
            Assert.AreEqual(harness.RootFor('T').Volume, state.Volume, $"event {state.Watch.State}:{state.Watch.StateVersion}");
        }
    }

    [TestMethod]
    public async Task BoundOfflineDirectoryView_StatusVolumeMatchesSiblingWatchEvents()
    {
        var watches = new ScriptedWatchSource();
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, Token).WaitAsync(HangGuard, Token);
        var unindexedPath = Path.Combine(fixture.TreeRoot, "unindexed");
        Directory.CreateDirectory(unindexedPath);
        await using var offlineView = await fixture.OpenAsync(RootKey.FromDirectory(unindexedPath), Token)
            .WaitAsync(HangGuard, Token);
        var recorder = new WatchStateRecorder(offlineView);

        var initialStatus = offlineView.Status;
        Assert.AreEqual(RootState.Offline, initialStatus.State);
        Assert.AreEqual(fixture.Volume, initialStatus.Volume);
        Assert.AreEqual(fixture.VolumeSerial, initialStatus.VolumeSerial);

        await volume.StartWatchingAsync(Token).WaitAsync(HangGuard, Token);
        await watches.WatchFor(fixture.Volume).PublishCaughtUpAsync().WaitAsync(HangGuard, Token);
        await volume.StopWatchingAsync(Token).WaitAsync(HangGuard, Token);

        var states = recorder.Events.OfType<WatchStateChange>().ToArray();
        Assert.AreSequenceEqual(
            [WatchState.CatchingUp, WatchState.CaughtUp, WatchState.NotStarted],
            states.Select(state => state.Watch.State).ToArray());
        Assert.AreEqual(RootState.Offline, offlineView.Status.State);
        foreach (var state in states)
        {
            Assert.AreEqual(initialStatus.Volume, state.Volume, $"event {state.Watch.State}:{state.Watch.StateVersion}");
            Assert.AreEqual(offlineView.Status.Volume, state.Volume, $"event {state.Watch.State}:{state.Watch.StateVersion}");
        }
    }
}
