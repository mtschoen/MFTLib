using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Which views receive an event, and the version contract: every event of the root, a fault that leaves
///     the state alone included, takes the next version, and each recipient sees its events once in
///     increasing version order.
/// </summary>
public partial class FileIndexWatchChangedTests
{
    static JournalBatch NewFileBatch(ulong recordNumber, long nextUsn) => new(
        [SharedScanFixture.Record(recordNumber, 30, $"new-{recordNumber}.txt", UsnReason.FileCreate)],
        new UsnJournalCursor(7, nextUsn), []);

    [TestMethod]
    public async Task SubscriberFault_IsOneEventOfTheThrowingViewOnly_WithItsOwnVersion()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, Token);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), Token);
        var caughtUp = Task.WhenAll(
            WatchStateRecorder.CaughtUpDeliveredAsync(volume, fixture.Volume.Letter),
            WatchStateRecorder.CaughtUpDeliveredAsync(source, fixture.Volume.Letter));
        await volume.StartWatchingAsync(Token);
        await source.StartWatchingAsync(Token);
        await caughtUp.WaitAsync(Token);
        var throwing = new WatchStateRecorder(source);
        var other = new WatchStateRecorder(volume);
        var versionBefore = source.Status.Watch.Version;
        var failure = new InvalidOperationException("synthetic subscriber failure");
        source.Changed += _ => throw failure;

        await watches.Watches.Single().Queue(NewFileBatch(40, 5001));
        await watches.Watches.Single().Queue(NewFileBatch(41, 5002));

        var change = throwing.Events.Single();
        Assert.AreEqual(WatchFaultKind.Subscriber, change.Fault?.Kind);
        Assert.AreSame(failure, change.Fault!.Exception);
        Assert.AreEqual(WatchState.CaughtUp, change.Watch.State, "a subscriber fault leaves the state as it was");
        Assert.AreEqual(versionBefore + 1, change.Watch.Version);
        Assert.AreEqual(source.Status.Watch, change.Watch);
        Assert.IsEmpty(other.Events, "another view never sees this view's subscriber fault");
        Assert.AreEqual(versionBefore + 1, volume.Status.Watch.Version, "the version is the root's, so the other view skips it");

        watches.Watches.Single().LoseChannel(new IOException("synthetic channel failure"));
        var loss = await other.WaitForStateAsync(change.Volume.Letter, next => next.Fault?.Kind == WatchFaultKind.Channel);
        Assert.AreEqual(versionBefore + 2, loss.Watch.Version);
        Assert.AreEqual(versionBefore + 2, (await throwing.WaitForStateAsync(change.Volume.Letter,
            next => next.Fault?.Kind == WatchFaultKind.Channel)).Watch.Version);
    }

    [TestMethod]
    public async Task CapacityExhausted_IsOneEventOnEveryAttachedView_WithTheStateUnchanged()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, Token);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), Token);
        var caughtUp = Task.WhenAll(
            WatchStateRecorder.CaughtUpDeliveredAsync(volume, fixture.Volume.Letter),
            WatchStateRecorder.CaughtUpDeliveredAsync(source, fixture.Volume.Letter));
        await volume.StartWatchingAsync(Token);
        await caughtUp.WaitAsync(Token);
        Assert.IsFalse(source.Status.Watch.IsRequested);
        var recorders = new[] { new WatchStateRecorder(volume), new WatchStateRecorder(source) };
        var versionBefore = volume.Status.Watch.Version;

        // Records above 32 bits, which no block can store.
        await watches.Watches.Single().Queue(NewFileBatch((ulong)uint.MaxValue + 1, 5001));
        await watches.Watches.Single().Queue(NewFileBatch((ulong)uint.MaxValue + 2, 5002));

        foreach (var recorder in recorders)
        {
            var change = recorder.Events.Single();
            Assert.AreEqual(WatchFaultKind.CapacityExhausted, change.Fault?.Kind);
            Assert.AreEqual(WatchState.CaughtUp, change.Watch.State);
            Assert.AreEqual(versionBefore + 1, change.Watch.Version);
        }

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await volume.StopWatchingAsync(Token)).Outcome);
    }

    /// <summary>
    ///     A stop delivers on the thread pool, view by view. Another view's held handler keeps that delivery from
    ///     reaching the stopped view, so the view's own disposal must deliver the event before it completes.
    /// </summary>
    [TestMethod]
    public async Task DisposalAfterAnUnawaitedStop_DeliversTheStopsEventBeforeItCompletes()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, Token);
        var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), Token);
        var caughtUp = Task.WhenAll(
            WatchStateRecorder.CaughtUpDeliveredAsync(volume, fixture.Volume.Letter),
            WatchStateRecorder.CaughtUpDeliveredAsync(source, fixture.Volume.Letter));
        await source.StartWatchingAsync(Token);
        await caughtUp.WaitAsync(Token);
        var recorder = new WatchStateRecorder(source);
        var volumeHandler = new TestGate();
        volume.WatchChanged += change =>
        {
            if (change.Watch.State == WatchState.NotStarted)
            {
                volumeHandler.MarkEntered();
                volumeHandler.WaitForRelease(Token);
            }
        };
        watches.Watches.Single().LoseChannel(new IOException("synthetic channel failure"));
        await recorder.WaitForStateAsync(fixture.Volume.Letter, change => change.Fault is not null);
        try
        {
            var stop = source.StopWatchingAsync(CancellationToken.None);
            await volumeHandler.Entered.WaitAsync(Token);
            await source.DisposeAsync().AsTask().WaitAsync(Token);

            Assert.AreEqual(WatchState.NotStarted, recorder.Events[^1].Watch.State);
            Assert.HasCount(1, recorder.Events.Where(change => change.Watch.State == WatchState.NotStarted));
            Assert.IsFalse(stop.IsCompleted, "the stop's own delivery is still held at the other view");
        }
        finally
        {
            volumeHandler.Release();
        }
    }

    /// <summary>A lost catch-up that changes no state of a root nobody watches concerns no watch and is no event.</summary>
    [TestMethod]
    public async Task RetriedLostCatchUpOfAnUnwatchedRoot_IsNoEvent()
    {
        using var harness = new WatchHarness('T');
        var recorder = new WatchStateRecorder(harness.Index);
        harness.ScriptScans('T', new WatchHarnessScan(CatchUpLossTestSupport.StandardCatchUpLoss('T')), new WatchHarnessScan());

        await harness.Index.RescanAsync(Token).WaitAsync(Token);

        Assert.IsEmpty(recorder.Events);
        Assert.AreEqual(0, harness.Index.Status.Watch.Version);
    }

    /// <summary>
    ///     Over a recovery, a subscriber fault and a rescan, every handler finds in <see cref="FileIndex.Status" />
    ///     a version at least as large as the event's.
    /// </summary>
    [TestMethod]
    public async Task Status_IsNeverOlderThanTheEventBeingDelivered()
    {
        using var harness = new WatchHarness('T');
        var index = harness.Index;
        var observed = new List<(long Delivered, long Visible)>();
        index.WatchChanged += change =>
        {
            var visible = index.Status.Watch.Version;
            lock (observed)
            {
                observed.Add((change.Watch.Version, visible));
            }
        };
        var recorder = new WatchStateRecorder(index);
        index.Changed += _ => throw new InvalidOperationException("subscriber failed");
        await index.StartWatchingAsync(Token).WaitAsync(Token);
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());
        await harness.Source.WatchFor('T').Queue(WatchHarness.Batch(9, "one.txt"));
        harness.Source.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        await recorder.WaitForFaultAsync(WatchFaultKind.Volume, 'T');
        await harness.WaitForRecoveryAsync('T');
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());
        await index.RescanAsync(Token).WaitAsync(Token);
        await index.StopWatchingAsync(Token).WaitAsync(Token);

        AssertHistory(recorder, 'T', "CatchingUp:1", "CaughtUp:2", "CaughtUp:3:Subscriber", "Recovering:4:Volume",
            "CatchingUp:5", "CaughtUp:6", "CatchingUp:7", "NotStarted:8");
        lock (observed)
        {
            Assert.AreSequenceEqual(Enumerable.Range(1, 8).Select(version => (long)version).ToArray(),
                observed.Select(pair => pair.Delivered).ToArray());
            Assert.IsTrue(observed.All(pair => pair.Visible >= pair.Delivered), string.Join(", ", observed));
        }
    }
}
