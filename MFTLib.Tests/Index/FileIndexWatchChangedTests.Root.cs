using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Every <see cref="WatchChange" /> and <see cref="WatchFault" /> names the root of the view that receives it, while
///     <see cref="RootStatus.Volume" /> keeps naming the volume under that root.
/// </summary>
public partial class FileIndexWatchChangedTests
{
    [TestMethod]
    public async Task StatusVolume_IsUnchanged_AndEveryEventNamesTheRoot_ThroughStartRescanAndStop()
    {
        using var harness = new WatchHarness('T');
        var recorder = new WatchStateRecorder(harness.Index);
        var expected = new VolumeKey('T');
        Assert.AreEqual(expected, harness.RootFor('T').Volume, "the volume is known before any watch change");

        await harness.IndexFor('T').StartWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());
        Assert.AreEqual(expected, harness.RootFor('T').Volume);

        await harness.IndexFor('T').RescanAsync(Token).WaitAsync(TestContext.CancellationToken);
        Assert.AreEqual(expected, harness.RootFor('T').Volume, "replacement publication keeps the volume");
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());

        await harness.IndexFor('T').StopWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);
        var states = recorder.Events;
        Assert.IsNotEmpty(states);
        foreach (var state in states)
        {
            Assert.AreEqual(harness.RootFor('T').Root, state.Root, $"event {state.Watch.State}:{state.Watch.Version}");
        }
    }

    [TestMethod]
    public async Task BoundOfflineDirectoryView_SiblingWatchEventsNameTheViewRoot()
    {
        var watches = new ScriptedWatchSource();
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, Token).WaitAsync(Token);
        var unindexedPath = Path.Combine(fixture.TreeRoot, "unindexed");
        fixture.Tree.AddDirectory(unindexedPath);
        await using var offlineView = await fixture.OpenAsync(RootKey.FromDirectory(unindexedPath), Token)
            .WaitAsync(Token);
        var recorder = new WatchStateRecorder(offlineView);

        var initialStatus = offlineView.Status;
        Assert.AreEqual(RootState.Offline, initialStatus.State);
        Assert.AreEqual(fixture.Volume, initialStatus.Volume);
        Assert.AreEqual(fixture.VolumeSerial, initialStatus.VolumeSerial);

        await volume.StartWatchingAsync(Token).WaitAsync(Token);
        await watches.WatchFor(fixture.Volume).PublishCaughtUpAsync(TestContext.CancellationToken).WaitAsync(Token);
        await volume.StopWatchingAsync(Token).WaitAsync(Token);

        var states = recorder.Events;
        Assert.AreSequenceEqual(
            [WatchState.CatchingUp, WatchState.CaughtUp, WatchState.NotStarted],
            states.Select(state => state.Watch.State).ToArray());
        Assert.AreEqual(RootState.Offline, offlineView.Status.State);
        foreach (var state in states)
        {
            Assert.AreEqual(initialStatus.Root, state.Root, $"event {state.Watch.State}:{state.Watch.Version}");
        }

        Assert.AreEqual(initialStatus.Volume, offlineView.Status.Volume);
    }

    [TestMethod]
    public async Task ViewsOfOneVolume_EachReceiveEventsAndFaultsNamingTheirOwnRoot()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, Token).WaitAsync(Token);
        var sourceRoot = RootKey.FromDirectory(fixture.SourcePath);
        await using var source = await fixture.OpenAsync(sourceRoot, Token).WaitAsync(Token);
        var volumeEvents = new WatchStateRecorder(volume);
        var sourceEvents = new WatchStateRecorder(source);
        await volume.StartWatchingAsync(Token).WaitAsync(Token);
        await source.StartWatchingAsync(Token).WaitAsync(Token);
        watches.StartFailure = _ => new IOException("replacement start refused");

        await volume.RescanAsync(Token).WaitAsync(Token);

        AssertNamesOnly(fixture.Volume, volumeEvents);
        AssertNamesOnly(sourceRoot, sourceEvents);

        static void AssertNamesOnly(RootKey root, WatchStateRecorder recorder)
        {
            var events = recorder.Events;
            Assert.IsTrue(events.Any(change => change.Fault?.Kind == WatchFaultKind.RescanRestart));
            foreach (var change in events)
            {
                Assert.AreEqual(root, change.Root);
                Assert.AreEqual(root, change.Fault?.Root ?? root);
            }
        }
    }
}
