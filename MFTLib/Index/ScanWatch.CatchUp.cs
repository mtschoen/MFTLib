namespace MFTLib.Index;

internal sealed partial class ScanWatch
{
    /// <summary>The lost catch-up a retrying scan operation is rescanning for, while it retries.</summary>
    JournalCatchUpLostException? _retriedLostCatchUp;

    bool IsRecoveryStoppedLocked => Block.ConsecutiveLostCatchUpsLocked >= FileIndex.LostCatchUpRecoveryLimit;

    /// <summary>
    ///     The task a wait on the root follows: the fault of a lost catch-up being retried, the
    ///     current instance's catch-up, the fault of a failed or refused start, or, while the watch
    ///     is requested with no current instance, the root's restart-pending waiter, which the
    ///     replacement instance adopts; null when the root has no catch-up to wait for. The caller
    ///     holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    public Task? GetCatchUpWaitLocked()
    {
        if (_retriedLostCatchUp is { } retried)
        {
            return Task.FromException(retried);
        }

        if (Current is { } instance)
        {
            return instance.CatchUp.Waiter.Task;
        }

        if (_refusedStartFault is { } refused)
        {
            return Task.FromException(refused);
        }

        return _watchRequests.AnyLocked
            ? (_restartPendingWaiter ??=
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task
            : null;
    }

    /// <summary>
    ///     Hands the root's restart-pending waiter, if any, to the instance being registered. The
    ///     caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    TaskCompletionSource? TakeRestartPendingWaiterLocked()
    {
        var waiter = _restartPendingWaiter;
        _restartPendingWaiter = null;
        return waiter;
    }

    /// <summary>
    ///     Faults the root's restart-pending waiter, if any, with the reason no replacement watch
    ///     will adopt it. The caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    void FaultRestartPendingWaiterLocked(Exception exception)
    {
        if (TakeRestartPendingWaiterLocked() is { } waiter)
        {
            WatchCatchUpSlot.ReleaseFault(waiter, exception);
        }
    }

    /// <summary>
    ///     Cancels the root's restart-pending waiter, if any, when a stop or disposal withdraws
    ///     the watch request. The caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    void CancelRestartPendingWaiterLocked()
    {
        TakeRestartPendingWaiterLocked()?.TrySetCanceled(CancellationToken.None);
    }

    /// <summary>
    ///     Publishes what a lost catch-up means for the root, records it as the outstanding fault of the
    ///     views requesting the watch now, and raises its one event. Returns the loss that stopped
    ///     automatic recovery, or null when another scan follows. Below the limit a watched root reads <see cref="WatchState.Recovering" />
    ///     while the next scan runs. At the limit the root's watch is refused with the exception as its
    ///     failure, so it reads <see cref="WatchState.Faulted" /> with the exception's message.
    /// </summary>
    internal JournalCatchUpLostException? RecordLostCatchUp(JournalCheckpointLoss catchUpLoss)
    {
        JournalCatchUpLostException lost;
        bool recoveryStopped;
        lock (Context.StateLock)
        {
            recoveryStopped = IsRecoveryStoppedLocked;
            lost = new JournalCatchUpLostException(
                DescribeLostCatchUp(Block.ConsecutiveLostCatchUpsLocked, recoveryStopped, catchUpLoss));
            _retriedLostCatchUp = !recoveryStopped && _watchRequests.AnyLocked ? lost : null;
            FaultRestartPendingWaiterLocked(lost);
            if (recoveryStopped)
            {
                // A recovery that reaches the limit ends here, so the root reads Faulted with
                // this loss as its cause now, before the loss is reported, rather than when the
                // recovery returns.
                _watchRecovery.StopAtLimitLocked();
                _refusedStartFault = lost;
                _watchFailureMessage = lost.Message;
            }

            var fault = WatchFault.ForLostCatchUp(Context.Volume, lost, isRetried: !recoveryStopped);
            _watchRequests.RecordFaultLocked(fault, Current);
            NoteChangeLocked(fault);
        }

        RaiseChanges();
        return recoveryStopped ? lost : null;
    }

    /// <summary>
    ///     Ends the retry a lost catch-up began, on every exit of the scan operation, and raises the change of state
    ///     that follows. Called without the state lock.
    /// </summary>
    internal void EndLostCatchUpRetry()
    {
        lock (Context.StateLock)
        {
            _retriedLostCatchUp = null;
            NoteChangeLocked();
        }

        RaiseChanges();
    }

    string DescribeLostCatchUp(int consecutiveLostCatchUps, bool recoveryStopped,
        JournalCheckpointLoss catchUpLoss)
    {
        if (!recoveryStopped)
        {
            return $"Root {Context.Root}: the journal no longer held the cursor armed before the scan when the " +
                   $"scan finished, so its catch-up was lost ({consecutiveLostCatchUps} in a row). The root is " +
                   "being scanned again.";
        }

        // Windows keeps no larger journal, so a size above the limit leaves only the rescan.
        var remedy = catchUpLoss.SizeThatWouldHaveRetained is { } size &&
                     size <= UsnJournalSettings.RecommendedMaximumSizeCeilingBytes
            ? $"Grow the volume's USN journal to at least {size} bytes (BrokerSession.GrowUsnJournalAsync), " +
              "then call FileIndex.RescanAsync for this root."
            : "Call FileIndex.RescanAsync for this root.";
        return $"Root {Context.Root}: {consecutiveLostCatchUps} scans in a row lost their journal catch-up, so " +
               $"the root keeps its last block, which cannot be watched. {remedy}";
    }
}
