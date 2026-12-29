using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.CheckpointLossFixture;
using static MFTLib.Tests.TestSupport.JournalWindows;

namespace MFTLib.Tests.Index;

/// <summary>
///     A cache-only open adopts a block despite a lost journal checkpoint rather than failing
///     the root (see <see cref="FileIndexCheckpointLossLifetimeTests" />), because a cache-only
///     open never watches and the block is still a correct snapshot as of its age. But starting a
///     live watch from that block's cursor would resume from a position the journal no longer
///     holds, so <see cref="FileIndex.StartWatchingAsync" /> refuses such
///     a root and says why, recording the watch as requested the way a start whose source threw
///     does. A successful <see cref="FileIndex.RescanAsync" /> writes a
///     fresh cursor, clears the refusal, and starts the requested watch. The journal
///     read is swapped out through <c>JournalIsolation.OverrideJournalWindow</c>, so these
///     run on every platform and never touch a real volume.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class FileIndexCacheOnlyUnresumableWatchTests : IDisposable
{
    public TestContext TestContext { get; set; } = null!;

    CheckpointLossFixture _fixture = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestInitialize]
    public void Initialize() => _fixture = new CheckpointLossFixture('T', 'U');

    public void Dispose() => _fixture.Dispose();

    /// <summary>
    ///     Starts a root whose block is unresumable and returns the refusal the consumer sees.
    ///     The refusal leaves the watch requested, so a stop or a rescan applies afterwards.
    /// </summary>
    static async Task<JournalCheckpointUnresumableException> RefuseStartAsync(FileIndex index, CancellationToken token)
    {
        var refusal = await RootResultAssertions.FailureAsync<JournalCheckpointUnresumableException>(
            () => index.StartWatchingAsync(token));
        Assert.Contains("RescanAsync", refusal.Message);
        return refusal;
    }

    [TestMethod]
    public async Task StartWatchingAsync_RefusesTheUnresumableRootAndWatchesTheHealthyOne()
    {
        var rootT = _fixture.Root();
        var rootU = _fixture.Root('U');
        await _fixture.Seed(_fixture.Options(root: rootT), TestContext.CancellationToken);
        await _fixture.Seed(_fixture.Options(root: rootU), TestContext.CancellationToken);

        var source = new ScriptedWatchSource();
        using var journals = ForVolumes(new Dictionary<VolumeKey, SyntheticJournalWindow> { [new VolumeKey('T')] = TrimmedWindow, [new VolumeKey('U')] = HealthyWindow });
        await using var indexT = await FileIndex.OpenAsync(
            _fixture.Options(watchSource: source.IndexSource, cacheMode: CacheMode.ExistingOnly, root: rootT), Token);
        await using var indexU = await FileIndex.OpenAsync(
            _fixture.Options(watchSource: source.IndexSource, cacheMode: CacheMode.ExistingOnly, root: rootU), Token);

        // Both roots are adopted (cache-only never fails a root for a lost checkpoint alone).
        Assert.AreEqual(RootState.Ready, indexT.Status.State);
        Assert.AreEqual(RootState.Ready, indexU.Status.State);
        Assert.IsNotNull(indexT.Status.Watch.CheckpointLoss);
        Assert.IsNull(indexU.Status.Watch.CheckpointLoss);

        await RefuseStartAsync(indexT, Token);
        await indexU.StartWatchingAsync(Token);

        Assert.AreEqual('U', source.Starts.Single().Volume,
            "the root whose checkpoint could not be resumed must never reach the watch source");

        var unresumable = indexT.Status;
        Assert.IsNotNull(unresumable.Watch.FailureMessage, "the refusal must be reported, not silent");
        Assert.Contains("RescanAsync", unresumable.Watch.FailureMessage);
        Assert.AreEqual(WatchState.Faulted, unresumable.Watch.State);

        var healthy = indexU.Status;
        Assert.IsNull(healthy.Watch.FailureMessage);
        Assert.AreEqual(WatchState.CatchingUp, healthy.Watch.State);

        await source.WatchFor('U').Queue(new JournalBatch(
            [WatchHarness.Create(recordNumber: 9, "after.txt")], Cursor: new UsnJournalCursor(CachedJournalIdentifier, 9_500), []));
        Assert.AreEqual(9_500L, indexU.RootEntry(TestContext.CancellationToken).RootBlock.Block.Header.UsnNextUsn);

        await indexU.StopWatchingAsync(Token);
    }

    /// <summary>
    ///     A refusal leaves the watch requested, so the rescan that replaces the block clears the
    ///     refusal and starts the watch from the fresh cursor, exactly as it would after a start
    ///     whose source threw.
    /// </summary>
    [TestMethod]
    public async Task RescanAsync_OnTheUnresumableRoot_ClearsTheRefusalAndStartsTheRequestedWatch()
    {
        var rootT = _fixture.Root();
        var rootU = _fixture.Root('U');
        await _fixture.Seed(_fixture.Options(root: rootT), TestContext.CancellationToken);
        await _fixture.Seed(_fixture.Options(root: rootU), TestContext.CancellationToken);

        var source = new ScriptedWatchSource();
        using var journals = ForVolumes(new Dictionary<VolumeKey, SyntheticJournalWindow> { [new VolumeKey('T')] = TrimmedWindow, [new VolumeKey('U')] = HealthyWindow });
        await using var indexT = await FileIndex.OpenAsync(
            _fixture.Options(watchSource: source.IndexSource, cacheMode: CacheMode.ExistingOnly, root: rootT), Token);
        await using var indexU = await FileIndex.OpenAsync(
            _fixture.Options(watchSource: source.IndexSource, cacheMode: CacheMode.ExistingOnly, root: rootU), Token);
        await indexU.StartWatchingAsync(Token);
        await RefuseStartAsync(indexT, Token);
        Assert.IsTrue(indexT.Status.Watch.IsRequested,
            "a refused start records the request, as a start whose source threw does");

        await indexT.RescanAsync(Token);

        Assert.AreEqual(new IndexWatchTarget(new VolumeKey('T'), new UsnJournalCursor(CachedJournalIdentifier, CachedNextUsn)), source.TargetsFor('T').Single(),
            "the rescan starts the requested watch from the fresh cursor");
        var recovered = indexT.Status;
        Assert.AreEqual(BlockOrigin.ProducedByScan, recovered.Block!.Origin);
        Assert.IsNull(recovered.Watch.CheckpointLoss, "the rescan replaced the block the report described");
        Assert.IsNull(recovered.Watch.FailureMessage);
        Assert.IsTrue(recovered.Watch.IsRequested);
        Assert.AreEqual(WatchState.CatchingUp, indexT.Status.Watch.State);
        await source.WatchFor('T').Queue(new JournalBatch(
            [WatchHarness.Create(recordNumber: 9, "after.txt")], Cursor: new UsnJournalCursor(CachedJournalIdentifier, 5_000), []));
        Assert.AreEqual(5_000L, indexT.RootEntry(TestContext.CancellationToken).RootBlock.Block.Header.UsnNextUsn);

        await indexT.StopWatchingAsync(Token);
        await indexU.StopWatchingAsync(Token);
    }

    /// <summary>
    ///     A rescan whose producer returns no block replaces nothing and reports a failed result
    ///     carrying <see cref="InvalidOperationException" /> with the producer's failure, and the root's
    ///     refusal survives exactly as it was: the old, still-unresumable block is not started, and
    ///     the message explaining why is not cleared.
    /// </summary>
    [TestMethod]
    public async Task RescanAsync_OnTheUnresumableRoot_WhenTheProducerReturnsNoBlock_ReportsFailureAndLeavesTheRefusalIntact()
    {
        var rootT = _fixture.Root();
        var rootU = _fixture.Root('U');
        await _fixture.Seed(_fixture.Options(root: rootT), TestContext.CancellationToken);
        await _fixture.Seed(_fixture.Options(root: rootU), TestContext.CancellationToken);

        var scanFailure = new IOException("synthetic scan failure for T");
        Task<MftBlockProduceResult> Producer(MftBlockProduceRequest request, CancellationToken token)
        {
            // The producer throws, and the scanning code turns that into a scan with no block.
            return char.ToUpperInvariant((request.Volume).Letter) == 'T'
                ? throw scanFailure
                : ProduceMftShapedBlock(request, token);
        }

        var source = new ScriptedWatchSource();
        using var journals = ForVolumes(new Dictionary<VolumeKey, SyntheticJournalWindow> { [new VolumeKey('T')] = TrimmedWindow, [new VolumeKey('U')] = HealthyWindow });
        await using var indexT = await FileIndex.OpenAsync(
            _fixture.Options(Producer, source.IndexSource, CacheMode.ExistingOnly, rootT), Token);
        await using var indexU = await FileIndex.OpenAsync(
            _fixture.Options(Producer, source.IndexSource, CacheMode.ExistingOnly, rootU), Token);
        await indexU.StartWatchingAsync(Token);
        await RefuseStartAsync(indexT, Token);

        var before = indexT.Status;
        Assert.IsNotNull(before.Watch.FailureMessage);
        Assert.AreEqual(WatchState.Faulted, before.Watch.State);
        Assert.IsNotNull(before.Watch.CheckpointLoss);

        var failure = await RootResultAssertions.FailureAsync<InvalidOperationException>(
            () => indexT.RescanAsync(Token));

        Assert.AreSame(scanFailure, failure.InnerException);
        Assert.IsEmpty(source.TargetsFor('T'),
            "a failed rescan must not start the cursor the journal still cannot resume");

        var after = indexT.Status;
        Assert.AreEqual("synthetic scan failure for T", after.Failure?.Message);
        Assert.IsNotNull(after.Watch.FailureMessage, "the refusal must stay reported after a failed scan");
        Assert.Contains("RescanAsync", after.Watch.FailureMessage);
        Assert.AreEqual(WatchState.Faulted, after.Watch.State);
        Assert.IsNotNull(after.Watch.CheckpointLoss, "the block did not change, so the original loss still explains it");
        Assert.AreEqual(before.Watch.CheckpointLoss, after.Watch.CheckpointLoss);

        // U is unaffected by T's failed rescan.
        await source.WatchFor('U').Queue(new JournalBatch(
            [WatchHarness.Create(recordNumber: 9, "u.txt")], Cursor: new UsnJournalCursor(CachedJournalIdentifier, 9_000), []));
        Assert.AreEqual(9_000L, indexU.RootEntry(TestContext.CancellationToken).RootBlock.Block.Header.UsnNextUsn);

        await indexU.StopWatchingAsync(Token);
    }

    /// <summary>
    ///     A scripted producer replaces a cached MFT block with an unwatchable block on rescan.
    ///     The restart defensively withdraws the request
    ///     and faults a wait issued between the retired watch and that restart.
    /// </summary>
    [TestMethod]
    public async Task RescanAsync_ThatReplacesAWatchedBlockWithAnUnwatchableOne_WithdrawsTheRequestAndFaultsTheWait()
    {
        var rootT = _fixture.Root();
        await _fixture.Seed(_fixture.Options(root: rootT), TestContext.CancellationToken);
        var source = new ScriptedWatchSource();
        using var journals = ForVolumes(new Dictionary<VolumeKey, SyntheticJournalWindow> { [new VolumeKey('T')] = HealthyWindow });
        BlockFile? producedBlock = null;
        var index = await FileIndex.OpenAsync(_fixture.Options(async (request, cancellationToken) =>
        {
            var result = await ProduceMftShapedBlock(request, cancellationToken);
            producedBlock = result.Block;
            return result;
        }, source.IndexSource, root: rootT), Token);
        index.Hooks.PublishInsideWriteGate = () => producedBlock?.Header.ProducerKind = ProducerKind.Walk;
        try
        {
            Assert.AreEqual(ProducerKind.Mft, index.HeaderOf().ProducerKind, "the cached MFT block warm-started");
            await index.StartWatchingAsync(Token);
            Task<RootOperationResult>? wait = null;
            index.Hooks.BeforeRestartDecision = () => wait ??= index.WaitForCatchUpAsync(CancellationToken.None);

            await RootResultAssertions.FailureAsync<InvalidOperationException>(() => index.RescanAsync(Token));

            Assert.IsNotNull(wait);
            var failure = await RootResultAssertions.FailureAsync<InvalidOperationException>(
                () => wait.WaitAsync(TestContext.CancellationToken));
            Assert.Contains("no MFT-backed block", failure.Message);
            var status = index.Status;
            Assert.AreEqual(ProducerKind.Walk, index.HeaderOf().ProducerKind);
            Assert.IsFalse(status.Watch.IsRequested);
            Assert.AreEqual(WatchState.NotStarted, status.Watch.State);
            Assert.HasCount(1, source.TargetsFor('T'));
        }
        finally
        {
            // Disposed explicitly, after the restart seam that captures the index can no longer run.
            await index.DisposeAsync();
        }
    }

    /// <summary>
    ///     The same rescan over a watch that had already faulted on its channel, which the rescan
    ///     retains until the restart: the restart supersedes that faulted watch with its failure,
    ///     so the root reads exactly as it does after a healthy watch.
    /// </summary>
    [TestMethod]
    public async Task RescanAsync_ThatReplacesAChannelFaultedWatchsBlockWithAnUnwatchableOne_ReadsNotStarted()
    {
        var rootT = _fixture.Root();
        await _fixture.Seed(_fixture.Options(root: rootT), TestContext.CancellationToken);
        var source = new ScriptedWatchSource();
        using var journals = ForVolumes(new Dictionary<VolumeKey, SyntheticJournalWindow> { [new VolumeKey('T')] = HealthyWindow });
        BlockFile? producedBlock = null;
        await using var index = await FileIndex.OpenAsync(_fixture.Options(async (request, cancellationToken) =>
        {
            var result = await ProduceMftShapedBlock(request, cancellationToken);
            producedBlock = result.Block;
            return result;
        }, source.IndexSource, root: rootT), Token);
        index.Hooks.PublishInsideWriteGate = () => producedBlock?.Header.ProducerKind = ProducerKind.Walk;
        var channelFaulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        index.OnWatchFault(fault =>
        {
            if (fault.Kind == WatchFaultKind.Channel)
            {
                channelFaulted.TrySetResult();
            }
        });
        await index.StartWatchingAsync(Token);
        source.WatchFor('T').LoseChannel(new IOException("the channel went away"));
        await channelFaulted.Task.WaitAsync(TestContext.CancellationToken);
        Assert.AreEqual(WatchState.Faulted, index.Status.Watch.State);

        await RootResultAssertions.FailureAsync<InvalidOperationException>(() => index.RescanAsync(Token));

        var status = index.Status;
        Assert.AreEqual(ProducerKind.Walk, index.HeaderOf().ProducerKind);
        Assert.IsFalse(status.Watch.IsRequested);
        Assert.AreEqual(WatchState.NotStarted, status.Watch.State);
        Assert.IsNull(status.Watch.FailureMessage, "the superseded watch's channel failure no longer describes the volume");
        await RootResultAssertions.NotApplicableAsync(() => index.WaitForCatchUpAsync(Token));
        await RootResultAssertions.NotApplicableAsync(() => index.StopWatchingAsync(Token));
        Assert.HasCount(1, source.TargetsFor('T'));
    }

    [TestMethod]
    public async Task RescanAsync_CacheOnlyRefusalGivesWayToLostCatchUpThenClearsWhenCatchUpHolds()
    {
        var root = _fixture.Root();
        await _fixture.Seed(_fixture.Options(root: root), Token);
        var source = new ScriptedWatchSource();
        var attempts = new Queue<WatchHarnessScan>([
            new(CatchUpLossTestSupport.StandardCatchUpLoss('T')),
            new(Failure: new IOException("retry produced no block")),
            new()
        ]);
        using var journals = Journal(firstUsn: CachedNextUsn + 500, nextUsn: CachedNextUsn + 4_000);
        await using var index = await FileIndex.OpenAsync(_fixture.Options(async (request, cancellationToken) =>
        {
            var attempt = attempts.Dequeue();
            if (attempt.Failure is { } failure)
            {
                throw failure;
            }
            var result = await ProduceMftShapedBlock(request, cancellationToken);
            return result with { CatchUpLoss = attempt.CatchUpLoss };
        }, source.IndexSource, CacheMode.ExistingOnly, root), Token);

        var refusal = await RefuseStartAsync(index, Token);
        Assert.Contains("cache-only open adopted", refusal.Message);
        await RootResultAssertions.FailureAsync<InvalidOperationException>(() => index.RescanAsync(Token));
        var lost = await RefuseStartAsync(index, Token);
        Assert.Contains("1 scans in a row lost their journal catch-up", lost.Message);
        Assert.AreEqual(lost.Message, index.Status.Watch.FailureMessage);

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.RescanAsync(Token)).Outcome);
        Assert.IsNull(index.Status.Watch.FailureMessage);
        Assert.AreEqual(WatchState.CatchingUp, index.Status.Watch.State);
        Assert.HasCount(1, source.Starts);
    }

    [TestMethod]
    public async Task StartWatchingAsync_StoppedBeforeTakingLifecycleGate_DoesNotRecordARefusal()
    {
        var root = _fixture.Root();
        await _fixture.Seed(_fixture.Options(root: root), Token);
        var source = new ScriptedWatchSource();
        var production = new TestGate();
        var scanFailure = new IOException("rescan failed without replacing the block");
        using var journals = ForVolumes(new Dictionary<VolumeKey, SyntheticJournalWindow> { [new VolumeKey('T')] = TrimmedWindow });
        await using var index = await FileIndex.OpenAsync(_fixture.Options(async (_, cancellationToken) =>
        {
            production.MarkEntered();
            await production.WaitForReleaseAsync(cancellationToken);
            throw scanFailure;
        }, source.IndexSource, CacheMode.ExistingOnly, root), Token);
        Assert.IsNotNull(index.Status.Watch.CheckpointLoss);

        var rescan = index.RescanAsync(Token);
        Task<RootOperationResult> start;
        try
        {
            await production.Entered.WaitAsync(Token);
            start = index.StartWatchingAsync(Token);
            Assert.IsTrue(index.Status.Watch.IsRequested);
            Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.StopWatchingAsync(Token)).Outcome);
        }
        finally
        {
            production.Release();
        }

        var failure = await RootResultAssertions.FailureAsync<InvalidOperationException>(() => rescan);
        Assert.AreSame(scanFailure, failure.InnerException);
        var startResult = await start;
        Assert.AreEqual(WatchState.NotStarted, index.Status.Watch.State);
        Assert.IsNull(index.Status.Watch.FailureMessage);
        await RootResultAssertions.NotApplicableAsync(() => index.WaitForCatchUpAsync(Token));
        Assert.AreEqual(RootOperationOutcome.Failed, startResult.Outcome);
        Assert.IsInstanceOfType<OperationCanceledException>(startResult.Exception);
    }

    [TestMethod]
    public async Task StartWatchingAsync_WhenTheOnlyMftRootIsUnresumable_RefusesItAndReportsIt()
    {
        var rootT = _fixture.Root();
        await _fixture.Seed(_fixture.Options(root: rootT), TestContext.CancellationToken);

        var source = new ScriptedWatchSource();
        using var journals = ForVolumes(new Dictionary<VolumeKey, SyntheticJournalWindow> { [new VolumeKey('T')] = TrimmedWindow });
        await using var index = await FileIndex.OpenAsync(
            _fixture.Options(watchSource: source.IndexSource, cacheMode: CacheMode.ExistingOnly, root: rootT), Token);

        var refusal = await RefuseStartAsync(index, Token);

        Assert.IsEmpty(source.Starts, "no root survived to reach the watch source");
        var status = index.Status;
        Assert.AreEqual(refusal.Message, status.Watch.FailureMessage);
        Assert.AreEqual(WatchState.Faulted, status.Watch.State);

        // The refusal records the request, so a stop withdraws it without reporting the refusal again,
        // which the start already reported; after that there is nothing left to stop.
        Assert.IsTrue(status.Watch.IsRequested);
        await index.StopWatchingAsync(Token);
        var stopped = index.Status;
        Assert.IsFalse(stopped.Watch.IsRequested);
        Assert.AreEqual(WatchState.NotStarted, stopped.Watch.State);
        await RootResultAssertions.NotApplicableAsync(() => index.StopWatchingAsync(Token));
    }

    [TestMethod]
    public async Task WaitForCatchUpAsync_AfterCacheOnlyRefusal_ReturnsTheRefusal()
    {
        var root = _fixture.Root();
        await _fixture.Seed(_fixture.Options(root: root), Token);
        var source = new ScriptedWatchSource();
        using var journals = Journal(firstUsn: CachedNextUsn + 500, nextUsn: CachedNextUsn + 4_000);
        await using var index = await FileIndex.OpenAsync(
            _fixture.Options(watchSource: source.IndexSource, cacheMode: CacheMode.ExistingOnly, root: root), Token);
        var refusal = await RefuseStartAsync(index, Token);

        var failure = await RootResultAssertions.FailureAsync<JournalCheckpointUnresumableException>(
            () => index.WaitForCatchUpAsync(Token));

        Assert.AreSame(refusal, failure);
    }

    [TestMethod]
    public async Task StartWatchingAsync_SourceFailureAfterRescanClearedRefusal_IsNotUnresumable()
    {
        var root = _fixture.Root();
        await _fixture.Seed(_fixture.Options(root: root), Token);
        var source = new ScriptedWatchSource();
        using var journals = Journal(firstUsn: CachedNextUsn + 500, nextUsn: CachedNextUsn + 4_000);
        await using var index = await FileIndex.OpenAsync(
            _fixture.Options(watchSource: source.IndexSource, cacheMode: CacheMode.ExistingOnly, root: root), Token);
        var refusedStart = await index.StartWatchingAsync(Token);
        Assert.AreEqual(RootOperationOutcome.Failed, refusedStart.Outcome);
        var refusal = refusedStart.Exception;
        Assert.IsNotNull(refusal);

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.RescanAsync(Token)).Outcome);
        Assert.AreEqual(WatchState.CatchingUp, index.Status.Watch.State);
        Assert.HasCount(1, source.Starts);
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.StopWatchingAsync(Token)).Outcome);
        var sourceFailure = new IOException("the watch channel could not connect");
        source.FailNextStart(sourceFailure);

        var failure = await RootResultAssertions.FailureAsync<IOException>(() => index.StartWatchingAsync(Token));

        Assert.AreSame(sourceFailure, failure);
        Assert.HasCount(2, source.Starts);
        Assert.AreSame(refusal, refusedStart.Exception);
    }
}
