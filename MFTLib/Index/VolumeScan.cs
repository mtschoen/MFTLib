using System.Runtime.ExceptionServices;

namespace MFTLib.Index;

/// <summary>
///     Runs the operations that replace one scan's block (open, rescan, retry), commits their result, reports
///     status and closes the scan. The fields are read and written under <see cref="ScanContext.StateLock" />.
/// </summary>
/// <remarks>
///     Lock order, outermost first: the scan's <see cref="ScanContext.LifecycleGate" />, then its
///     <see cref="ScanContext.WriteGate" />, then <see cref="ScanContext.StateLock" />, which is a
///     <see cref="Lock" /> never held across an <c>await</c>. A disposal takes gates only on
///     its own scan, and only when its last view detaches. No code acquires a gate
///     while holding the state lock. <see cref="FileIndex.Changed" /> and
///     <see cref="FileIndex.WatchChanged" /> are raised with no write gate and no state lock
///     held. A pump holds no gate at all when it raises; a start, a rescan or a recovery can
///     raise while it holds the root's lifecycle gate.
/// </remarks>
internal sealed partial class VolumeScan : IAsyncDisposable
{
    readonly CanonicalCacheSlot _cacheSlot;
    readonly BlockProduction _production;

    internal VolumeScan(VolumeScanCreation creation, VolumeScanKey? key = null, Task? previousClosed = null)
    {
        Key = key;
        PreviousClosed = previousClosed ?? Task.CompletedTask;
        Context = new ScanContext(creation);
        _cacheSlot = new CanonicalCacheSlot(Context.Store, Context.Resolved, Context.Options, Context.Hooks,
            creation.CacheDirectoryPath, Context.Diagnostics);
        Block = new ScanBlock(Context, _cacheSlot);
        _production = new BlockProduction(Context);
        Watch = new ScanWatch(Context, Block, RescanWithGateHeldAsync);
    }

    /// <summary>The inputs, locks, closing signal and attached views that every part of this scan shares.</summary>
    internal ScanContext Context { get; }

    /// <summary>The published block, its checkpoint facts and every write to it.</summary>
    internal ScanBlock Block { get; }

    /// <summary>The one watch over the published block, with its requests, its recovery and its events.</summary>
    internal ScanWatch Watch { get; }

    internal VolumeScanKey? Key { get; }
    Task PreviousClosed { get; }
    readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Closed => _closed.Task;

    Task? _teardown;

    public ValueTask DisposeAsync()
    {
        lock (Context.StateLock)
        {
            Context.MarkClosingLocked();
            _teardown ??= Task.Run(CloseAsync, CancellationToken.None);
            return new ValueTask(_teardown);
        }
    }

    // I12 Teardown: closing cancellation, watch/recovery drain, lifecycle then write gate,
    // retired and current mappings, canonical ownership, then Closed. No gate under StateLock.
    async Task CloseAsync()
    {
        ExceptionDispatchInfo? cancellationFailure = null;
        try
        {
            try
            {
                await Context.CancelClosingAsync().ConfigureAwait(false);
            }
            catch (AggregateException exception)
            {
                cancellationFailure = ExceptionDispatchInfo.Capture(exception);
            }
            WatchHandoff handoff;
            Task recoveries;
            lock (Context.StateLock)
            {
                handoff = Watch.WithdrawEveryRequestLocked();
                recoveries = Watch.RecoveriesLocked;
            }
            Watch.RaiseChanges();
            await handoff.DrainAsync().ConfigureAwait(false);
            await recoveries.ConfigureAwait(false);
            await DrainRescansAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await Context.LifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            Context.Hooks.LifecycleGatesTakenForDisposal?.Invoke();
            await Context.WriteGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                foreach (var view in Context.ViewsSnapshot())
                {
                    await view.Borrows.CloseAndDrainAsync().ConfigureAwait(false);
                }
                await Block.ReleaseRetiredAsync().ConfigureAwait(false);
                RootBlock? current;
                lock (Context.StateLock)
                {
                    current = Block.DetachCurrentLocked();
                }
                if (current is not null)
                {
                    await current.Mapped.DrainAndReleaseAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                Context.WriteGate.Release();
                Context.LifecycleGate.Release();
            }
            cancellationFailure?.Throw();
        }
        finally
        {
            lock (Context.StateLock)
            {
                _cacheSlot.ReleaseCanonicalOwnership();
            }
            _closed.TrySetResult();
        }
    }
}
