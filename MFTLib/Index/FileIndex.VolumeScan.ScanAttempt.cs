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
        /// <param name="ConsecutiveLostCatchUps">The root's count after a publish.</param>
        /// <param name="StoppedLoss">
        ///     The loss that reached <see cref="LostCatchUpRecoveryLimit" /> and stopped the operation; each
        ///     entry decides what it means for its caller.
        /// </param>
        readonly record struct ScanAttempt(
            bool Published,
            Exception? ProducerFailure = null,
            string? ProducerFailureMessage = null,
            JournalCheckpointLoss? CatchUpLoss = null,
            int ConsecutiveLostCatchUps = 0,
            JournalCatchUpLostException? StoppedLoss = null);

        /// <summary>
        ///     One attempt of a scan operation: produces a block for the root and publishes it, or,
        ///     when the producer returns none, records the producer's failure against the root and
        ///     publishes nothing. A root with a block has its canonical file renamed aside first and
        ///     restored whenever nothing replaces it. From the rename-aside until publication or the
        ///     restore, the production marker parks any watch growth of the superseded block. Only the
        ///     first attempt carries the operation's opening report and may clear the root's report.
        /// </summary>
        async Task<ScanAttempt> ScanAndPublishAsync(ScanOperation operation, bool firstAttempt,
            CancellationToken cancellationToken)
        {
            ThrowIfClosing(cancellationToken);
            var openingReport = firstAttempt ? operation.OpeningReport : null;

            // The rename-aside is licensed by the owner lock: an index that does not hold it (its
            // block came from a private scan while another index owned the slot) scans privately
            // again and never touches the canonical file.
            var heldOwnerLock = HoldsCanonicalOwnership();
            var takesCanonicalSlot = operation.TakesCanonicalSlot();
            ScanBlockTarget target;
            RetiredCanonicalFile? retired;
            try
            {
                (target, retired) = await BeginProductionAsync(takesCanonicalSlot, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (takesCanonicalSlot && !heldOwnerLock)
            {
                // Cancelled at the write-gate wait, before anything in the slot moved: give back the owner
                // lock this attempt took, so the slot is not held for a block that stays private.
                lock (StateLock)
                {
                    ReleaseCanonicalOwnershipLocked();
                }

                throw;
            }

            PendingRootResult produced;
            try
            {
                produced = await ProduceRootBlockAsync(target.Path, target.DeleteOnClose, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                EndUnpublishedProduction(() => DiscardUnproducedTarget(target, retired));
                throw;
            }

            if (produced.Block is not { } block)
            {
                EndUnpublishedProduction(() => DiscardUnproducedTarget(target, retired));
                var failureMessage = produced.RequireFailureMessage(Root);
                RecordProducerFailure(produced, openingReport);
                return new ScanAttempt(Published: false, produced.ProducerFailure, failureMessage);
            }

            Publication publication;
            try
            {
                publication = await PublishBlockAsync(block, produced with
                {
                    CacheLocation = DescribeCacheLocation(target.OwnsCanonicalSlot),
                    CheckpointLoss = openingReport
                }, clearsCheckpointLoss: firstAttempt && operation.ClearsCheckpointLoss, operation.Recovery,
                    operation.ReleasesUnexposedBlock, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Never published, so it owns no references; its mapping is closed directly.
                block.Dispose();
                EndUnpublishedProduction(() => RestoreRetiredFile(retired));
                throw;
            }

            // Ownership has passed to the snapshot. Teardown cannot enter the unpublished-block cleanup.
            await CompletePublicationAsync(publication).ConfigureAwait(false);
            return new ScanAttempt(Published: true, CatchUpLoss: produced.CatchUpLoss,
                ConsecutiveLostCatchUps: publication.ConsecutiveLostCatchUps);
        }

        /// <summary>
        ///     Records an attempt's scan failure kind on the root's runtime, retaining the previous block
        ///     when present. A root left without a block reads <see cref="RootState.Failed" /> and gives up
        ///     the canonical slot. An open's first attempt carries the report its cached block raised, which
        ///     replaces the root's report; with none, the root keeps the report it has.
        /// </summary>
        void RecordProducerFailure(PendingRootResult failed, JournalCheckpointLoss? openingReport)
        {
            lock (StateLock)
            {
                _failure = new RootFailure(failed.ScanFailureKind,
                    failed.RequireFailureMessage(Root));
                _lastMftFailure = failed.ScanFailureKind == RootFailureKind.MftUnavailable ? failed.MftUnavailable : null;
                if (openingReport is not null)
                {
                    _checkpointLoss = openingReport;
                }

                if (Block is null)
                {
                    _lastResult = failed;
                    BlocklessState = RootState.Failed;
                    ReleaseCanonicalOwnershipLocked();
                }
            }
        }
    }
}
