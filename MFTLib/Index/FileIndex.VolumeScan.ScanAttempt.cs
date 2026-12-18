namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class VolumeScan
    {
        /// <summary>What one attempt of a scan operation did.</summary>
        /// <param name="Published">False when the producer returned no block, so nothing was published.</param>
        /// <param name="ProducerFailure">The producer's failure when it returned no block.</param>
        /// <param name="ProducerFailureMessage">What the root's status reports for that failure.</param>
        /// <param name="CatchUpLoss">Set when the published block's catch-up was lost.</param>
        /// <param name="StoppedLoss">
        ///     The loss that reached <see cref="LostCatchUpRecoveryLimit" /> and stopped the operation; each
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
            ThrowIfClosing(cancellationToken);
            var openingReport = firstAttempt ? operation.OpeningReport : null;

            // The rename-aside is licensed by the owner lock: an index that does not hold it (its
            // block came from a private scan while another index owned the slot) scans privately
            // again and never touches the canonical file.
            var cacheSlot = _cacheSlot;
            var heldOwnerLock = cacheSlot.HoldsCanonicalOwnership();
            var takesCanonicalSlot = operation.TakesCanonicalSlot();
            var releaseCanonicalOwnership = takesCanonicalSlot && !heldOwnerLock;
            CanonicalCacheSlot.ScanBlockTarget target;
            CanonicalCacheSlot.RetiredCanonicalFile? retired;
            try
            {
                (target, retired) = await BeginProductionAsync(takesCanonicalSlot, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch when (releaseCanonicalOwnership)
            {
                // Failed or cancelled before production started: give back the owner lock this attempt
                // took, so the slot is not held for a block that stays private.
                lock (StateLock)
                {
                    cacheSlot.ReleaseCanonicalOwnership();
                }

                throw;
            }

            ScanOutcome produced;
            try
            {
                produced = await ProduceRootBlockAsync(target.Path, target.DeleteOnClose,
                    cacheSlot.DescribeCacheLocation(target.OwnsCanonicalSlot), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                EndUnpublishedProduction(() => cacheSlot.DiscardUnproducedTarget(target, retired),
                    releaseCanonicalOwnership);
                throw;
            }

            if (produced.Produced is not { } fresh)
            {
                EndUnpublishedProduction(() => cacheSlot.DiscardUnproducedTarget(target, retired),
                    releaseCanonicalOwnership);
                RecordOutcome(produced.WithCheckpointLoss(openingReport));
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
                // Never published, so it owns no references; its mapping is closed directly.
                fresh.Block.Dispose();
                EndUnpublishedProduction(() => cacheSlot.RestoreRetiredFile(retired), releaseCanonicalOwnership);
                throw;
            }

            // Ownership has passed to the snapshot. Teardown cannot enter the unpublished-block cleanup.
            await CompletePublicationAsync(publication).ConfigureAwait(false);
            return new ScanAttempt(Published: true, CatchUpLoss: fresh.CatchUpLoss);
        }
    }
}
