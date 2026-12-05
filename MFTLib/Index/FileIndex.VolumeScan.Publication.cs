namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class VolumeScan
    {
        /// <summary>
        ///     The block's ownership passes to a new lineage (<see cref="MappedBlock" />), which releases
        ///     each of its mappings through their release states (see its own summary), not through
        ///     <see cref="IDisposable" />.
        /// </summary>
        RootBlock BuildRootBlock(BlockFile block)
        {
            block.Diagnostics = Diagnostics;
            return new RootBlock(BlockRoot, block, rootDirectoryPath: Resolved.RenderRootDirectory,
                mftSource: Options.MftSource);
        }

        /// <summary>
        ///     The one writer of a root's scan outcomes, as selective writes: what an outcome does not name stays
        ///     as it is. The caller holds <see cref="StateLock" />; a published outcome is recorded only inside the
        ///     publish step's commit section, which binds its block in the same section.
        ///     <list type="bullet">
        ///         <item>
        ///             Published: replaces the block's facts, clears the last scan failure, and counts the catch-up.
        ///             A lost one adds to the count, marks the block unresumable and makes the loss the root's report
        ///             as the newer fact, leaving a stopped recovery stopped. A held one zeroes the count, clears the
        ///             stopped flag, records a cache-only adoption's unresumable cursor, and replaces the report with
        ///             the outcome's, or clears it only when <paramref name="clearsCheckpointLoss" /> says the
        ///             publishing operation replaces what it explained. It never writes the root's state or block.
        ///         </item>
        ///         <item>
        ///             Failed: records the failure, and replaces the report only with one the outcome carries. A
        ///             published block keeps its facts, owner and healthy watch, and the loss count, stopped flag and
        ///             unresumable reason never change; a root with no block reads Failed and gives up the slot.
        ///         </item>
        ///         <item>Offline: the root has no block, facts or failure.</item>
        ///     </list>
        /// </summary>
        void RecordOutcomeLocked(ScanOutcome outcome, bool clearsCheckpointLoss = false)
        {
            if (outcome.Produced is { } produced)
            {
                _publishedFacts = produced.Facts;
                _scanFailure = null;
                RecordCatchUpLocked(produced, outcome.CheckpointLoss, clearsCheckpointLoss);
            }
            else if (outcome.Failure is { } failure)
            {
                _scanFailure = failure;
                if (outcome.CheckpointLoss is { } report)
                {
                    _checkpointLoss = report;
                }

                if (Block is null)
                {
                    _publishedFacts = null;
                    BlocklessState = RootState.Failed;
                    ReleaseCanonicalOwnershipLocked();
                }
            }
            else
            {
                BlocklessState = RootState.Offline;
                Block = null;
                _publishedFacts = null;
                _scanFailure = null;
            }
        }

        /// <summary>The catch-up part of <see cref="RecordOutcomeLocked" />'s published branch.</summary>
        void RecordCatchUpLocked(ProducedBlock produced, JournalCheckpointLoss? report, bool clearsCheckpointLoss)
        {
            if (produced.CatchUpLoss is { } catchUpLoss)
            {
                _consecutiveLostCatchUps++;
                _checkpointLoss = catchUpLoss;
                _unresumableCheckpoint = UnresumableCheckpointReason.LostCatchUp;
                return;
            }

            _consecutiveLostCatchUps = 0;
            _recoveryStopped = false;
            _unresumableCheckpoint = produced.CacheOnlyUnresumable
                ? UnresumableCheckpointReason.CacheOnlyAdoption
                : null;
            if (report is not null)
            {
                _checkpointLoss = report;
            }
            else if (clearsCheckpointLoss)
            {
                _checkpointLoss = null;
            }
        }

        /// <summary>Records a blockless outcome under <see cref="StateLock" />.</summary>
        void RecordOutcome(ScanOutcome outcome)
        {
            lock (StateLock)
            {
                RecordOutcomeLocked(outcome);
            }
        }

        /// <summary>
        ///     What one commit left for the publishing operation to finish once it is outside the
        ///     unpublished-block rollback, holding only the lifecycle gate.
        /// </summary>
        /// <param name="ConsecutiveLostCatchUps">The root's count after the commit.</param>
        /// <param name="Handoff">The retired watch to drain.</param>
        /// <param name="Unexposed">
        ///     The replaced block when an open's own retry superseded it before any view returned, so no
        ///     handle can reach it; released at once rather than retired.
        /// </param>
        readonly record struct Publication(int ConsecutiveLostCatchUps, WatchHandoff Handoff, RootBlock? Unexposed);

        /// <summary>
        ///     The one publish step, for a warm adoption, a cold open, a rescan and a recovery: under the
        ///     root's write gate, then <see cref="StateLock" />, builds the <see cref="RootBlock" /> over
        ///     <paramref name="block" />, commits it, records <paramref name="published" /> through
        ///     <see cref="RecordOutcomeLocked" />, and publishes the snapshot. A batch on the root therefore lands on the old block before this or is
        ///     dropped after it. The closing check runs at the commit point under the lock, so an index whose
        ///     last view detached while this waited never publishes. Retirement and publication share the
        ///     state-lock section. A manual rescan clears any recovery queued during production in that same
        ///     section; an automatic <paramref name="recovery" /> keeps its own ticket and state. The same
        ///     section clears the production marker, so a growth parked on it finds its watch retired. The
        ///     replaced block is retired, except that an open's retry (<paramref name="releasesUnexposedBlock" />)
        ///     hands back a replaced block no returned view could have reached, for release after the commit.
        /// </summary>
        async Task<Publication> PublishBlockAsync(BlockFile block, ScanOutcome published,
            bool clearsCheckpointLoss, RecoveryTicket? recovery, bool releasesUnexposedBlock,
            CancellationToken cancellationToken)
        {
            await WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                Hooks.PublishInsideWriteGate?.Invoke();
                var rootBlock = BuildRootBlock(block);
                var bindings = BindViews(rootBlock.Mapped);
                lock (StateLock)
                {
                    ThrowIfClosing(cancellationToken);
                    // Abandonment is decided under this lock from the callers' own state, before any
                    // cancellation callback lands, so a caller cancelled or disposed now never publishes.
                    if (recovery is null && _runningRescan is { } running && running.IsAbandonedByEveryCallerLocked())
                    {
                        throw new OperationCanceledException("Every caller of the rescan cancelled.");
                    }

                    var replaced = Block;
                    if (replaced is not null)
                    {
                        new BlockWriter(block).AdvanceGenerationPast(replaced.Block.Generation);
                    }

                    var handoff = RetireWatchAtCommitLocked();
                    if (recovery is null)
                    {
                        ClearRecoveryLocked();
                    }

                    var unexposed = SupersedeBlockLocked(replaced, releasesUnexposedBlock);
                    PublishBindingsLocked(rootBlock, bindings);
                    ClearProductionMarkerLocked();
                    if (recovery is not null)
                    {
                        recovery.FailedBlock = rootBlock;
                    }

                    RecordOutcomeLocked(published, clearsCheckpointLoss);
                    NoteWatchStateLocked();
                    return new Publication(_consecutiveLostCatchUps, handoff, unexposed);
                }
            }
            finally
            {
                WriteGate.Release();
                RaiseWatchStateChanged();
            }
        }

        /// <summary>
        ///     Retires <paramref name="replaced" />, or returns it for release when the publisher may release
        ///     an unexposed block and no view has returned from its open yet: until then no caller holds the
        ///     index, so nothing can have borrowed the block or kept a handle into it. A returned view, even one
        ///     whose open failed or declined, can hold a routed handle, so its presence retires the block. The
        ///     caller holds <see cref="StateLock" />.
        /// </summary>
        RootBlock? SupersedeBlockLocked(RootBlock? replaced, bool releasesUnexposedBlock)
        {
            if (replaced is null)
            {
                return null;
            }

            if (releasesUnexposedBlock && !_views.Exists(view => view.OpenCompleted))
            {
                return replaced;
            }

            RetireBlockLocked(replaced);
            return null;
        }

        /// <summary>
        ///     Finishes a commit with only the lifecycle gate held, after the publishing attempt has left its
        ///     unpublished-block rollback: releases an unexposed replaced block, then drains the retired watch.
        /// </summary>
        static async Task CompletePublicationAsync(Publication publication)
        {
            try
            {
                publication.Unexposed?.Mapped.ReleaseUnborrowed();
            }
            finally
            {
                await publication.Handoff.DrainAsync().ConfigureAwait(false);
            }
        }
    }
}
