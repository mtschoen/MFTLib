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
    [DataRow(false)]
    [DataRow(true)]
    public async Task QueuedStart_CancelledBehindABlockedCallbackBeforeItTookTheGate_LeavesTheRecoveryToResumeOnArrival(
        bool cancelAsynchronously)
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var production = await BeginRecoveryOfAnAbsentVolumeAsync(harness);
        var recovery = harness.WaitForRecoveryAsync('T');
        using var cancellation = new CancellationTokenSource();
        await using var blocked = new BlockedCallback(cancellation.Token, Token);
        try
        {
            var start = harness.Index.StartWatchingAsync(cancellation.Token);
            var attempt = PendingAttemptOf(harness.Index);
            await blocked.TriggerAsync(() => cancelAsynchronously
                ? cancellation.CancelAsync()
                : Task.Run(cancellation.Cancel, CancellationToken.None));
            Assert.IsTrue(cancellation.Token.IsCancellationRequested);
            Assert.IsFalse(start.IsCompleted);

            production.Release();
            await EndOfAsync(attempt);
            await harness.Clock.WaitForPauseAsync(Token);

            Assert.AreEqual(WatchState.Recovering, harness.RootFor('T').Watch.State,
                "the paused recovery kept its ticket");
            Assert.HasCount(1, harness.Source.TargetsFor('T'),
                "an attempt whose caller already cancelled made no source call");

            await blocked.ReleaseAsync();
            var cancelled = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => start.WaitAsync(Token));
            Assert.AreEqual(cancellation.Token, cancelled.CancellationToken);

            harness.Source.StartFailure = null;
            harness.SetVolumeAbsent('T', absent: false);
            harness.RaiseVolumeArrival();
            await recovery.WaitAsync(Token);
            Assert.IsTrue(harness.RootFor('T').Watch.IsRequested);
            Assert.AreEqual(WatchState.CatchingUp, harness.RootFor('T').Watch.State);
            Assert.HasCount(2, harness.Source.TargetsFor('T'), "only the recovery's restart reached the source");
        }
        finally
        {
            production.Release();
        }
    }

    [TestMethod]
    [DataRow("cancel")]
    [DataRow("stop")]
    public async Task QueuedStartOfASecondView_EndedBeforeItTookTheGate_LeavesTheFirstViewsRecovery(string mode)
    {
        await using var shared = await SharedAbsentRecovery.CreateAsync(Token);
        using var cancellation = new CancellationTokenSource();
        var start = shared.Source.StartWatchingAsync(cancellation.Token);
        var attempt = PendingAttemptOf(shared.Source);
        if (mode == "cancel")
        {
            await cancellation.CancelAsync();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => start.WaitAsync(Token));
        }
        else
        {
            Assert.AreEqual(RootOperationOutcome.Succeeded, (await shared.Source.StopWatchingAsync(Token)).Outcome);
        }

        shared.Production.Release();
        await EndOfAsync(attempt);
        await shared.Clock.WaitForPauseAsync(Token);

        if (mode == "stop")
        {
            await RootResultAssertions.FailureAsync<OperationCanceledException>(() => start.WaitAsync(Token));
        }

        await shared.AssertRecoveryResumesOnArrivalAsync(Token);
        Assert.IsFalse(shared.Source.Status.Watch.IsRequested);
    }

    [TestMethod]
    [DataRow("cancel")]
    [DataRow("dispose")]
    public async Task QueuedStartOfASecondView_CancelledOrDisposedBehindABlockedCallback_LeavesTheFirstViewsRecovery(
        string mode)
    {
        await using var shared = await SharedAbsentRecovery.CreateAsync(Token);
        using var cancellation = new CancellationTokenSource();
        var blockedToken = mode == "cancel" ? cancellation.Token : shared.Source.DisposalToken;
        await using var blocked = new BlockedCallback(blockedToken, Token);
        var start = shared.Source.StartWatchingAsync(mode == "cancel" ? cancellation.Token : Token);
        var attempt = PendingAttemptOf(shared.Source);
        await blocked.TriggerAsync(() => mode == "cancel"
            ? cancellation.CancelAsync()
            : shared.Source.DisposeAsync().AsTask());

        shared.Production.Release();
        await EndOfAsync(attempt);
        await shared.Clock.WaitForPauseAsync(Token);

        Assert.AreEqual(WatchState.Recovering, shared.Volume.Status.Watch.State, "the paused recovery kept its ticket");
        Assert.HasCount(1, shared.Watches.Starts, "an attempt whose only caller ended made no source call");

        await blocked.ReleaseAsync();
        if (mode == "cancel")
        {
            var cancelled = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => start.WaitAsync(Token));
            Assert.AreEqual(cancellation.Token, cancelled.CancellationToken);
            Assert.IsFalse(shared.Source.Status.Watch.IsRequested);
        }
        else
        {
            await RootResultAssertions.FailureAsync<OperationCanceledException>(() => start.WaitAsync(Token));
        }

        await shared.AssertRecoveryResumesOnArrivalAsync(Token);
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
    public async Task QueuedStart_CancelledSiblingBehindABlockedCallbackWithActiveSibling_SupersedesThePausedRecovery()
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        var production = await BeginRecoveryOfAnAbsentVolumeAsync(harness);
        var recovery = harness.WaitForRecoveryAsync('T');
        using var cancellation = new CancellationTokenSource();
        await using var blocked = new BlockedCallback(cancellation.Token, Token);
        try
        {
            var cancelledSibling = harness.Index.StartWatchingAsync(cancellation.Token);
            var activeSibling = harness.Index.StartWatchingAsync(Token);
            await blocked.TriggerAsync(cancellation.CancelAsync);
            Assert.IsTrue(cancellation.Token.IsCancellationRequested);

            production.Release();

            await RootResultAssertions.FailureAsync<IOException>(() => activeSibling.WaitAsync(Token));
            await recovery.WaitAsync(Token);
            Assert.AreEqual(WatchState.Faulted, harness.RootFor('T').Watch.State);
            Assert.IsTrue(harness.RootFor('T').Watch.IsRequested);
            Assert.HasCount(2, harness.Source.TargetsFor('T'), "the active sibling kept the attempt awaited");

            await blocked.ReleaseAsync();
            var cancelled = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                () => cancelledSibling.WaitAsync(Token));
            Assert.AreEqual(cancellation.Token, cancelled.CancellationToken);
        }
        finally
        {
            production.Release();
        }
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
    ///     Registers a blocking callback before and after the library's own registration on a token,
    ///     so whichever order callbacks run, one blocks before cancellation or disposal cleanup can run.
    /// </summary>
    sealed class BlockedCallback : IAsyncDisposable
    {
        readonly CancellationToken _token;
        readonly CancellationToken _testToken;
        readonly TestGate _gate = new();
        readonly CancellationTokenRegistration _before;
        CancellationTokenRegistration _after;
        Task _trigger = Task.CompletedTask;

        internal BlockedCallback(CancellationToken token, CancellationToken testToken)
        {
            _token = token;
            _testToken = testToken;
            _before = token.Register(Block);
        }

        internal Task TriggerAsync(Func<Task> action)
        {
            _after = _token.Register(Block);
            _trigger = action();
            return _gate.Entered.WaitAsync(_testToken);
        }

        internal Task ReleaseAsync()
        {
            _gate.Release();
            return _trigger.WaitAsync(_testToken);
        }

        void Block()
        {
            _gate.MarkEntered();
            _gate.WaitForRelease(_testToken);
        }

        public async ValueTask DisposeAsync()
        {
            _gate.Release();
            await _trigger.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.None,
                TaskScheduler.Default);
            await _after.DisposeAsync();
            await _before.DisposeAsync();
        }
    }

    sealed class SharedAbsentRecovery : IAsyncDisposable
    {
        readonly SharedScanFixture _fixture;
        readonly IndexDisposalScope _cleanup = new();
        readonly VolumeArrivalSignal _arrivals = new(new WatchHarness.CountingArrivalRegistration().Register);
        Task _recovery = Task.CompletedTask;
        bool _absent;

        SharedAbsentRecovery()
        {
            Watches = new ScriptedWatchSource();
            _fixture = new SharedScanFixture(Watches);
            Clock = new WatchHarness.RetryClock();
        }

        internal ScriptedWatchSource Watches { get; }
        internal WatchHarness.RetryClock Clock { get; }
        internal FileIndex Volume { get; private set; } = null!;
        internal FileIndex Source { get; private set; } = null!;
        internal TestGate Production { get; private set; } = null!;

        internal static async Task<SharedAbsentRecovery> CreateAsync(CancellationToken token)
        {
            var shared = new SharedAbsentRecovery();
            shared.Volume = shared._cleanup.Add(await shared.OpenAsync(shared._fixture.Volume, token));
            shared.Source = shared._cleanup.Add(await shared.OpenAsync(RootKey.FromDirectory(shared._fixture.SourcePath), token));
            await shared.Volume.StartWatchingAsync(token);
            shared._fixture.AfterProductionHold = () =>
            {
                if (Volatile.Read(ref shared._absent))
                {
                    throw new IOException("the scan found no volume");
                }
            };
            shared.Watches.StartFailure = _ => Volatile.Read(ref shared._absent)
                ? new IOException("the start found no volume")
                : null;
            shared.Production = shared._fixture.HoldProduction();
            Volatile.Write(ref shared._absent, true);
            shared.Watches.Watches.Single().FailVolume(new IOException("the volume was detached"));
            await shared.Production.Entered.WaitAsync(token);
            Assert.IsTrue(shared.Volume.TryGetRecoveryCompletionForTest(out var recovery));
            shared._recovery = recovery!;
            return shared;
        }

        Task<FileIndex> OpenAsync(RootKey root, CancellationToken token)
        {
            var options = _fixture.Options(root);
            var present = options.VolumeFacts!;
            return FileIndex.OpenAsync(options with
            {
                TimeProvider = Clock,
                VolumeArrivals = _arrivals,
                VolumeFacts = (key, directory) => present(key, directory) with { IsReady = !Volatile.Read(ref _absent) }
            }, token);
        }

        internal async Task AssertRecoveryResumesOnArrivalAsync(CancellationToken token)
        {
            Assert.AreEqual(WatchState.Recovering, Volume.Status.Watch.State, "the paused recovery kept its ticket");
            Volatile.Write(ref _absent, false);
            _arrivals.Raise();
            await _recovery.WaitAsync(token);
            Assert.AreEqual(WatchState.CatchingUp, Volume.Status.Watch.State);
            Assert.IsTrue(Volume.Status.Watch.IsRequested);
            Assert.HasCount(2, Watches.Starts, "only the recovery's restart reached the source");
        }

        public async ValueTask DisposeAsync()
        {
            Production.Release();
            await _cleanup.DisposeAsync();
            _fixture.Dispose();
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
