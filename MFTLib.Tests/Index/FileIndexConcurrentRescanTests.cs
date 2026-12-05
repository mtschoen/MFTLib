using System.Collections.Concurrent;
using System.Diagnostics;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Nothing index-wide serializes two volumes: each volume's rescan holds only its own lifecycle
///     gate through production and its own write gate for the commit, and a batch holds only its
///     own root's write gate (spec 5, amendment R8). Overlap is proven with <see cref="TestGate" />
///     holds: both held steps are entered before either is released.
/// </summary>
[TestClass]
public sealed class FileIndexConcurrentRescanTests : IndexTreeTestBase
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    protected override bool SeedDocuments => false;

    [TestInitialize]
    public void Initialize() => Directory.CreateDirectory(CacheDirectoryPath);

    [TestMethod]
    public async Task ConcurrentRescans_BothProducersInsideAtOnce_BothCommit_SnapshotHoldsBoth()
    {
        using var harness = new WatchHarness('T', 'U');
        var heldT = harness.HoldNextProduction('T');
        var heldU = harness.HoldNextProduction('U');

        var rescanT = harness.IndexFor('T').RescanAsync(Token);
        var rescanU = harness.IndexFor('U').RescanAsync(Token);
        await Task.WhenAll(heldT.Entered, heldU.Entered).WaitAsync(HangGuard, TestContext.CancellationToken);
        heldT.Release();
        heldU.Release();
        await Task.WhenAll(rescanT, rescanU).WaitAsync(HangGuard, TestContext.CancellationToken);

        Assert.AreSame(harness.BlockFor('T'), harness.IndexFor('T').RootEntry(TestContext.CancellationToken).RootBlock.Block);
        Assert.AreSame(harness.BlockFor('U'), harness.IndexFor('U').RootEntry(TestContext.CancellationToken).RootBlock.Block);
    }

    [TestMethod]
    public async Task ConcurrentBlocklessAdoption_BothResolve()
    {
        var producers = new GatedProducers(this);
        await using var indexT = await FileIndex.OpenAsync(producers.CacheOnlyOptions('T'), Token);
        await using var indexU = await FileIndex.OpenAsync(producers.CacheOnlyOptions('U'), Token);

        var rescanT = indexT.RescanAsync(Token);
        var rescanU = indexU.RescanAsync(Token);
        await producers.BothEnteredAsync();
        producers.Release('T');
        producers.Release('U');
        await producers.BothCompletedAsync(rescanT, indexT, rescanU, indexU, TestContext.CancellationToken);

        Assert.AreEqual(new VolumeKey('T'), indexT.CurrentBlock!.Root);
        Assert.AreEqual(new VolumeKey('U'), indexU.CurrentBlock!.Root);
    }

    [TestMethod]
    public async Task ConcurrentBlocklessAdoption_ExpiredWait_NamesEachDriveAndNestsTheTimeout()
    {
        var producers = new GatedProducers(this);
        producers.ScriptOneLockViolation('T');
        await using var indexT = await FileIndex.OpenAsync(producers.CacheOnlyOptions('T'), Token);
        await using var indexU = await FileIndex.OpenAsync(producers.CacheOnlyOptions('U'), Token);

        var rescanT = indexT.RescanAsync(Token);
        var rescanU = indexU.RescanAsync(Token);
        await producers.BothEnteredAsync();
        producers.Release('T');
        await rescanT.WaitAsync(HangGuard, TestContext.CancellationToken);
        // Windows flushes the view and retries the scripted lock violation once; Unix syncs each range once.
        var flushesOfT = OperatingSystem.IsWindows()
            ? "completed native flush calls 2 (1 failed, last error 33), flush retry pauses 1"
            : "completed native flush calls 1 (0 failed, last error 0), flush retry pauses 0";

        var timeout = await Assert.ThrowsExactlyAsync<TimeoutException>(() =>
            producers.BothCompletedAsync(rescanT, indexT, rescanU, indexU, TestContext.CancellationToken, TimeSpan.Zero));
        producers.Release('U');
        await rescanU.WaitAsync(HangGuard, TestContext.CancellationToken);

        StringAssert.Contains(timeout.Message, "T: rescan RanToCompletion, root Ready, last producer step 'block written'");
        StringAssert.Contains(timeout.Message, $"{flushesOfT}, root failure none; U:");
        StringAssert.Contains(timeout.Message, "U: rescan WaitingForActivation, root Failed, last producer step 'entered, waiting for release'");
        StringAssert.Contains(timeout.Message, "completed native flush calls 0 (0 failed, last error 0), flush retry pauses 0, root failure CacheDeclined 'Root U:");
        StringAssert.Contains(timeout.Message, "queued work items.");
        Assert.IsInstanceOfType<TimeoutException>(timeout.InnerException);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ConcurrentBlocklessAdoption_OneFailsOneSucceeds_EachKeepsItsOwnStatus(bool failedRootFirst)
    {
        var producers = new GatedProducers(this);
        producers.Fail('T', new IOException("T lost its volume"));
        await using var indexT = await FileIndex.OpenAsync(producers.CacheOnlyOptions('T'), Token);
        await using var indexU = await FileIndex.OpenAsync(producers.CacheOnlyOptions('U'), Token);

        var rescanT = indexT.RescanAsync(Token);
        var rescanU = indexU.RescanAsync(Token);
        await producers.BothEnteredAsync();
        foreach (var driveLetter in failedRootFirst ? "TU" : "UT")
        {
            producers.Release(driveLetter);
            if (driveLetter == 'T')
            {
                await RootResultAssertions.FailureAsync<InvalidOperationException>(() => rescanT.WaitAsync(HangGuard, TestContext.CancellationToken));
            }
            else
            {
                await rescanU.WaitAsync(HangGuard, TestContext.CancellationToken);
            }
        }

        var rootT = indexT.Status;
        var rootU = indexU.Status;
        Assert.AreEqual(RootState.Failed, rootT.State);
        Assert.AreEqual(RootFailureKind.ProducerFailed, rootT.Failure?.Kind);
        Assert.AreEqual("T lost its volume", rootT.Failure?.Message);
        Assert.AreEqual(RootState.Ready, rootU.State);
        Assert.IsNull(rootU.Failure);
        GC.KeepAlive(indexT);
        GC.KeepAlive(indexU);
    }

    [TestMethod]
    public async Task ConcurrentBlocklessAdoption_BothFail_BothMessagesSurvive()
    {
        var producers = new GatedProducers(this);
        producers.Fail('T', new IOException("T lost its volume"));
        producers.Fail('U', new UnauthorizedAccessException("U declined elevation"));
        await using var indexT = await FileIndex.OpenAsync(producers.CacheOnlyOptions('T'), Token);
        await using var indexU = await FileIndex.OpenAsync(producers.CacheOnlyOptions('U'), Token);

        var rescanT = indexT.RescanAsync(Token);
        var rescanU = indexU.RescanAsync(Token);
        await producers.BothEnteredAsync();
        producers.Release('T');
        producers.Release('U');
        await RootResultAssertions.FailureAsync<InvalidOperationException>(() => rescanT.WaitAsync(HangGuard, TestContext.CancellationToken));
        await RootResultAssertions.FailureAsync<InvalidOperationException>(() => rescanU.WaitAsync(HangGuard, TestContext.CancellationToken));

        Assert.AreEqual("T lost its volume", indexT.Status.Failure?.Message);
        Assert.AreEqual("U declined elevation", indexU.Status.Failure?.Message);
    }

    [TestMethod]
    public async Task BatchOnT_DoesNotWaitForUCommit()
    {
        using var harness = new WatchHarness('T', 'U');
        await harness.IndexFor('T').StartWatchingAsync(Token);
        var commitOfU = harness.TrackGate();
        harness.IndexFor('U').Hooks.PublishInsideWriteGate = () =>
        {
            commitOfU.MarkEntered();
            commitOfU.WaitForRelease();
        };
        // Off the test's thread: the held commit blocks the thread that reaches it.
        var indexU = harness.IndexFor('U');
        var token = Token;
        var rescanU = Task.Run(() => indexU.RescanAsync(token), token);
        await commitOfU.Entered.WaitAsync(HangGuard, TestContext.CancellationToken);

        await harness.Source.WatchFor('T').Publish(WatchHarness.Batch(9, "during.txt", nextUsn: 700));

        Assert.AreEqual(700L, harness.IndexFor('T').RootEntry(TestContext.CancellationToken).RootBlock.Block.Header.UsnNextUsn);
        Assert.IsFalse(rescanU.IsCompleted, "T's batch applied while U's commit still held U's write gate");
        commitOfU.Release();
        await rescanU.WaitAsync(HangGuard, TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task PublishForU_MidBatchOnT_IsSafe()
    {
        using var harness = new WatchHarness('T', 'U');
        await harness.IndexFor('T').StartWatchingAsync(Token);
        var batchOnT = harness.TrackGate();
        harness.IndexFor('T').Hooks.ApplyJournalEntriesInsideWriteGate = () =>
        {
            batchOnT.MarkEntered();
            batchOnT.WaitForRelease();
        };
        var consumed = harness.Source.WatchFor('T').Queue(WatchHarness.Batch(9, "held.txt", nextUsn: 700));
        await batchOnT.Entered.WaitAsync(HangGuard, TestContext.CancellationToken);
        var blockUDuringBatch = harness.IndexFor('U').CurrentBlock;

        await harness.IndexFor('U').RescanAsync(Token).WaitAsync(HangGuard, TestContext.CancellationToken);
        Assert.AreNotSame(blockUDuringBatch, harness.IndexFor('U').CurrentBlock, "U's commit retired the block");
        batchOnT.Release();
        await consumed.WaitAsync(HangGuard, TestContext.CancellationToken);

        var change = harness.Changes.Single(candidate => candidate.Path.EndsWith("held.txt", StringComparison.Ordinal));
        Assert.AreEqual("held.txt", change.Entry.Name);
        Assert.AreEqual(700L, harness.IndexFor('T').RootEntry(TestContext.CancellationToken).RootBlock.Block.Header.UsnNextUsn);
        Assert.IsNull(harness.RootFor('T').Watch.FailureMessage);
    }

    [TestMethod]
    public async Task ApplyJournalEntries_TakesOnlyItsRootsWriteGate()
    {
        using var harness = new WatchHarness('T', 'U');
        var indexT = harness.IndexFor('T');
        var indexU = harness.IndexFor('U');
        bool? ownGateFree = null;
        bool? otherGatesFree = null;
        indexT.Hooks.ApplyJournalEntriesInsideWriteGate = () =>
        {
            ownGateFree = indexT.AreRootGatesFreeForTest();
            otherGatesFree = indexU.AreRootGatesFreeForTest();
        };

        await indexT.ApplyJournalEntriesAsync('T', [WatchHarness.Create(9, "direct.txt")], WatchHarness.JournalIdentifier, 600);

        Assert.IsFalse(ownGateFree, "the apply holds T's write gate");
        Assert.IsTrue(otherGatesFree, "the apply holds none of U's gates");
        Assert.AreEqual(600L, harness.IndexFor('T').RootEntry(TestContext.CancellationToken).RootBlock.Block.Header.UsnNextUsn);
    }

    /// <summary>
    ///     Two cache-only-declined drives over one tree, each with a producer parked on its own
    ///     gate that writes a real block at the requested path, or throws the failure set for it.
    /// </summary>
    sealed class GatedProducers(FileIndexConcurrentRescanTests owner)
    {
        readonly ConcurrentDictionary<char, TestGate> _gates = new()
        {
            ['T'] = new TestGate(),
            ['U'] = new TestGate()
        };

        readonly ConcurrentDictionary<char, Exception> _failures = [];

        readonly ConcurrentDictionary<char, ProducerTrace> _traces = new()
        {
            ['T'] = new ProducerTrace(),
            ['U'] = new ProducerTrace()
        };

        public void Fail(char driveLetter, Exception failure) => _failures[driveLetter] = failure;

        /// <summary>Scripts <paramref name="driveLetter" />'s block flushes; see <see cref="ProducerTrace.ScriptsOneLockViolation" />.</summary>
        public void ScriptOneLockViolation(char driveLetter) => _traces[driveLetter].ScriptsOneLockViolation = true;

        public void Release(char driveLetter) => _gates[driveLetter].Release();

        /// <summary>
        ///     Completes once both producers are parked. On a timeout both gates are released
        ///     first, so the failing test reports instead of wedging its own disposal.
        /// </summary>
        public async Task BothEnteredAsync()
        {
            try
            {
                await Task.WhenAll(_gates['T'].Entered, _gates['U'].Entered).WaitAsync(HangGuard);
            }
            catch (TimeoutException)
            {
                Release('T');
                Release('U');
                throw;
            }
        }

        /// <summary>
        ///     Completes once both rescans finish. On a timeout the error names each rescan's task
        ///     status, each index's root state and recorded failure, the last producer step each drive
        ///     reached and how long ago, that drive's native flush calls and retry pauses, and the
        ///     thread pool's thread count and queued work items.
        /// </summary>
        public async Task BothCompletedAsync(Task rescanT, FileIndex indexT, Task rescanU, FileIndex indexU,
            CancellationToken cancellationToken, TimeSpan? timeout = null)
        {
            var wait = timeout ?? HangGuard;
            try
            {
                await Task.WhenAll(rescanT, rescanU).WaitAsync(wait, cancellationToken);
            }
            catch (TimeoutException inner)
            {
                throw new TimeoutException(
                    $"Rescans unfinished after {wait}: {Describe('T', rescanT, indexT)}; {Describe('U', rescanU, indexU)}. " +
                    $"Thread pool: {ThreadPool.ThreadCount} threads, {ThreadPool.PendingWorkItemCount} queued work items.",
                    inner);
            }
        }

        string Describe(char driveLetter, Task rescan, FileIndex index)
        {
            var status = index.Status;
            var failure = status.Failure is { } recorded ? $"{recorded.Kind} '{recorded.Message}'" : "none";
            return $"{driveLetter}: rescan {rescan.Status}, root {status.State}, {_traces[driveLetter].Describe()}, root failure {failure}";
        }

        public FileIndexOptions CacheOnlyOptions(char driveLetter) => new FileIndexOptions
        {

            CacheDirectory = owner.CacheDirectoryPath,
            CacheMode = CacheMode.ExistingOnly,
            MftSource = new MftIndexSource(ProduceAsync)
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey(driveLetter), owner.TreeRoot, driveLetter == 'T' ? 1u : 2u));

        async Task<MftBlockProduceResult> ProduceAsync(MftBlockProduceRequest request,
            CancellationToken cancellationToken)
        {
            var driveLetter = char.ToUpperInvariant((request.Volume).Letter);
            var gate = _gates[driveLetter];
            var trace = _traces[driveLetter];
            trace.Reach("entered, waiting for release");
            gate.MarkEntered();
            await gate.WaitForReleaseAsync(cancellationToken);
            trace.Reach("released");
            if (_failures.TryGetValue(driveLetter, out var failure))
            {
                trace.Reach("threw its configured failure");
                throw failure;
            }

            trace.Reach("creating the block file");
            using (SeededBlocks.BuildObserved(request.BlockPath, request.VolumeSerial, journalIdentifier: 7,
                       nextUsn: 4096, SeededBlocks.SeededMoment, trace.Observe))
            {
                trace.Reach("closing the completed block, which flushes its view again");
            }

            trace.Reach("block written");
            return new MftBlockProduceResult(BlockFile.Open(request.BlockPath, request.VolumeSerial, out _)!,
                SkippedRecordCount: 0);
        }
    }

    /// <summary>
    ///     One drive's producer progress for a timeout report: the step it last reached and when,
    ///     and the native flush calls, failed calls and retry pauses of the block it builds. The
    ///     view flush that closing the block performs runs inside the runtime and is not counted.
    /// </summary>
    sealed class ProducerTrace
    {
        const int ErrorLockViolation = 33;

        readonly Lock _gate = new();
        string _step = "producer not entered";
        long _stepReachedAt = Stopwatch.GetTimestamp();
        int _flushCalls;
        int _failedFlushCalls;
        int _lastFlushError;
        int _flushPauses;

        /// <summary>
        ///     Replaces the block's native flushes with a scripted run: on Windows the first view
        ///     flush reports a lock violation and every later one succeeds, on Unix every range sync
        ///     succeeds, and retry pauses return at once. Set before the producer is released.
        /// </summary>
        public bool ScriptsOneLockViolation { get; set; }

        public void Reach(string step)
        {
            lock (_gate)
            {
                if (_step == step)
                {
                    return;
                }

                _step = step;
                _stepReachedAt = Stopwatch.GetTimestamp();
            }
        }

        /// <summary>Counts the new block's flushes from before its first row is written.</summary>
        public void Observe(BlockFile block)
        {
            Reach("block file created, writing rows and postings");
            var flushViewRange = block.Hooks._flushViewRange;
            var synchronizeViewRange = block.Hooks._synchronizeViewRange;
            var pauseMilliseconds = block.Hooks._pauseMilliseconds;
            if (ScriptsOneLockViolation)
            {
                var viewFlushes = 0;
                flushViewRange = (_, _) => Interlocked.Increment(ref viewFlushes) == 1 ? ErrorLockViolation : 0;
                synchronizeViewRange = (_, _, _) => 0;
                pauseMilliseconds = _ => { };
            }

            block.Hooks._flushViewRange = (start, end) =>
            {
                Reach("flushing the completed block");
                return RecordFlush(flushViewRange(start, end));
            };
            block.Hooks._synchronizeViewRange = (start, end, flag) =>
            {
                Reach("flushing the completed block");
                return RecordFlush(synchronizeViewRange(start, end, flag));
            };
            block.Hooks._pauseMilliseconds = milliseconds =>
            {
                lock (_gate)
                {
                    _flushPauses++;
                }

                pauseMilliseconds(milliseconds);
            };
        }

        /// <summary>Records one native flush call after it returned; the call itself runs outside the lock.</summary>
        int RecordFlush(int error)
        {
            lock (_gate)
            {
                _flushCalls++;
                if (error != 0)
                {
                    _failedFlushCalls++;
                    _lastFlushError = error;
                }
            }

            return error;
        }

        /// <summary>The step and every counter, read together in one snapshot so the report is never torn.</summary>
        public string Describe()
        {
            string step;
            long reachedAt;
            int flushCalls;
            int failedFlushCalls;
            int lastFlushError;
            int flushPauses;
            lock (_gate)
            {
                step = _step;
                reachedAt = _stepReachedAt;
                flushCalls = _flushCalls;
                failedFlushCalls = _failedFlushCalls;
                lastFlushError = _lastFlushError;
                flushPauses = _flushPauses;
            }

            return $"last producer step '{step}' reached {Stopwatch.GetElapsedTime(reachedAt)} ago, " +
                   $"completed native flush calls {flushCalls} ({failedFlushCalls} failed, last error {lastFlushError}), " +
                   $"flush retry pauses {flushPauses}";
        }
    }
}
