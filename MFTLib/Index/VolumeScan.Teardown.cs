using System.Runtime.ExceptionServices;

namespace MFTLib.Index;

internal sealed partial class VolumeScan
{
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
                handoff = WithdrawEveryRequestLocked();
                recoveries = Task.WhenAll(_recoveryCompletions);
            }
            RaiseWatchChanges();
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
