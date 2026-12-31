namespace MFTLib.Index;

/// <summary>
///     Checks and refuses unresumable journal checkpoints for one scan's watch, tracks its lost-catch-up retries
///     and failed starts that left no instance, and resolves catch-up waits between watch instances.
/// </summary>
/// <remarks>
///     It never takes <see cref="ScanContext.LifecycleGate" />, <see cref="ScanContext.WriteGate" />, or a view's
///     delivery lock, and it never calls <see cref="ScanWatch" />, <see cref="WatchRequests" /> or
///     <see cref="WatchRecovery" />. The caller of a member whose name ends in <c>Locked</c> holds
///     <see cref="ScanContext.StateLock" />; <see cref="FindEndedWatchLoss" /> takes that lock only to snapshot the
///     armed cursor before querying the live journal outside it.
/// </remarks>
internal sealed class WatchCatchUp(ScanContext context, ScanBlock block)
{
    ScanContext Context { get; } = context;
    ScanBlock Block { get; } = block;

    /// <summary>
    ///     A catch-up wait issued while the watch is requested and no instance is current, the
    ///     window between a rescan retiring the old watch and registering its replacement. The
    ///     replacement instance adopts it as its own catch-up waiter; a refusal or lost catch-up
    ///     faults it, and a stop or disposal cancels it.
    /// </summary>
    TaskCompletionSource? _restartPendingWaiter;

    /// <summary>
    ///     The failure of the root's last start when that start left no current instance: the
    ///     source threw, or the root's block cannot be resumed. It is what makes the root read
    ///     <see cref="WatchState.Faulted" /> with no instance, and what a catch-up wait
    ///     then faults with. The start already threw it to its caller, so a stop never rethrows
    ///     it; the root's next start, a stop, or a rescan that replaces the block clears it.
    /// </summary>
    Exception? _refusedStartFault;

    /// <summary>The lost catch-up a retrying scan operation is rescanning for, while it retries.</summary>
    JournalCatchUpLostException? _retriedLostCatchUp;

    internal bool IsRetryingLostCatchUpLocked => _retriedLostCatchUp is not null;

    internal bool HasRefusedStartLocked => _refusedStartFault is not null;

    internal bool IsRecoveryStoppedLocked =>
        Block.ConsecutiveLostCatchUpsLocked >= FileIndex.LostCatchUpRecoveryLimit;

    /// <summary>
    ///     The task a wait on the root follows: the fault of a lost catch-up being retried, the
    ///     current instance's catch-up, the fault of a failed or refused start, or, while the watch
    ///     is requested with no current instance, the root's restart-pending waiter, which the
    ///     replacement instance adopts; null when the root has no catch-up to wait for. The caller
    ///     holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    internal Task? GetWaitLocked(WatchInstance? current, bool anyRequest)
    {
        if (_retriedLostCatchUp is { } retried)
        {
            return Task.FromException(retried);
        }

        if (current is { } instance)
        {
            return instance.CatchUp.Waiter.Task;
        }

        if (_refusedStartFault is { } refused)
        {
            return Task.FromException(refused);
        }

        return anyRequest
            ? (_restartPendingWaiter ??=
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task
            : null;
    }

    /// <summary>
    ///     Hands the root's restart-pending waiter, if any, to the instance being registered. The
    ///     caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    internal TaskCompletionSource? TakeRestartPendingWaiterLocked()
    {
        var waiter = _restartPendingWaiter;
        _restartPendingWaiter = null;
        return waiter;
    }

    /// <summary>
    ///     Faults the root's restart-pending waiter, if any, with the reason no replacement watch
    ///     will adopt it. The caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    internal void FaultRestartPendingWaiterLocked(Exception exception)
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
    ///     Records a lost catch-up against this root's catch-up state, faulting any restart-pending waiter.
    ///     Below the limit, a watched root records the retried loss; at the limit, <paramref name="stoppedLoss" />
    ///     is set and retained as the refused-start failure. The caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    internal WatchFault RecordLostCatchUpLocked(JournalCheckpointLoss catchUpLoss, bool anyRequest,
        out JournalCatchUpLostException? stoppedLoss)
    {
        var recoveryStopped = IsRecoveryStoppedLocked;
        var lost = new JournalCatchUpLostException(
            DescribeLostCatchUp(Block.ConsecutiveLostCatchUpsLocked, recoveryStopped, catchUpLoss));
        _retriedLostCatchUp = !recoveryStopped && anyRequest ? lost : null;
        FaultRestartPendingWaiterLocked(lost);
        if (recoveryStopped)
        {
            _refusedStartFault = lost;
            stoppedLoss = lost;
        }
        else
        {
            stoppedLoss = null;
        }

        return WatchFault.ForLostCatchUp(Context.Volume, lost, isRetried: !recoveryStopped);
    }

    /// <summary>Clears the retried lost catch-up when the scan operation ends. The caller holds <see cref="ScanContext.StateLock" />.</summary>
    internal void EndLostCatchUpRetryLocked() => _retriedLostCatchUp = null;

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

    /// <summary>
    ///     Asks the live journal whether a volume whose watch just died is still inside it, and
    ///     returns a <see cref="JournalCheckpointLoss" /> when it is not. The position asked
    ///     about is the root's block header cursor, which is both where
    ///     <see cref="BuildWatchTarget(RootBlock)" /> armed the watch from and where every
    ///     applied batch has since advanced it to, so this is the same question over the same
    ///     numbers that <see cref="CanonicalCacheSlot.RejectUnresumableCheckpoint" /> asks of a cached block at
    ///     open. Running it on every watch fault rather than on a classified subset of them is
    ///     deliberate: the native layer turns a journal error into a message and no error code
    ///     reaches managed code, so the only honest classifier is the journal itself. A fault
    ///     with an unrelated cause finds nothing, because the position is still there, not
    ///     because the exception was inspected.
    /// </summary>
    /// <remarks>
    ///     The journal read runs outside <see cref="ScanContext.StateLock" />, and what it answers is a
    ///     point-in-time fact about a journal that keeps moving, which is all it claims to be.
    ///     It runs before the fault is settled, so the fault's one event is noted with the loss already
    ///     recorded, whichever thread delivers it. The settlement records the loss only while
    ///     <paramref name="instance" /> is still the root's current watch, whose armed block is then
    ///     still published, so a rescan that swapped the block in the meantime, and cleared the reports that explained the old
    ///     one with it, is not undone by this, and neither is a newer watch.
    ///     <para>
    ///         What this deliberately does not do is clear a report it did not produce. A root
    ///         can already carry one from <see cref="JournalCheckpointLossDetection.RootOpening" />,
    ///         which explains why this session cold-scanned and which an unrelated fault does
    ///         not falsify. A loss found here replaces it, as the newer fact about the same
    ///         root; anything else leaves it alone, and
    ///         <see cref="JournalCheckpointLoss.DetectedDuring" /> is what keeps the two
    ///         distinguishable to a <see cref="FileIndex.WatchChanged" /> handler.
    ///     </para>
    /// </remarks>
    internal JournalCheckpointLoss? FindEndedWatchLoss(WatchInstance instance,
        Func<WatchInstance, bool> isCurrentOverItsBlockLocked)
    {
        UsnJournalCursor cursor;
        lock (Context.StateLock)
        {
            if (!isCurrentOverItsBlockLocked(instance))
            {
                return null;
            }

            cursor = instance.ArmedBlock.Block.Header.JournalCursor;
        }

        return JournalCheckpointCheck.Check(Context.Volume, cursor, JournalCheckpointLossDetection.LiveWatch);
    }

    /// <summary>
    ///     The failure of a watch over a volume whose block's journal cursor cannot be resumed: a
    ///     cache-only open adopted the block despite a lost checkpoint, or the scan that produced it
    ///     lost its journal catch-up, which <paramref name="because" /> says
    ///     (<see cref="ScanBlock.UnresumableReasonLocked" />). Resuming from that cursor would read a position the
    ///     journal no longer holds. Writes nothing.
    /// </summary>
    static JournalCheckpointUnresumableException UnresumableCheckpointFailure(RootBlock rootBlock, string because) =>
        new(
            $"Root {rootBlock.Root} cannot be watched: {because} Call FileIndex.RescanAsync " +
            "for this root before watching it.");

    /// <summary>
    ///     Refuses a consumer start while the block that lost its live checkpoint is still published,
    ///     recording the refusal and faulting any restart-pending wait. Returns null when no proven
    ///     live-watch loss applies. The caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    internal JournalCheckpointUnresumableException? TryRefuseProvenLiveWatchLossLocked(bool restart,
        bool isRecoveryPending)
    {
        if (restart || !Block.HasProvenLiveWatchLossLocked)
        {
            return null;
        }

        var guidance = isRecoveryPending
            ? "Let automatic recovery replace the block, or call FileIndex.RescanAsync if a replacement is still needed."
            : "Call FileIndex.RescanAsync for this root to replace the block before watching it.";
        var failure = new JournalCheckpointUnresumableException(
            $"Root {Context.Root} cannot be watched: its live-watch checkpoint could no longer be resumed. " +
            guidance);
        RecordRefusedStartLocked(failure);
        return failure;
    }

    /// <summary>
    ///     Refuses a start over <paramref name="armedBlock" /> when the published block's cursor is unresumable,
    ///     recording the refusal and faulting any restart-pending wait. Returns null when the cursor can be resumed.
    ///     The caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    internal JournalCheckpointUnresumableException? TryRefuseUnresumableBlockLocked(RootBlock armedBlock)
    {
        if (Block.UnresumableReasonLocked is not { } because)
        {
            return null;
        }

        var refusal = UnresumableCheckpointFailure(armedBlock, because);
        RecordRefusedStartLocked(refusal);
        return refusal;
    }

    /// <summary>
    ///     When the root's published block cannot be resumed and the watch is still requested, records the refusal
    ///     <see cref="FileIndex.StartWatchingAsync" /> would record without a start. Returns null otherwise.
    ///     The caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    internal JournalCheckpointUnresumableException? TryRefuseOverUnresumableBlockLocked(bool anyRequest)
    {
        if (Block.WatchableLocked is not { } rootBlock || Block.UnresumableReasonLocked is not { } because ||
            !anyRequest)
        {
            return null;
        }

        var refusal = UnresumableCheckpointFailure(rootBlock, because);
        RecordRefusedStartLocked(refusal);
        return refusal;
    }

    /// <summary>
    ///     Records a refused start and faults any restart-pending wait while leaving the watch request in place.
    ///     The caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    void RecordRefusedStartLocked(InvalidOperationException failure)
    {
        _refusedStartFault = failure;
        FaultRestartPendingWaiterLocked(failure);
    }

    /// <summary>Records a failed start that left no current instance. The caller holds <see cref="ScanContext.StateLock" />.</summary>
    internal void RecordFailedStartLocked(Exception exception) => _refusedStartFault = exception;

    /// <summary>Clears any retained failed or refused start. The caller holds <see cref="ScanContext.StateLock" />.</summary>
    internal void ClearRefusedStartLocked() => _refusedStartFault = null;

    /// <summary>
    ///     Clears any retained failed or refused start and cancels any restart-pending waiter when every request
    ///     is withdrawn. The caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    internal void WithdrawEveryRequestLocked()
    {
        _refusedStartFault = null;
        CancelRestartPendingWaiterLocked();
    }

    /// <summary>The failure of a start over a volume with no MFT-backed block. Writes nothing.</summary>
    internal InvalidOperationException StartWithoutWatchableBlockFailure() =>
        new($"Root {Context.Root} has no MFT-backed block, so there is no journal cursor to watch from.");

    /// <summary>The watch target at the journal cursor persisted in the volume's block header.</summary>
    internal IndexWatchTarget BuildWatchTarget(RootBlock rootBlock)
        => new(Context.Volume, rootBlock.Block.Header.JournalCursor);
}
