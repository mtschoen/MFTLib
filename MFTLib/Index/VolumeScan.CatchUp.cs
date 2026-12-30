namespace MFTLib.Index;

internal sealed partial class VolumeScan
{
    bool IsRecoveryStoppedLocked => Block.ConsecutiveLostCatchUpsLocked >= FileIndex.LostCatchUpRecoveryLimit;

    /// <summary>The lost catch-up a retrying scan operation is rescanning for, while it retries.</summary>
    JournalCatchUpLostException? _retriedLostCatchUp;

    /// <summary>
    ///     What one entry of the scan operation asks of it. <see cref="ForSettle" /> is the open's cold
    ///     scan, <see cref="ForRescan" /> a manual rescan or an automatic recovery.
    /// </summary>
    /// <param name="Recovery">The automatic recovery this operation runs for, or null.</param>
    /// <param name="ClearsCheckpointLoss">
    ///     The first publish clears the root's report: a manual rescan replaces what the report explained.
    /// </param>
    /// <param name="TakesCanonicalSlot">Decides, before each attempt, whether it writes the canonical slot.</param>
    /// <param name="OpeningReport">The report the open's cached block raised, published with the first outcome.</param>
    /// <param name="ReleasesUnexposedBlock">
    ///     An open's retry may release the lost block it replaces when no view has returned yet.
    /// </param>
    readonly record struct ScanOperation(
        RecoveryTicket? Recovery,
        bool ClearsCheckpointLoss,
        Func<bool> TakesCanonicalSlot,
        JournalCheckpointLoss? OpeningReport,
        bool ReleasesUnexposedBlock);

    /// <summary>The open's cold scan: the settle fixed the canonical slot, sweep and decline included.</summary>
    static ScanOperation ForSettle(bool ownsCanonicalSlot, JournalCheckpointLoss? openingReport) =>
        new(Recovery: null, ClearsCheckpointLoss: false, () => ownsCanonicalSlot, openingReport,
            ReleasesUnexposedBlock: true);

    /// <summary>
    ///     A manual rescan or a recovery: each attempt takes the canonical slot when it can, so a root
    ///     scanned privately while another index held the slot moves into it once the slot is free.
    /// </summary>
    ScanOperation ForRescan(RecoveryTicket? recovery) =>
        new(recovery, ClearsCheckpointLoss: recovery is null, () => _cacheSlot.CanOwnCanonicalSlot && _cacheSlot.EnsureCanonicalOwnership(),
            OpeningReport: null, ReleasesUnexposedBlock: false);

    /// <summary>
    ///     The one scan operation of a root, run with the root's lifecycle gate held by the open's cold
    ///     scan, a manual rescan and a recovery: produce, publish, and, when the published block's
    ///     catch-up was lost, raise <see cref="WatchFaultKind.CatchUpLost" /> to the attached views
    ///     (while one requests the watch, or when the loss changes the root's state) and scan again at once while the root's count is below
    ///     <see cref="FileIndex.LostCatchUpRecoveryLimit" />. A sibling index sharing the scan can request the
    ///     watch while an open retries, so the open raises the fault too. The fault is raised with no
    ///     write gate and no <see cref="ScanContext.StateLock" /> held, while this operation still holds the
    ///     lifecycle gate; the first publication has retired and drained the old pump, so delivery
    ///     between retries stays serialized. Production before that publication keeps a healthy pump
    ///     running. Only the first attempt's publish of a manual rescan clears the root's
    ///     checkpoint-loss report, so a retry keeps the report the loss produced, and a recovery keeps
    ///     the report that explains why it rescanned. A recovery also re-checks that the watch is
    ///     still requested before each further attempt, and stops with the attempt it has once a stop
    ///     has cleared the request. Returns the final attempt, with
    ///     <see cref="ScanAttempt.StoppedLoss" /> set when the count reached the limit. Every exit
    ///     (a publish, no block, a throw or a cancellation) ends the root's lost-catch-up retry.
    /// </summary>
    async Task<ScanAttempt> RunScanOperationAsync(ScanOperation operation, CancellationToken cancellationToken)
    {
        try
        {
            var firstAttempt = true;
            while (true)
            {
                var attempt = await ScanAndPublishAsync(operation, firstAttempt, cancellationToken)
                    .ConfigureAwait(false);
                firstAttempt = false;
                if (attempt.CatchUpLoss is not { } catchUpLoss)
                {
                    return attempt;
                }

                if (RecordLostCatchUp(catchUpLoss) is { } stoppedLoss)
                {
                    return attempt with { StoppedLoss = stoppedLoss };
                }

                if (operation.Recovery is not null)
                {
                    bool watchRequested;
                    lock (Context.StateLock)
                    {
                        watchRequested = _watchRequests.AnyLocked;
                    }

                    if (!watchRequested)
                    {
                        return attempt;
                    }
                }
            }
        }
        finally
        {
            lock (Context.StateLock)
            {
                _retriedLostCatchUp = null;
                NoteWatchChangeLocked();
            }

            RaiseWatchChanges();
        }
    }

    /// <summary>
    ///     Publishes what a lost catch-up means for the root, records it as the outstanding fault of the
    ///     views requesting the watch now, and raises its one event. Returns the loss that stopped
    ///     automatic recovery, or null when another scan follows. Below the limit a watched root reads <see cref="WatchState.Recovering" />
    ///     while the next scan runs. At the limit the root's watch is refused with the exception as its
    ///     failure, so it reads <see cref="WatchState.Faulted" /> with the exception's message.
    /// </summary>
    JournalCatchUpLostException? RecordLostCatchUp(JournalCheckpointLoss catchUpLoss)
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
            NoteWatchChangeLocked(fault);
        }

        RaiseWatchChanges();
        return recoveryStopped ? lost : null;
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
