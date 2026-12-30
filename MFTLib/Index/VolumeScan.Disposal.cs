namespace MFTLib.Index;

internal sealed partial class VolumeScan
{
    /// <summary>
    ///     Withdraws <paramref name="view" />'s watch request. A cancelled start passes the
    ///     <paramref name="request" /> and <paramref name="pending" /> entry it joined, removing its pending start
    ///     and withdrawing only when that request is still current, no sibling start remains on it and no start on it
    ///     ever settled without cancelling. Disposal passes none.
    /// </summary>
    internal Task WithdrawViewForDisposalAsync(IndexView view, WatchRequest? request = null,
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
        await RaiseWatchChangesOffCallerAsync().ConfigureAwait(false);
        await handoff.DrainAsync().ConfigureAwait(false);
    }

    /// <summary>
    ///     Leaves the watch unwanted: cancels any pending restart waiter, supersedes active recovery and
    ///     retires the current instance, returning the watch's drain. A superseded recovery can still be
    ///     scanning, uncancelled, for the views that stay, so only the scan's own teardown waits for it. The
    ///     caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    WatchHandoff WithdrawEveryRequestLocked()
    {
        _watchRequests.WithdrawEveryLocked();
        _refusedStartFault = null;
        CancelRestartPendingWaiterLocked();
        _watchRecovery.ClearLocked();
        var retired = RetireCurrentLocked();
        var drain = (retired ?? _retiring)?.Drained ?? Task.CompletedTask;
        NoteWatchChangeLocked();
        return new WatchHandoff(retired, drain);
    }
}
