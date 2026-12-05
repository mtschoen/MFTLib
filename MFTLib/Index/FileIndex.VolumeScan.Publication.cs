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
        ///     Writes every field of a published result on the root's runtime and counts its catch-up:
        ///     one more for a lost catch-up, which also marks the block unresumable and makes the
        ///     loss the root's report as the newer fact, and zero for one that held. A held catch-up
        ///     keeps the root's report unless <paramref name="clearsCheckpointLoss" /> says the
        ///     publishing operation replaces what it explained. The caller holds
        ///     <see cref="StateLock" />.
        /// </summary>
        void RecordPendingResultLocked(PendingRootResult published, bool clearsCheckpointLoss)
        {
            _lastResult = published;
            _failure = null;
            _lastMftFailure = null;
            if (published.CatchUpLoss is { } catchUpLoss)
            {
                _consecutiveLostCatchUps++;
                _checkpointLoss = catchUpLoss;
                _unresumableCheckpoint = UnresumableCheckpointReason.LostCatchUp;
                return;
            }

            _consecutiveLostCatchUps = 0;
            _recoveryStopped = false;
            _unresumableCheckpoint = published.CacheOnlyUnresumable
                ? UnresumableCheckpointReason.CacheOnlyAdoption
                : null;
            if (published.CheckpointLoss is { } checkpointLoss)
            {
                _checkpointLoss = checkpointLoss;
            }
            else if (clearsCheckpointLoss)
            {
                _checkpointLoss = null;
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
        ///     <paramref name="block" />, commits it with every field of <paramref name="published" />, and
        ///     publishes the snapshot. A batch on the root therefore lands on the old block before this or is
        ///     dropped after it. The closing check runs at the commit point under the lock, so an index whose
        ///     last view detached while this waited never publishes. Retirement and publication share the
        ///     state-lock section. A manual rescan clears any recovery queued during production in that same
        ///     section; an automatic <paramref name="recovery" /> keeps its own ticket and state. The same
        ///     section clears the production marker, so a growth parked on it finds its watch retired. The
        ///     replaced block is retired, except that an open's retry (<paramref name="releasesUnexposedBlock" />)
        ///     hands back a replaced block no returned view could have reached, for release after the commit.
        /// </summary>
        async Task<Publication> PublishBlockAsync(BlockFile block, PendingRootResult published,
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

                    RecordPendingResultLocked(published, clearsCheckpointLoss);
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
