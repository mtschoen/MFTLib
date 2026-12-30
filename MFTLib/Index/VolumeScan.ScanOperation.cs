namespace MFTLib.Index;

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

                if (Watch.RecordLostCatchUp(catchUpLoss) is { } stoppedLoss)
                {
                    return attempt with { StoppedLoss = stoppedLoss };
                }

                if (operation.Recovery is not null)
                {
                    bool watchRequested;
                    lock (Context.StateLock)
                    {
                        watchRequested = Watch.AnyRequestLocked;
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
            Watch.EndLostCatchUpRetry();
        }
    }

    /// <summary>What one attempt of a scan operation did.</summary>
    /// <param name="Published">False when the producer returned no block, so nothing was published.</param>
    /// <param name="ProducerFailure">The producer's failure when it returned no block.</param>
    /// <param name="ProducerFailureMessage">What the root's status reports for that failure.</param>
    /// <param name="CatchUpLoss">Set when the published block's catch-up was lost.</param>
    /// <param name="StoppedLoss">
    ///     The loss that reached <see cref="FileIndex.LostCatchUpRecoveryLimit" /> and stopped the operation; each
    ///     entry decides what it means for its caller.
    /// </param>
    readonly record struct ScanAttempt(
        bool Published,
        Exception? ProducerFailure = null,
        string? ProducerFailureMessage = null,
        JournalCheckpointLoss? CatchUpLoss = null,
        JournalCatchUpLostException? StoppedLoss = null);

    /// <summary>
    ///     One attempt of a scan operation: produces a block for the root and publishes it, or,
    ///     when the producer returns none, records the producer's failure against the root and
    ///     publishes nothing. A root with a block has its canonical file renamed aside first and
    ///     restored whenever nothing replaces it. From the rename-aside until publication or the
    ///     restore, the production marker parks any watch growth of the superseded block. Only the
    ///     first attempt carries the operation's opening report, in its outcome whether or not it produced a
    ///     block, and may clear the root's report.
    /// </summary>
    async Task<ScanAttempt> ScanAndPublishAsync(ScanOperation operation, bool firstAttempt,
        CancellationToken cancellationToken)
    {
        Context.ThrowIfClosing(cancellationToken);
        var openingReport = firstAttempt ? operation.OpeningReport : null;

        // The rename-aside is licensed by the owner lock: an index that does not hold it (its
        // block came from a private scan while another index owned the slot) scans privately
        // again and never touches the canonical file.
        var cacheSlot = _cacheSlot;
        var heldOwnerLock = cacheSlot.HoldsCanonicalOwnership();
        var takesCanonicalSlot = operation.TakesCanonicalSlot();
        var tookOwnerLock = takesCanonicalSlot && !heldOwnerLock;
        ScanBlock.ProductionStart start;
        try
        {
            start = await Block.BeginProductionAsync(takesCanonicalSlot, tookOwnerLock, cancellationToken)
                .ConfigureAwait(false);
        }
        catch when (tookOwnerLock)
        {
            // Failed or cancelled before production started: give back the owner lock this attempt
            // took, so the slot is not held for a block that stays private.
            lock (Context.StateLock)
            {
                cacheSlot.ReleaseCanonicalOwnership();
            }

            throw;
        }

        ScanOutcome produced;
        try
        {
            produced = await _production.ProduceAsync(start.Target,
                cacheSlot.DescribeCacheLocation(start.Target.OwnsCanonicalSlot), Block.GrowthMinimum(), cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            Block.AbandonProduction(start, producedBlock: null);
            throw;
        }

        if (produced.Produced is not { } fresh)
        {
            Block.AbandonProduction(start, producedBlock: null);
            Block.RecordOutcome(produced.WithCheckpointLoss(openingReport));
            return new ScanAttempt(Published: false, produced.Cause, produced.Failure?.Failure.Message);
        }

        Publication publication;
        try
        {
            publication = await PublishBlockAsync(fresh, openingReport ?? produced.CheckpointLoss,
                clearsCheckpointLoss: firstAttempt && operation.ClearsCheckpointLoss, operation.Recovery,
                operation.ReleasesUnexposedBlock, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Block.AbandonProduction(start, fresh.Block);
            throw;
        }

        // Ownership has passed to the snapshot. Teardown cannot enter the unpublished-block cleanup.
        await CompletePublicationAsync(publication).ConfigureAwait(false);
        return new ScanAttempt(Published: true, CatchUpLoss: fresh.CatchUpLoss);
    }
}
