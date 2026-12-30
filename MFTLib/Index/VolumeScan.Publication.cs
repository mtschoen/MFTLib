namespace MFTLib.Index;

internal sealed partial class VolumeScan
{
    /// <summary>
    ///     The block's ownership passes to a new lineage (<see cref="MappedBlock" />), which releases
    ///     each of its mappings through their release states (see its own summary), not through
    ///     <see cref="IDisposable" />.
    /// </summary>
    RootBlock BuildRootBlock(BlockFile block)
    {
        block.Diagnostics = Context.Diagnostics;
        return new RootBlock(Context.BlockRoot, block, rootDirectoryPath: Context.Resolved.RenderRootDirectory,
            kind: Context.Resolved.Kind);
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
    ///     root's write gate, then <see cref="ScanContext.StateLock" />, builds the <see cref="RootBlock" /> over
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
        await Context.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Context.Hooks.PublishInsideWriteGate?.Invoke();
            var block = produced.Block;
            var rootBlock = BuildRootBlock(block);
            var bindings = BindViews(rootBlock.Mapped);
            // Read under the lifecycle gate, which every ownership attempt holds, so it is this block's own.
            var described = produced.Facts.CacheLocation == CacheLocation.PrivateFallback
                ? produced with { Facts = produced.Facts with { PrivateFallbackRefusal = _cacheSlot.DescribeRefusal() } }
                : produced;
            lock (Context.StateLock)
            {
                Context.ThrowIfClosing(cancellationToken);
                // Abandonment is decided under this lock from the callers' own state, before any
                // cancellation callback lands, so a caller cancelled or disposed now never publishes.
                if (recovery is null && _runningRescan is { } running && running.IsAbandonedByEveryCallerLocked())
                {
                    throw new OperationCanceledException("Every caller of the rescan cancelled.");
                }

                Block.AdvanceGenerationLocked(block);
                var handoff = Watch.CommitReplacementLocked(recovery);
                var unexposed = Block.CommitLocked(rootBlock, described, bindings, checkpointLoss,
                    clearsCheckpointLoss, releasesUnexposedBlock);
                ScanWatch.RetargetRecoveryLocked(recovery, rootBlock);
                Watch.NoteChangeLocked();
                return new Publication(handoff, unexposed);
            }
        }
        finally
        {
            Context.WriteGate.Release();
            Watch.RaiseChanges();
        }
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

    // I4 Publication: bindings are built under WriteGate, outside StateLock; the scan
    // and all view handles are then swapped together under StateLock.
    (IndexView View, RootBlock Block)[] BindViews(MappedBlock mapped)
    {
        var views = Context.ViewsSnapshot();
        var bindings = new List<(IndexView, RootBlock)>(views.Length);
        foreach (var view in views)
        {
            Context.ClosingToken.ThrowIfCancellationRequested();
            bindings.Add((view, view.BindBlock(mapped)));
        }
        return [.. bindings];
    }
}
