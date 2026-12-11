using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     <see cref="FileIndex.DisposeAsync" /> sets the disposal flag and cancels the disposal token
///     before it waits for any root's gate. A rescan in flight and a rescan queued behind it on the
///     root's lifecycle gate are both linked to that token, so both end cancelled rather than
///     publishing, and a call made after disposal is refused by the flag.
/// </summary>
[TestClass]
public sealed class FileIndexDisposalRaceTests : IndexTreeTestBase
{
    protected override bool UsesMemoryTree => true;


    FileIndexOptions Options(IProgress<IndexScanProgress> progress) =>
        Fixture.Options() with
        {
            ScanProgress = progress
        };

    /// <summary>
    ///     Parks the first armed scan inside its progress callback and holds it there until the
    ///     test lets go, so the scan keeps the swap gate for as long as the test needs. Only the
    ///     first report parks: later ones, and the ones from the opening scan before the blocker is
    ///     armed, pass straight through.
    /// </summary>
    sealed class BlockOnFirstReport : IProgress<IndexScanProgress>, IDisposable
    {
        readonly ManualResetEventSlim _parked = new(initialState: false);
        readonly ManualResetEventSlim _released = new(initialState: false);
        int _alreadyParked;

        public bool Armed { get; set; }

        public void Report(IndexScanProgress value)
        {
            if (!Armed || Interlocked.Exchange(ref _alreadyParked, 1) != 0)
            {
                return;
            }

            _parked.Set();
            _released.Wait();
        }

        public void WaitUntilParked(CancellationToken cancellationToken)
        {
            _parked.Wait(cancellationToken);
        }

        public void Release()
        {
            _released.Set();
        }

        public void Dispose()
        {
            _released.Set();
            _parked.Dispose();
            _released.Dispose();
        }
    }

    [TestMethod]
    public async Task RescanAsync_QueuedOnTheGateWhenDisposeAsyncBegins_IsCancelledInsteadOfPublishing()
    {
        using var progress = new BlockOnFirstReport();
        var index = await FileIndex.OpenAsync(Options(progress), CancellationToken.None);
        try
        {
            progress.Armed = true;
            var original = index.RootEntry(TestContext.CancellationToken).RootBlock;

            // Parks inside the scan while holding the root's lifecycle gate, so the call below
            // queues behind it.
            var gateHolder = index.RescanAsync(CancellationToken.None);
            // the first rescan never reached its progress callback, so it never took the gate
            progress.WaitUntilParked(TestContext.CancellationToken);

            // Runs its own disposal check and queues on the gate while the flag is still clear.
            var queuedRescan = index.RescanAsync(CancellationToken.None);

            // Sets the disposal flag and cancels the token both rescans are linked to, then waits
            // for the root's gates.
            var disposal = index.DisposeAsync();

            progress.Release();
            await RootResultAssertions.FailureAsync<OperationCanceledException>(() => gateHolder);
            await RootResultAssertions.FailureAsync<OperationCanceledException>(() => queuedRescan);
            await disposal;
            Assert.IsTrue(original.IsReleased, "the block neither rescan replaced was released by the disposal");
        }
        finally
        {
            progress.Release();
            await index.DisposeAsync();
        }
    }

    /// <summary>
    ///     The same two rescans, reaching their next checkpoints in the window where disposal has
    ///     set its flag but not yet cancelled the disposal token: the scan in flight reaches its
    ///     publish, and the queued rescan takes the gate the first one released. Both were admitted
    ///     before disposal began, so both are cancelled by it, never refused as if they had been
    ///     called after it.
    /// </summary>
    [TestMethod]
    public async Task RescanAsync_AdmittedBeforeDisposal_ReachingACheckpointBeforeTheTokenIsCancelled_IsCancelled()
    {
        using var progress = new BlockOnFirstReport();
        var index = await FileIndex.OpenAsync(Options(progress), CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        try
        {
            progress.Armed = true;
            var original = index.RootEntry(TestContext.CancellationToken).RootBlock;
            var gateHolder = index.RescanAsync(CancellationToken.None);
            // the first rescan never reached its progress callback, so it never took the gate
            progress.WaitUntilParked(TestContext.CancellationToken);
            var queuedRescan = index.RescanAsync(CancellationToken.None);
            var settledInTheWindow = false;
            var releaseTheScan = progress.Release;
            index.Hooks.DisposedFlagSet = () =>
            {
                releaseTheScan();
                try
                {
                    Task.WaitAll([gateHolder, queuedRescan], TestContext.CancellationToken);
                    settledInTheWindow = true;
                }
                catch (AggregateException)
                {
                    // Both are expected to fault; their exceptions are asserted below.
                    settledInTheWindow = true;
                }
            };

            var disposal = index.DisposeAsync().AsTask();

            Assert.IsTrue(settledInTheWindow, "both rescans settled before disposal cancelled its token");
            await RootResultAssertions.FailureAsync<OperationCanceledException>(() => gateHolder)
                .WaitAsync(TestContext.CancellationToken);
            await RootResultAssertions.FailureAsync<OperationCanceledException>(() => queuedRescan)
                .WaitAsync(TestContext.CancellationToken);
            await disposal.WaitAsync(TestContext.CancellationToken);
            Assert.IsTrue(original.IsReleased, "the block neither rescan replaced was released by the disposal");
        }
        finally
        {
            progress.Release();
            await index.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken);
        }
    }

    [TestMethod]
    public async Task RescanAsync_StartedAfterDisposeAsync_ThrowsInsteadOfPublishing()
    {
        using var progress = new BlockOnFirstReport();
        var index = await FileIndex.OpenAsync(Options(progress), CancellationToken.None);
        await index.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => index.RescanAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task ApplyJournalEntries_AfterDisposeAsync_ThrowsInsteadOfMutating()
    {
        using var progress = new BlockOnFirstReport();
        var index = await FileIndex.OpenAsync(Options(progress), CancellationToken.None);
        await index.DisposeAsync();

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            () => index.ApplyJournalEntriesAsync('T', [], cursor: new UsnJournalCursor(1, 1)));
    }

    public TestContext TestContext { get; set; } = null!;
}
