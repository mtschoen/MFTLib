using System.Reflection;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A start queues behind a recovery that holds the lifecycle gate for its scan, and the scan fails because the
///     volume is absent, which frees the gate for the recovery's retry pause. A queued attempt that nobody waits
///     for any more leaves that recovery alone, so the volume's arrival still restores the watch; one that a caller
///     still waits for supersedes it. The queued attempt's own completion is the signal that its turn at the gate
///     is over; the pauses run on a fake clock.
/// </summary>
[TestClass]
public sealed class FileIndexWatchStartAbandonedAttemptTests
{
    public TestContext TestContext { get; set; } = null!;
    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task QueuedStart_CancelledBeforeItTookTheGate_LeavesTheRecoveryToResumeOnArrival()
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var production = await BeginRecoveryOfAnAbsentVolumeAsync(harness);
        var recovery = harness.WaitForRecoveryAsync('T');
        using var cancellation = new CancellationTokenSource();
        var start = harness.Index.StartWatchingAsync(cancellation.Token);
        var attempt = PendingAttemptOf(harness.Index);
        await cancellation.CancelAsync();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => start.WaitAsync(Token));

        production.Release();
        await EndOfAsync(attempt);
        await harness.Clock.WaitForPauseAsync(Token);

        Assert.AreEqual(WatchState.Recovering, harness.RootFor('T').Watch.State, "the paused recovery kept its ticket");
        harness.Source.StartFailure = null;
        harness.SetVolumeAbsent('T', absent: false);
        harness.RaiseVolumeArrival();
        await recovery.WaitAsync(Token);
        Assert.IsTrue(harness.RootFor('T').Watch.IsRequested);
        Assert.AreEqual(WatchState.CatchingUp, harness.RootFor('T').Watch.State);
        Assert.HasCount(2, harness.Source.TargetsFor('T'), "only the recovery's restart reached the source");
    }

    [TestMethod]
    [DataRow("cancel")]
    [DataRow("stop")]
    public async Task QueuedStartOfASecondView_EndedBeforeItTookTheGate_LeavesTheFirstViewsRecovery(string mode)
    {
        var watches = new ScriptedWatchSource();
        using var fixture = new SharedScanFixture(watches);
        await using var cleanup = new IndexDisposalScope();
        var clock = new WatchHarness.RetryClock();
        var arrivals = new VolumeArrivalSignal(new WatchHarness.CountingArrivalRegistration().Register);
        var absent = false;
        var volume = cleanup.Add(await OpenAsync(fixture.Volume));
        var source = cleanup.Add(await OpenAsync(RootKey.FromDirectory(fixture.SourcePath)));
        await volume.StartWatchingAsync(Token);
        fixture.AfterProductionHold = () => ThrowIfAbsent("the scan");
        watches.StartFailure = _ => Volatile.Read(ref absent) ? new IOException("the start found no volume") : null;
        var production = fixture.HoldProduction();
        Volatile.Write(ref absent, true);
        watches.Watches.Single().FailVolume(new IOException("the volume was detached"));
        try
        {
            await production.Entered.WaitAsync(Token);
            Assert.IsTrue(volume.TryGetRecoveryCompletionForTest(out var recovery));
            using var cancellation = new CancellationTokenSource();
            var start = source.StartWatchingAsync(cancellation.Token);
            var attempt = PendingAttemptOf(source);
            if (mode == "cancel")
            {
                await cancellation.CancelAsync();
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => start.WaitAsync(Token));
            }
            else
            {
                Assert.AreEqual(RootOperationOutcome.Succeeded, (await source.StopWatchingAsync(Token)).Outcome);
            }

            production.Release();
            await EndOfAsync(attempt);
            await clock.WaitForPauseAsync(Token);

            if (mode == "stop")
            {
                await RootResultAssertions.FailureAsync<OperationCanceledException>(() => start.WaitAsync(Token));
            }

            Assert.AreEqual(WatchState.Recovering, volume.Status.Watch.State, "the paused recovery kept its ticket");
            Volatile.Write(ref absent, false);
            arrivals.Raise();
            await recovery!.WaitAsync(Token);
            Assert.AreEqual(WatchState.CatchingUp, volume.Status.Watch.State);
            Assert.IsTrue(volume.Status.Watch.IsRequested);
            Assert.IsFalse(source.Status.Watch.IsRequested);
            Assert.HasCount(2, watches.Starts, "only the recovery's restart reached the source");
        }
        finally
        {
            production.Release();
        }

        Task<FileIndex> OpenAsync(RootKey root)
        {
            var options = fixture.Options(root);
            var present = options.VolumeFacts!;
            return FileIndex.OpenAsync(options with
            {
                TimeProvider = clock,
                VolumeArrivals = arrivals,
                VolumeFacts = (key, directory) => present(key, directory) with { IsReady = !Volatile.Read(ref absent) }
            }, Token);
        }

        void ThrowIfAbsent(string operation)
        {
            if (Volatile.Read(ref absent))
            {
                throw new IOException($"{operation} found no volume");
            }
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task QueuedStart_StillAwaited_SupersedesThePausedRecovery(bool withACancelledSibling)
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var production = await BeginRecoveryOfAnAbsentVolumeAsync(harness);
        var recovery = harness.WaitForRecoveryAsync('T');
        var start = harness.Index.StartWatchingAsync(Token);
        if (withACancelledSibling)
        {
            using var cancellation = new CancellationTokenSource();
            var sibling = harness.Index.StartWatchingAsync(cancellation.Token);
            await cancellation.CancelAsync();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => sibling.WaitAsync(Token));
        }

        production.Release();

        await RootResultAssertions.FailureAsync<IOException>(() => start.WaitAsync(Token));
        await recovery.WaitAsync(Token);
        Assert.AreEqual(WatchState.Faulted, harness.RootFor('T').Watch.State);
        Assert.IsTrue(harness.RootFor('T').Watch.IsRequested);
        Assert.HasCount(2, harness.Source.TargetsFor('T'), "the awaited start made its own source call");
    }

    [TestMethod]
    public async Task StartWithdrawnWhileAwaitingPreviousDrain_FailsWithCancellationBeforeRegistration()
    {
        var inner = new ScriptedWatchSource();
        var teardown = new TestGate();
        using var fixture = new SharedScanFixture(inner);
        var options = fixture.Options(fixture.Volume) with
        {
            MftSource = new MftIndexSource(fixture.Source.Producer,
                new HoldFirstDisposalSource(fixture.Source.WatchSource!, teardown))
        };
        await using var index = await FileIndex.OpenAsync(options, Token);
        await index.StartWatchingAsync(Token);

        var stop = index.StopWatchingAsync(Token);
        try
        {
            await teardown.Entered.WaitAsync(Token);

            var catchingUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            index.WatchStateChanged += change =>
            {
                if (change.Watch.State == WatchState.CatchingUp)
                {
                    catchingUp.TrySetResult();
                }
            };

            var start = index.StartWatchingAsync(Token);
            await catchingUp.Task.WaitAsync(Token);

            var secondStop = index.StopWatchingAsync(Token);
            teardown.Release();

            Assert.AreEqual(RootOperationOutcome.Succeeded, (await stop.WaitAsync(Token)).Outcome);
            Assert.AreEqual(RootOperationOutcome.Succeeded, (await secondStop.WaitAsync(Token)).Outcome);
            await RootResultAssertions.FailureAsync<OperationCanceledException>(() => start.WaitAsync(Token));
            Assert.HasCount(1, inner.Starts, "the withdrawn start must not reach the watch source");
        }
        finally
        {
            teardown.Release();
        }
    }

    sealed class HoldFirstDisposalSource(IIndexWatchSource inner, TestGate teardown) : IIndexWatchSource
    {
        int _starts;

        public async Task<IIndexVolumeWatch> StartAsync(IndexWatchTarget target, CancellationToken cancellationToken)
        {
            var handle = await inner.StartAsync(target, cancellationToken);
            return Interlocked.Increment(ref _starts) == 1 ? new HeldDisposalWatch(handle, teardown) : handle;
        }
    }

    sealed class HeldDisposalWatch(IIndexVolumeWatch inner, TestGate teardown) : IIndexVolumeWatch
    {
        public IAsyncEnumerable<WatchStreamItem> ReadAsync(CancellationToken cancellationToken) =>
            inner.ReadAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            teardown.MarkEntered();
            await teardown.WaitForReleaseAsync(CancellationToken.None);
            await inner.DisposeAsync();
        }
    }

    /// <summary>
    ///     Detaches the volume, faults its watch and returns the gate the recovery's first scan is held at, with
    ///     the lifecycle gate taken. Until the test clears it, every start fails as on an absent volume.
    /// </summary>
    async Task<TestGate> BeginRecoveryOfAnAbsentVolumeAsync(WatchHarness harness)
    {
        var production = harness.HoldNextProduction('T');
        harness.SetVolumeAbsent('T', absent: true);
        harness.Source.StartFailure = _ => new IOException("the start found no volume");
        harness.Source.WatchFor('T').FailVolume(new IOException("the volume was detached"));
        await harness.WaitForFaultAsync(WatchFaultKind.Volume, 'T').WaitAsync(Token);
        await production.Entered.WaitAsync(Token);
        return production;
    }

    /// <summary>The attempt the scan's queued consumer start runs, as its task.</summary>
    static Task PendingAttemptOf(FileIndex index)
    {
        var view = (FileIndex.IndexView)typeof(FileIndex)
            .GetField("_view", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(index)!;
        var attempt = (FileIndex.VolumeScan.ConsumerStart)typeof(FileIndex.VolumeScan)
            .GetField("_consumerStart", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(view.Scan)!;
        return attempt.Task;
    }

    /// <summary>Waits until <paramref name="attempt" /> has ended, however it ended.</summary>
    Task EndOfAsync(Task attempt) =>
        attempt.WaitAsync(Token).ContinueWith(static _ => { }, Token, TaskContinuationOptions.None, TaskScheduler.Default);
}
