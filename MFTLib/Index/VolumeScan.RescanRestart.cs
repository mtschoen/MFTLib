namespace MFTLib.Index;

internal readonly record struct WatchHandoff(WatchInstance? Retired, Task Drained)
{
    /// <summary>Called after publication, with only the root's lifecycle gate held.</summary>
    public Task DrainAsync()
    {
        Retired?.RequestStop();
        return Drained;
    }
}

internal sealed partial class VolumeScan
{
    /// <summary>
    /// Runs one admitted rescan under this root's lifecycle gate. Production keeps the current
    /// watch; publication commits its replacement and hands off teardown before an eligible restart.
    /// A scan operation stopped by its lost catch-ups throws that loss, which the operation has
    /// already raised, before any restart.
    /// See docs/watch-lifetime.md for publication, stop-wins and cancellation ordering.
    /// </summary>
    async Task RescanWithGateHeldAsync(RecoveryTicket? recovery, CancellationToken cancellationToken)
    {
        if (recovery is null)
        {
            lock (Context.StateLock)
            {
                _watchRecovery.ClearLocked();
                NoteWatchChangeLocked();
            }

            RaiseWatchChanges();
        }

        ScanAttempt outcome;
        try
        {
            Context.ThrowIfClosing(cancellationToken);
            AdmitRescan();
            outcome = await RunScanOperationAsync(ForRescan(recovery), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            RefuseWatchOverUnresumableBlock();
            throw;
        }

        if (outcome.StoppedLoss is { } stoppedLoss)
        {
            throw stoppedLoss;
        }

        if (outcome.Published)
        {
            ClearRefusedStartAfterReplacement();
            await RestartRequestedWatchAsync(recovery).ConfigureAwait(false);
            return;
        }

        RefuseWatchOverUnresumableBlock();
        if (recovery is not null)
        {
            recovery.RescanProducerFailed = true;
        }

        throw new InvalidOperationException(
            $"Root {Context.Root} was not rescanned: {outcome.ProducerFailureMessage}", outcome.ProducerFailure);
    }

    /// <summary>
    ///     Rescan admission, with the lifecycle gate held: a root with a block, or one whose open or
    ///     an earlier rescan failed to produce one, can be rescanned. An offline root cannot.
    /// </summary>
    void AdmitRescan()
    {
        lock (Context.StateLock)
        {
            if (Block.CurrentLocked is null && Block.BlocklessStateLocked != RootState.Failed)
            {
                // ReSharper disable once NotResolvedInText
                throw new ArgumentException($"Root {Context.Root} has no block.", "root");
            }
        }
    }

    /// <summary>
    ///     When the root's published block cannot be resumed, a watch that is still requested
    ///     records the refusal <see cref="FileIndex.StartWatchingAsync" /> would record, without a start.
    /// </summary>
    void RefuseWatchOverUnresumableBlock()
    {
        try
        {
            lock (Context.StateLock)
            {
                if (Block.WatchableLocked is not { } rootBlock || Block.UnresumableReasonLocked is not { } because)
                {
                    return;
                }

                if (_watchRequests.AnyLocked)
                {
                    RecordRefusedStartLocked(UnresumableCheckpointFailure(rootBlock, because));
                    NoteWatchChangeLocked();
                }
            }
        }
        finally
        {
            RaiseWatchChanges();
        }
    }

    /// <summary>
    ///     Captures the watch drain while retiring a healthy current
    ///     watch in the publication's state-lock section. A faulted current watch stays until
    ///     restart registration supersedes it. A retired watch's subscriber fault stays on the
    ///     runtime for stop to take even after the pump drains. The returned drain never faults.
    /// </summary>
    WatchHandoff RetireWatchAtCommitLocked()
    {
        var drain = (Current ?? _retiring)?.Drained ?? Task.CompletedTask;
        var retired = Current is { State: WatchInstanceState.Starting or WatchInstanceState.Running, IsFaulted: false }
            ? RetireCurrentLocked()
            : null;
        return new WatchHandoff(retired, drain);
    }

    /// <summary>
    ///     A replacement block has a fresh cursor, so a start refused or failed over the old block
    ///     describes the replaced block. A faulted current watch is left for the restart that
    ///     follows, which supersedes it.
    /// </summary>
    void ClearRefusedStartAfterReplacement()
    {
        lock (Context.StateLock)
        {
            if (Current is not null)
            {
                return;
            }

            _refusedStartFault = null;
            _watchFailureMessage = null;
            NoteWatchChangeLocked();
        }

        RaiseWatchChanges();
    }

    /// <summary>
    ///     Starts the root's watch again, with the lifecycle gate the rescan holds, when it is
    ///     still requested and the index is not being disposed. Not bounded by the rescan's token;
    ///     see <see cref="FileIndex.RescanAsync" />. A recovery's restart names its ticket, which marks the
    ///     restarted watch as awaiting its first catch-up. Disposal cancels the operation at
    ///     this checkpoint even when the watch is not requested; a recovery drops it quietly.
    /// </summary>
    Task RestartRequestedWatchAsync(RecoveryTicket? recovery)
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
            NoteWatchChangeLocked(fault);
        }

        // Raises the event noted above once the drain is complete.
        CompleteInstanceDrain(instance);
        return true;
    }
}
