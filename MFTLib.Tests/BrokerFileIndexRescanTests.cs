using System.Collections.Concurrent;
using System.Threading.Channels;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     A <see cref="FileIndex" /> over volumes <c>T</c> and <c>U</c> on one in-process broker: the
///     index scans and watches every volume through its own pipes, so rescanning one volume
///     reopens that volume's watch channel and touches no other.
/// </summary>
[TestClass]
public sealed class BrokerFileIndexRescanTests
{
    [TestMethod]
    public async Task WatchCatchUpProgress_ReachesOneBeforeCaughtUp()
    {
        var clock = new FakeTimeProvider();
        var token = TestContext.CancellationToken;
        using var scenario = new BrokerScenario(token);
        await using var harness = scenario.CreateHarness(token, new ScriptedBrokerSeams { HostClock = clock });
        var source = new BrokerMftBlockProducer(harness.ConnectAsync).CreateIndexSource();
        await using var index = await scenario.OpenIndexAsync('T', source.Producer, source.WatchSource!, token);
        harness.SetTip('T', new UsnJournalCursor(7, 500));
        await ExerciseCatchUpAsync(index, harness, clock, token);
    }

    static async Task ExerciseCatchUpAsync(FileIndex index, ScriptedWatchBrokerHarness harness, FakeTimeProvider clock,
        CancellationToken token)
    {
        var observations = Channel.CreateUnbounded<(WatchChange Change, RootWatchStatus Status)>();
        index.WatchChanged += change =>
        {
            if (change.Watch.State == WatchState.NotStarted)
            {
                return;
            }

            try
            {
                observations.Writer.TryWrite((change, index.Status.Watch));
            }
            catch (Exception exception)
            {
                observations.Writer.TryComplete(exception);
            }
        };

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.StartWatchingAsync(token)).Outcome);
        var initial = await observations.Reader.ReadAsync(token);
        Assert.AreEqual(WatchState.CatchingUp, initial.Change.Watch.State);
        Assert.IsNull(initial.Change.Watch.CatchUpFraction);
        var run = await harness.Watch('T').RunAsync(1);
        Assert.AreEqual(new UsnJournalCursor(7, 100), run.Since);

        run.Push(42, "first.txt", 200);
        var version = await AssertProgressAsync(0.25, initial.Change.Watch.Version + 1);
        Assert.HasCount(1, index.Search(new SearchQuery("first.txt", NameMatchMode.Exact), token));

        clock.Advance(TimeSpan.FromMilliseconds(250));
        run.Push(43, "second.txt", 350);
        version = await AssertProgressAsync(0.625, version + 1);

        var catchUp = index.WaitForCatchUpAsync(token);
        var terminal = new TaskCompletionSource<(bool WaitPending, int AppliedRows)>(TaskCreationOptions.RunContinuationsAsynchronously);
        index.WatchChanged += change =>
        {
            if (change.Watch.CatchUpFraction is 1.0)
            {
                try
                {
                    terminal.TrySetResult((!catchUp.IsCompleted, index.Search(new SearchQuery("tip.txt", NameMatchMode.Exact), token).Count));
                }
                catch (Exception exception)
                {
                    terminal.TrySetException(exception);
                }
            }
        };
        run.Push(44, "tip.txt", 550);
        version = await AssertProgressAsync(1.0, version + 1);
        var completedReplay = await terminal.Task.WaitAsync(token);
        Assert.IsTrue(completedReplay.WaitPending, "The completion sample cannot settle the catch-up wait.");
        Assert.AreEqual(1, completedReplay.AppliedRows, "The tip-crossing batch is visible at completion.");
        var settled = await observations.Reader.ReadAsync(token);
        Assert.AreEqual(WatchState.CaughtUp, settled.Change.Watch.State);
        Assert.AreEqual(++version, settled.Change.Watch.Version);
        Assert.IsNull(settled.Change.Watch.CatchUpFraction);
        Assert.IsNull(settled.Change.Fault);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await catchUp).Outcome);

        var applied = ChangeSignal.WhenApplied(index, "live.txt", token);
        run.Push(45, "live.txt", 600);
        await applied;
        Assert.IsNull(index.Status.Watch.CatchUpFraction);
        Assert.AreEqual(version, index.Status.Watch.Version);
        Assert.IsFalse(observations.Reader.TryRead(out _));

        async Task<long> AssertProgressAsync(double expectedFraction, long expectedVersion)
        {
            var observation = await observations.Reader.ReadAsync(token);
            Assert.AreEqual(WatchState.CatchingUp, observation.Change.Watch.State);
            Assert.AreEqual(expectedFraction, observation.Change.Watch.CatchUpFraction);
            Assert.AreEqual(expectedVersion, observation.Change.Watch.Version);
            Assert.AreEqual(observation.Change.Watch, observation.Status);
            Assert.IsNull(observation.Change.Fault);
            return observation.Change.Watch.Version;
        }
    }

    [TestMethod]
    public async Task RescanOfT_OverBroker_ReopensOnlyTsChannel()
    {
        using var scenario = new BrokerScenario(TestContext.CancellationToken);
        await using var harness = scenario.CreateHarness(TestContext.CancellationToken);
        var token = harness.CancellationToken;
        var source = new BrokerMftBlockProducer(harness.ConnectAsync).CreateIndexSource();
        await using var indexT = await scenario.OpenIndexAsync('T', source.Producer, source.WatchSource!, token);
        await using var indexU = await scenario.OpenIndexAsync('U', source.Producer, source.WatchSource!, token);
        var set = new FileIndexSet([indexT, indexU]);
        await indexT.StartWatchingAsync(token);
        await indexU.StartWatchingAsync(token);
        var firstT = await harness.Watch('T').RunAsync(1);
        var firstU = await harness.Watch('U').RunAsync(1);
        var scanning = scenario.HoldSecondScanOfT();

        var rescan = indexT.RescanAsync(token);
        await scanning.Entered.WaitAsync(TestContext.CancellationToken);

        try
        {
            Assert.IsFalse(firstT.Cancelled.IsCompleted, "T's scan and watch channels coexist during production");
            var appliedDuringScan = ChangeSignal.WhenApplied(indexT, "t-during.txt", TestContext.CancellationToken);
            firstT.Push(42, "t-during.txt", 200);
            await appliedDuringScan;
            Assert.HasCount(1, set.Search(new SearchQuery("t-during.txt", NameMatchMode.Exact), token));
            var appliedOnU = ChangeSignal.WhenApplied(indexU, "during.txt", TestContext.CancellationToken);
            firstU.Push(40, "during.txt", 200);
            await appliedOnU;
            Assert.IsFalse(firstU.Cancelled.IsCompleted, "U's channel stays open through T's rescan");
            Assert.IsFalse(rescan.IsCompleted, "the rescan is held inside T's scan");
        }
        finally
        {
            scanning.Release();
        }
        await rescan.WaitAsync(TestContext.CancellationToken);
        await firstT.Cancelled.WaitAsync(TestContext.CancellationToken);

        var secondT = await harness.Watch('T').RunAsync(2);
        Assert.AreEqual(2, harness.Watch('T').StartedCount);
        Assert.AreEqual(1, harness.Watch('U').StartedCount, "U's channel was never reopened");
        Assert.AreEqual(ScriptedWatchBrokerHarness.DefaultTip, secondT.Since, "T reopens from its fresh block's cursor");
        Assert.HasCount(1, set.Search(new SearchQuery("scan-2.txt", NameMatchMode.Exact), token));
        Assert.HasCount(1, set.Search(new SearchQuery("scan-1.txt", NameMatchMode.Exact), token), "only U's first scan is left");
        Assert.IsNull(indexT.Status.Watch.FailureMessage);
        Assert.IsNull(indexU.Status.Watch.FailureMessage);
        var appliedOnT = ChangeSignal.WhenApplied(indexT, "after.txt", TestContext.CancellationToken);
        secondT.Push(41, "after.txt", 300);
        await appliedOnT;
        await indexT.StopWatchingAsync(token);
        await indexU.StopWatchingAsync(token);
    }

    [TestMethod]
    public async Task StartWatchingAsync_WaitsForTheBrokerConnection_AndARescanNeedsNoDeliveredItem()
    {
        using var scenario = new BrokerScenario(TestContext.CancellationToken);
        await using var harness = scenario.CreateHarness(TestContext.CancellationToken);
        var token = harness.CancellationToken;
        var producer = new BrokerMftBlockProducer(harness.ConnectAsync);
        var connect = harness.ConnectAsync;
        var connectGate = new TestGate();
        var source = new BrokerIndexWatchSource(async connectToken =>
        {
            connectGate.MarkEntered();
            await connectGate.WaitForReleaseAsync(connectToken);
            return await connect(connectToken);
        });
        try
        {
            await using var index = await scenario.OpenIndexAsync('T', producer.CreateIndexSource().Producer, source, token);

            var start = index.StartWatchingAsync(token);
            await connectGate.Entered.WaitAsync(TestContext.CancellationToken);
            Assert.IsFalse(start.IsCompleted, "StartWatchingAsync completed before the broker connected.");

            connectGate.Release();
            await start.WaitAsync(TestContext.CancellationToken);
            await index.RescanAsync(token);

            Assert.IsNull(index.Status.Watch.FailureMessage);
            await index.StopWatchingAsync(token);
        }
        finally
        {
            connectGate.Release();
        }
    }

    [TestMethod]
    public async Task StartWatchingAsync_WhenTheBrokerConnectionFails_ReportsFailureAndLeavesTheIndexStartable()
    {
        using var scenario = new BrokerScenario(TestContext.CancellationToken);
        await using var harness = scenario.CreateHarness(TestContext.CancellationToken);
        var token = harness.CancellationToken;
        var producer = new BrokerMftBlockProducer(harness.ConnectAsync);
        var connect = harness.ConnectAsync;
        var connectionFailure = new IOException("the broker pipe is gone");
        var connectAttempts = 0;
        var source = new BrokerIndexWatchSource(connectToken => Interlocked.Increment(ref connectAttempts) == 1
            ? Task.FromException<BrokerProcess>(connectionFailure)
            : connect(connectToken));
        await using var index = await scenario.OpenIndexAsync('T', producer.CreateIndexSource().Producer, source, token);

        var failure = await RootResultAssertions.FailureAsync<IOException>(() => index.StartWatchingAsync(token));

        Assert.AreSame(connectionFailure, failure);
        Assert.AreEqual(WatchState.Faulted, index.Status.Watch.State);
        await index.StopWatchingAsync(token);
        await index.StartWatchingAsync(token);
        await index.RescanAsync(token);
        Assert.IsNull(index.Status.Watch.FailureMessage);
        await index.StopWatchingAsync(token);
    }

    [TestMethod]
    public async Task StartWatchingAsync_CancelledWhileTheBrokerConnects_ThrowsAndLeavesTheIndexStartable()
    {
        using var scenario = new BrokerScenario(TestContext.CancellationToken);
        await using var harness = scenario.CreateHarness(TestContext.CancellationToken);
        var token = harness.CancellationToken;
        var producer = new BrokerMftBlockProducer(harness.ConnectAsync);
        var connect = harness.ConnectAsync;
        var connectGate = new TestGate();
        var connectAttempts = 0;
        var source = new BrokerIndexWatchSource(async connectToken =>
        {
            if (Interlocked.Increment(ref connectAttempts) == 1)
            {
                connectGate.MarkEntered();
                await connectGate.WaitForReleaseAsync(connectToken);
            }

            return await connect(connectToken);
        });
        try
        {
            await using var index = await scenario.OpenIndexAsync('T', producer.CreateIndexSource().Producer, source, token);
            using var startCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);

            var start = index.StartWatchingAsync(startCancellation.Token);
            await connectGate.Entered.WaitAsync(TestContext.CancellationToken);
            await startCancellation.CancelAsync();

            await Assert.ThrowsAsync<OperationCanceledException>(() => start).WaitAsync(TestContext.CancellationToken);
            await index.StartWatchingAsync(token);
            await index.RescanAsync(token);
            Assert.IsNull(index.Status.Watch.FailureMessage);
            await index.StopWatchingAsync(token);
        }
        finally
        {
            connectGate.Release();
        }
    }

    /// <summary>
    ///     Volumes <c>T</c> and <c>U</c> scanned by the in-process host, each scan naming its one file
    ///     after the volume's scan number, so a test can tell which scan produced a block.
    /// </summary>
    sealed class BrokerScenario(CancellationToken testToken) : IDisposable
    {
        readonly TempDirectory _cache = new("broker-rescan", create: false);
        readonly TempDirectory _roots = new("broker-rescan-roots");
        readonly ConcurrentDictionary<VolumeKey, int> _scans = new();
        TestGate? _heldScanOfT;

        public void Dispose()
        {
            _heldScanOfT?.Release();
            try
            {
                _cache.Dispose();
            }
            finally
            {
                _roots.Dispose();
            }
        }

        public ScriptedWatchBrokerHarness CreateHarness(CancellationToken cancellationToken, ScriptedBrokerSeams? seams = null) =>
            new(cancellationToken, scanVolume: Scan, seams: seams);

        /// <summary>Parks T's second scan inside the host until the returned gate is released.</summary>
        public TestGate HoldSecondScanOfT() => _heldScanOfT = new TestGate();

        // Each drive roots at its own directory: the members of a set must not nest.
        string DriveDirectory(char drive) => Directory.CreateDirectory(Path.Combine(_roots.Path, drive.ToString())).FullName;

        public Task<FileIndex> OpenIndexAsync(char drive, MftBlockProducer producer, IIndexWatchSource watchSource,
            CancellationToken token)
        {
            return FileIndex.OpenAsync(new FileIndexOptions
            {

                CacheDirectory = _cache.Path,
                CacheMode = CacheMode.Disabled,
                MftSource = new MftIndexSource(producer, watchSource)
            }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey(drive), DriveDirectory(drive), drive == 'T' ? 123u : 456u)), token);
        }

        IEnumerable<IReadOnlyList<MftRecord>> Scan(VolumeKey volume, ParseThreadAllowance parseThreads,
            BlockWriteReporting reporting,
            MftScanOptions scanOptions, Action<long> recordsOmitted, CancellationToken cancellationToken)
        {
            var scanNumber = _scans.AddOrUpdate(volume, 1, (_, count) => count + 1);
            if (volume == new VolumeKey('T') && scanNumber == 2 && _heldScanOfT is { } held)
            {
                held.MarkEntered();
                held.WaitForRelease(testToken);
            }

            yield return [new MftRecord(5, 5, new MftRecordFields(3), "."),
                new MftRecord(20, 5, new MftRecordFields(1), $"scan-{scanNumber}.txt")];
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
