using System.Runtime.ExceptionServices;

namespace MFTLib.Index;

internal sealed partial class ScanWatch
{
    /// <summary>
    ///     Withdraws this root's request and drains its watch without taking the lifecycle gate. Returns false,
    ///     with nothing stopped, when the root has no request, current or retiring watch at the decision under
    ///     <see cref="ScanContext.StateLock" />.
    /// </summary>
    public async Task<bool> StopAsync(IndexView view, CancellationToken cancellationToken)
    {
        if (FileIndex.RejectInsideHandler(nameof(FileIndex.StopWatchingAsync)) is { } rejection)
        {
            throw rejection;
        }

        WatchHandoff handoff;
        Exception? outstandingFault;
        lock (Context.StateLock)
        {
            if (!IsWatchingLocked(view))
            {
                return false;
            }

            ObjectDisposedException.ThrowIf(Context.IsClosing, typeof(FileIndex));
            var withdrew = _watchRequests.WithdrawLocked(view, out outstandingFault);
            if (_watchRequests.AnyLocked)
            {
                if (outstandingFault is not null)
                {
                    ExceptionDispatchInfo.Capture(outstandingFault).Throw();
                }
                return true;
            }
            handoff = WithdrawEveryRequestLocked();
            if (withdrew)
            {
                WatchRequests.RecordStopDrainGenerationLocked(view,
                    (handoff.Retired ?? _retiring)?.Generation);
            }

            // This stop already has the fault it returns; one more from the drain would outlive it or be
            // returned a second time by an overlapping stop.
            if (outstandingFault is not null)
            {
                WatchRequests.RecordStopDrainGenerationLocked(view, null);
            }

            WatchRequests.RecordWithdrawalDrainLocked(view, handoff.Drained);
        }

        await RaiseChangesOffCallerAsync().ConfigureAwait(false);
        await FileIndex.AwaitQueuedAsync(handoff.DrainAsync(), cancellationToken).ConfigureAwait(false);

        lock (Context.StateLock)
        {
            // A fault recorded for a request admitted during the drain belongs to that request.
            if (!_watchRequests.IsRequestedLocked(view))
            {
                outstandingFault ??= WatchRequests.TakeFaultLocked(view);
            }
        }

        if (outstandingFault is not null)
        {
            ExceptionDispatchInfo.Capture(outstandingFault).Throw();
        }

        return true;
    }

    /// <summary>
    ///     Moves the root's current instance to retiring, cancels its catch-up slot, and returns
    ///     it, or returns null when the root has none. The caller holds <see cref="ScanContext.StateLock" />
    ///     and calls <see cref="WatchInstance.RequestStop" /> on the result after releasing it.
    ///     An instance whose teardown already finished (a faulted one whose pump has returned) goes
    ///     straight out, since there is nothing left for a successor to wait for.
    /// </summary>
    WatchInstance? RetireCurrentLocked()
    {
        if (Current is not { } instance)
        {
            return null;
        }

        Current = null;
        instance.CatchUp.Cancel();
        if (instance.Drained.IsCompleted)
        {
            return instance;
        }

        instance.State = WatchInstanceState.Retiring;
        _retiring = instance;
        return instance;
    }

    /// <summary>
    ///     Finishes an instance's teardown. An instance that is still current keeps its state (a
    ///     faulted instance stays faulted and current until a stop, a start, or a rescan replaces
    ///     it). The retiring instance is detached when its teardown completes.
    /// </summary>
    void CompleteInstanceDrain(WatchInstance instance)
    {
        lock (Context.StateLock)
        {
            if (ReferenceEquals(_retiring, instance))
            {
                _retiring = null;
                NoteChangeLocked();
            }
        }

        instance.CompleteDrain();
        RaiseChanges();
    }

    /// <summary>
    ///     Withdraws <paramref name="view" />'s watch request. A cancelled start passes the
    ///     <paramref name="request" /> and <paramref name="pending" /> entry it joined, removing its pending start
    ///     and withdrawing only when that request is still current, no sibling start remains on it and no start on it
    ///     ever settled without cancelling. Disposal passes none.
    /// </summary>
    internal Task WithdrawViewAsync(IndexView view, WatchRequest? request = null,
        PendingStart? pending = null)
    {
        WatchHandoff handoff;
        lock (Context.StateLock)
        {
            if (request is not null && pending is { } entry &&
                !_watchRequests.WithdrawCancelledStartLocked(view, request, entry))
            {
                return Task.CompletedTask;
            }

            if (!_watchRequests.WithdrawLocked(view, out _))
            {
                return view.WithdrawalDrain ?? Task.CompletedTask;
            }
            if (_watchRequests.AnyLocked)
            {
                return Task.CompletedTask;
            }
            handoff = WithdrawEveryRequestLocked();
            WatchRequests.RecordWithdrawalDrainLocked(view, handoff.Drained);
        }
        return DeliverAndDrainAsync(handoff);
    }

    async Task DeliverAndDrainAsync(WatchHandoff handoff)
    {
        await RaiseChangesOffCallerAsync().ConfigureAwait(false);
        await handoff.DrainAsync().ConfigureAwait(false);
    }

    /// <summary>
    ///     Leaves the watch unwanted: cancels any pending restart waiter, supersedes active recovery and
    ///     retires the current instance, returning the watch's drain. A superseded recovery can still be
    ///     scanning, uncancelled, for the views that stay, so only the scan's own teardown waits for it. The
    ///     caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    internal WatchHandoff WithdrawEveryRequestLocked()
    {
        _watchRequests.WithdrawEveryLocked();
        _refusedStartFault = null;
        CancelRestartPendingWaiterLocked();
        _watchRecovery.ClearLocked();
        var retired = RetireCurrentLocked();
        var drain = (retired ?? _retiring)?.Drained ?? Task.CompletedTask;
        NoteChangeLocked();
        return new WatchHandoff(retired, drain);
    }
}
