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
                kind: Resolved.Kind);
        }

        /// <summary>
        ///     Records a failed or offline attempt. Failure preserves a published snapshot and its watch,
        ///     and replaces the checkpoint report only when the attempt carries one.
        /// </summary>
        void RecordOutcome(ScanOutcome outcome)
        {
            lock (StateLock)
            {
                _scanFailure = outcome.Failure;
                if (_scanFailure is null)
                {
                    BlocklessState = RootState.Offline;
                    return;
                }

                if (outcome.CheckpointLoss is { } report)
                {
                    _checkpointLoss = report;
                }

                if (Block is null)
                {
                    BlocklessState = RootState.Failed;
                    _cacheSlot.ReleaseCanonicalOwnership();
                }
            }
        }

        /// <summary>Records a published block's catch-up under <see cref="StateLock" />.</summary>
        void RecordCatchUpLocked(ProducedBlock produced, JournalCheckpointLoss? report, bool clearsCheckpointLoss)
        {
            _cacheOnlyUnresumable = produced.CacheOnlyUnresumable;
            if (produced.CatchUpLoss is { } catchUpLoss)
            {
                _consecutiveLostCatchUps++;
                _checkpointLoss = catchUpLoss;
                return;
            }

            _consecutiveLostCatchUps = 0;
            if (report is not null)
            {
                _checkpointLoss = report;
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
        /// <param name="Handoff">The retired watch to drain.</param>
        /// <param name="Unexposed">
        ///     The replaced block when an open's own retry superseded it before any view returned, so no
        ///     handle can reach it; released at once rather than retired.
        /// </param>
        readonly record struct Publication(WatchHandoff Handoff, RootBlock? Unexposed);

        /// <summary>
        ///     The one publish step, for a warm adoption, a cold open, a rescan and a recovery: under the
        ///     root's write gate, then <see cref="StateLock" />, builds the <see cref="RootBlock" /> over
        ///     the produced block, commits it with its facts, and publishes the snapshot. A batch on the root
        ///     therefore lands on the old block before this or is dropped after it. The closing check runs at the
        ///     commit point under the lock, so an index whose last view detached while this waited never publishes.
        ///     Retirement and publication share the
        ///     state-lock section. A manual rescan clears any recovery queued during production in that same
        ///     section; an automatic <paramref name="recovery" /> keeps its own ticket and state. The same
        ///     section clears the production marker, so a growth parked on it finds its watch retired. The
        ///     replaced block is retired, except that an open's retry (<paramref name="releasesUnexposedBlock" />)
        ///     hands back a replaced block no returned view could have reached, for release after the commit.
        /// </summary>
        async Task<Publication> PublishBlockAsync(ProducedBlock produced, JournalCheckpointLoss? checkpointLoss,
            bool clearsCheckpointLoss, RecoveryTicket? recovery, bool releasesUnexposedBlock,
            CancellationToken cancellationToken)
        {
            await WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                Hooks.PublishInsideWriteGate?.Invoke();
                var block = produced.Block;
                var rootBlock = BuildRootBlock(block);
                var bindings = BindViews(rootBlock.Mapped);
                // Read under the lifecycle gate, which every ownership attempt holds, so it is this block's own.
                var facts = produced.Facts.CacheLocation == CacheLocation.PrivateFallback
                    ? produced.Facts with { PrivateFallbackRefusal = _cacheSlot.DescribeRefusal() }
                    : produced.Facts;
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
                    PublishBindingsLocked(bindings);
                    ClearProductionMarkerLocked();
                    if (recovery is not null)
                    {
                        recovery.FailedBlock = rootBlock;
                    }

                    _published = new PublishedSnapshot(rootBlock, facts);
                    _scanFailure = null;
                    RecordCatchUpLocked(produced, checkpointLoss, clearsCheckpointLoss);
                    NoteWatchChangeLocked();
                    return new Publication(handoff, unexposed);
                }
            }
            finally
            {
                WriteGate.Release();
                RaiseWatchChanges();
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
