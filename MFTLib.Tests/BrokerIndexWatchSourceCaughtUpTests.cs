using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
public class BrokerIndexWatchSourceCaughtUpTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task WatchSource_SurfacesTheMarkerOnlyOnceTheBacklogReachesTheTip()
    {
        await using var harness = new ScriptedWatchBrokerHarness(TestContext.CancellationToken);
        var source = new BrokerMftBlockProducer(harness.ConnectAsync).CreateIndexSource().WatchSource!;
        var token = harness.CancellationToken;
        await using var handle = await source.StartAsync(new IndexWatchTarget('C', new UsnJournalCursor(7, 50)), token);
        var reader = handle.ReadAsync(token).GetAsyncEnumerator(token);
        await using var _ = reader.ConfigureAwait(false);
        var run = await harness.Watch('C').RunAsync(1);

        run.Push(1, "backlog.txt", 80);
        Assert.AreEqual(80L, (await WatchReads.NextBatchAsync(reader, token)).Cursor.NextUsn);
        Assert.AreEqual(new VolumeCatchUpProgress(0.6), await WatchReads.NextAsync(reader, token));
        run.Push(2, "tip.txt", ScriptedWatchBrokerHarness.DefaultTip.NextUsn);

        Assert.AreEqual(ScriptedWatchBrokerHarness.DefaultTip.NextUsn, (await WatchReads.NextBatchAsync(reader, token)).Cursor.NextUsn);
        Assert.AreEqual(new VolumeCatchUpProgress(1.0), await WatchReads.NextAsync(reader, token));
        Assert.IsInstanceOfType<VolumeCaughtUp>(await WatchReads.NextAsync(reader, token));
    }

    [TestMethod]
    public async Task WatchSource_AfterARestart_SurfacesOnlyTheFreshWatchsMarker()
    {
        await using var harness = new ScriptedWatchBrokerHarness(TestContext.CancellationToken);
        var source = new BrokerMftBlockProducer(harness.ConnectAsync).CreateIndexSource().WatchSource!;
        var token = harness.CancellationToken;
        var first = await source.StartAsync(new IndexWatchTarget('C', new UsnJournalCursor(7, 100)), token);
        var firstReader = first.ReadAsync(token).GetAsyncEnumerator(token);
        Assert.IsInstanceOfType<VolumeCaughtUp>(await WatchReads.NextAsync(firstReader, token));

        // The host writes the marker before it starts the watch source, so a watch closed on the
        // marker alone may never start one and would shift the numbering of the restarted watch's run.
        await harness.Watch('C').RunAsync(1);
        await firstReader.DisposeAsync();
        await first.DisposeAsync();

        // The fresh watch starts behind the tip: no marker until its own backlog is delivered,
        // and the first watch's marker is not delivered again.
        await using var restarted = await source.StartAsync(new IndexWatchTarget('C', new UsnJournalCursor(7, 50)), token);
        var reader = restarted.ReadAsync(token).GetAsyncEnumerator(token);
        await using var _ = reader.ConfigureAwait(false);
        var run = await harness.Watch('C').RunAsync(2);
        run.Push(1, "backlog.txt", 80);
        run.Push(2, "tip.txt", ScriptedWatchBrokerHarness.DefaultTip.NextUsn);
        run.Push(3, "live.txt", 200);

        Assert.AreEqual(80L, (await WatchReads.NextBatchAsync(reader, token)).Cursor.NextUsn);
        Assert.IsInstanceOfType<VolumeCatchUpProgress>(await WatchReads.NextAsync(reader, token));
        Assert.AreEqual(ScriptedWatchBrokerHarness.DefaultTip.NextUsn, (await WatchReads.NextBatchAsync(reader, token)).Cursor.NextUsn);
        Assert.IsInstanceOfType<VolumeCatchUpProgress>(await WatchReads.NextAsync(reader, token));
        Assert.IsInstanceOfType<VolumeCaughtUp>(await WatchReads.NextAsync(reader, token));
        Assert.AreEqual(200L, (await WatchReads.NextBatchAsync(reader, token)).Cursor.NextUsn);
    }
}
