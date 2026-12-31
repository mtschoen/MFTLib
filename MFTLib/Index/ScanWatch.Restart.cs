namespace MFTLib.Index;

internal sealed partial class ScanWatch
{
    /// <summary>
    ///     Captures the watch drain while retiring a healthy current
    ///     watch in the publication's state-lock section. A faulted current watch stays until
    ///     restart registration supersedes it. A retired watch's subscriber fault stays on the
    ///     runtime for stop to take even after the pump drains. The returned drain never faults.
    ///     A manual rescan, which passes no <paramref name="recovery" />, also clears a recovery queued during its
    ///     production.
    /// </summary>
    internal WatchHandoff CommitReplacementLocked(RecoveryTicket? recovery)
    {
        var drain = (Current ?? _retiring)?.Drained ?? Task.CompletedTask;
        var retired = Current is { State: WatchInstanceState.Starting or WatchInstanceState.Running, IsFaulted: false }
            ? RetireCurrentLocked()
            : null;
        if (recovery is null)
        {
            _watchRecovery.ClearLocked();
        }

        return new WatchHandoff(retired, drain);
    }

    /// <summary>
    ///     Points the recovery that ran a committed scan, if any, at the block it published. The caller holds
    ///     <see cref="ScanContext.StateLock" />, in the commit's own section.
    /// </summary>
    internal static void RetargetRecoveryLocked(RecoveryTicket? recovery, RootBlock replacement) =>
        recovery?.RetargetLocked(replacement);

    /// <summary>
    ///     Clears a queued or running recovery, and one that gave up on an absent volume, which a manual rescan
    ///     replaces. The caller holds <see cref="ScanContext.StateLock" /> and notes the change in the same section.
    /// </summary>
    internal void SupersedeRecoveryLocked() => _watchRecovery.ClearLocked();

    /// <summary>
    ///     When the root's published block cannot be resumed, a watch that is still requested
    ///     records the refusal <see cref="FileIndex.StartWatchingAsync" /> would record, without a start.
    /// </summary>
    internal void RefuseOverUnresumableBlock()
    {
        try
        {
            lock (Context.StateLock)
            {
                if (_watchCatchUp.TryRefuseOverUnresumableBlockLocked(_watchRequests.AnyLocked) is { } refusal)
                {
                    _watchFailureMessage = refusal.Message;
                    NoteChangeLocked();
                }
            }
        }
        finally
        {
            RaiseChanges();
        }
    }

    /// <summary>
    ///     A replacement block has a fresh cursor, so a start refused or failed over the old block
    ///     describes the replaced block. A faulted current watch is left for the restart that
    ///     follows, which supersedes it.
    /// </summary>
    internal void ClearRefusedStartAfterReplacement()
    {
        lock (Context.StateLock)
        {
            if (Current is not null)
            {
                return;
            }

            _watchCatchUp.ClearRefusedStartLocked();
            _watchFailureMessage = null;
            NoteChangeLocked();
        }

        RaiseChanges();
    }

    /// <summary>
    ///     Starts the root's watch again, with the lifecycle gate the rescan holds, when it is
    ///     still requested and the index is not being disposed. Not bounded by the rescan's token;
    ///     see <see cref="FileIndex.RescanAsync" />. A recovery's restart names its ticket, which marks the
    ///     restarted watch as awaiting its first catch-up. Disposal cancels the operation at
    ///     this checkpoint even when the watch is not requested; a recovery drops it quietly.
    /// </summary>
    internal Task RestartRequestedAsync(RecoveryTicket? recovery)
    {
        Context.Hooks.BeforeRestartDecision?.Invoke();
        bool requested;
        lock (Context.StateLock)
        {
            Context.ThrowIfClosing(CancellationToken.None);

            requested = _watchRequests.AnyLocked;
        }

        if (!requested)
        {
            return Task.CompletedTask;
        }

        Context.Hooks.RestartRequested?.Invoke();
        return StartWatchingWithGateHeldAsync(restart: true, recovery, CancellationToken.None);
    }

    /// <summary>
    ///     Retains a failed rescan restart as a faulted instance, so stop takes its outstanding
    ///     fault once. A stop or disposal that already retired it wins and records no new fault.
    ///     The scan has committed; this failure belongs only to the watch.
    /// </summary>
    bool RecordRescanRestartFailure(WatchInstance instance, Exception startFailure)
    {
        var failure = new InvalidOperationException(
            $"A rescan replaced root {Context.Root}'s block and the watch could not be started on it.",
            startFailure);
        var fault = new WatchFault(WatchFaultKind.RescanRestart, Context.Volume, failure);
        lock (Context.StateLock)
        {
            if (Context.IsClosing || !ReferenceEquals(Current, instance))
            {
                return false;
            }

            instance.CatchUp.Fault(failure);
            _watchFailureMessage = failure.Message;
            _watchRequests.RecordFaultLocked(fault, Current);
            NoteChangeLocked(fault);
        }

        // Raises the event noted above once the drain is complete.
        CompleteInstanceDrain(instance);
        return true;
    }

    /// <summary>
    ///     Publishes what a lost catch-up means for the root, records it as the outstanding fault of the
    ///     views requesting the watch now, and raises its one event. Returns the loss that stopped
    ///     automatic recovery, or null when another scan follows.
    /// </summary>
    internal JournalCatchUpLostException? RecordLostCatchUp(JournalCheckpointLoss catchUpLoss)
    {
        JournalCatchUpLostException? stoppedLoss;
        lock (Context.StateLock)
        {
            var fault = _watchCatchUp.RecordLostCatchUpLocked(catchUpLoss, _watchRequests.AnyLocked, out stoppedLoss);
            if (stoppedLoss is not null)
            {
                // A recovery that reaches the limit ends here, so the root reads Faulted with
                // this loss as its cause now, before the loss is reported, rather than when the
                // recovery returns.
                _watchRecovery.StopAtLimitLocked();
                _watchFailureMessage = stoppedLoss.Message;
            }

            _watchRequests.RecordFaultLocked(fault, Current);
            NoteChangeLocked(fault);
        }

        RaiseChanges();
        return stoppedLoss;
    }

    /// <summary>
    ///     Ends the retry a lost catch-up began, on every exit of the scan operation, and raises the change of state
    ///     that follows. Called without the state lock.
    /// </summary>
    internal void EndLostCatchUpRetry()
    {
        lock (Context.StateLock)
        {
            _watchCatchUp.EndLostCatchUpRetryLocked();
            NoteChangeLocked();
        }

        RaiseChanges();
    }
}
