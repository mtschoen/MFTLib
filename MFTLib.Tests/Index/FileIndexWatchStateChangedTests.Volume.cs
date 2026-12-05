using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     <see cref="RootStatus.Volume" /> is the volume every <see cref="WatchStateChange" /> of the root names, before,
///     during and after the changes a start, a rescan and a stop make.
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
        var states = recorder.StatesFor('T');
        Assert.IsNotEmpty(states);
        foreach (var state in states)
        {
            Assert.AreEqual(state.Volume, harness.RootFor('T').Volume, $"event {state.Watch.State}:{state.Watch.StateVersion}");
        }
    }
}
