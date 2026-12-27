namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class VolumeScan
    {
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
        ///     catch-up was lost, raise <see cref="WatchFaultKind.CatchUpLost" /> to the views requesting
        ///     the watch at that moment and scan again at once while the root's count is below
        ///     <see cref="LostCatchUpRecoveryLimit" />. A sibling index sharing the scan can request the
        ///     watch while an open retries, so the open raises the fault too. The fault is raised with no
        ///     write gate and no <see cref="StateLock" /> held, while this operation still holds the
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

                    var recorded = RecordLostCatchUp(catchUpLoss);
                    RaiseWatchFaulted(recorded.Fault, recorded.Recipients);
                    if (recorded.StoppedLoss is { } stoppedLoss)
                    {
                        return attempt with { StoppedLoss = stoppedLoss };
                    }

                    if (operation.Recovery is not null)
                    {
                        bool watchRequested;
                        lock (StateLock)
                        {
                            watchRequested = AnyRequestLocked;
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
                lock (StateLock)
                {
                    _retriedLostCatchUp = null;
                    NoteWatchStateLocked();
                }

                RaiseWatchStateChanged();
            }
        }

        /// <summary>One recorded lost catch-up: what the scan operation raises and whether it stops.</summary>
        /// <param name="Fault">The fault to raise.</param>
        /// <param name="Recipients">The views the fault is raised to.</param>
        /// <param name="StoppedLoss">The loss that stopped automatic recovery, or null when another scan follows.</param>
        readonly record struct LostCatchUp(
            WatchFault Fault,
            IndexView[] Recipients,
            JournalCatchUpLostException? StoppedLoss);

        /// <summary>
        ///     Publishes what a lost catch-up means for the root before its fault is raised, and captures
        ///     the views requesting the watch now as the fault's recipients, recording it as each one's
        ///     outstanding fault. Below the limit a watched root reads <see cref="WatchState.Recovering" />
        ///     while the next scan runs. At the limit the root's watch is refused with the exception as its
        ///     failure, so it reads <see cref="WatchState.Faulted" /> with the exception's message.
        /// </summary>
        LostCatchUp RecordLostCatchUp(JournalCheckpointLoss catchUpLoss)
        {
            var volume = Volume;
            LostCatchUp recorded;
            lock (StateLock)
            {
                var recoveryStopped = IsRecoveryStoppedLocked;
                var lost = new JournalCatchUpLostException(
                    DescribeLostCatchUp(_consecutiveLostCatchUps, recoveryStopped, catchUpLoss));
                _retriedLostCatchUp = !recoveryStopped && AnyRequestLocked ? lost : null;
                FaultRestartPendingWaiterLocked(lost);
                if (recoveryStopped)
                {
                    // A recovery that reaches the limit ends here, so the root reads Faulted with
                    // this loss as its cause now, before the loss is reported, rather than when the
                    // recovery returns.
                    if (_recoveryPhase == RecoveryState.Recovering)
                    {
                        _recoveryPhase = RecoveryState.None;
                    }

                    _refusedStartFault = lost;
                    _watchFailureMessage = lost.Message;
                }

                var fault = WatchFault.ForLostCatchUp(volume, lost, isRetried: !recoveryStopped);
                recorded = new LostCatchUp(fault, CaptureFaultLocked(fault, _requests.Keys),
                    recoveryStopped ? lost : null);
                NoteWatchStateLocked(fault);
            }

            RaiseWatchStateChanged();
            return recorded;
        }

        string DescribeLostCatchUp(int consecutiveLostCatchUps, bool recoveryStopped,
            JournalCheckpointLoss catchUpLoss)
        {
            if (!recoveryStopped)
            {
                return $"Root {Root}: the journal no longer held the cursor armed before the scan when the " +
                       $"scan finished, so its catch-up was lost ({consecutiveLostCatchUps} in a row). The root is " +
                       "being scanned again.";
            }

            var remedy = catchUpLoss.SizeThatWouldHaveRetained is { } size
                ? $"Grow the volume's USN journal to at least {size} bytes (BrokerSession.GrowUsnJournalAsync), " +
                  "then call FileIndex.RescanAsync for this root."
                : "Call FileIndex.RescanAsync for this root.";
            return $"Root {Root}: {consecutiveLostCatchUps} scans in a row lost their journal catch-up, so " +
                   $"the root keeps its last block, which cannot be watched. {remedy}";
        }
    }
}
