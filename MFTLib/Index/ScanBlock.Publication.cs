namespace MFTLib.Index;

internal sealed partial class ScanBlock
{
    /// <summary>
    ///     Numbers an unpublished <paramref name="replacement" /> after the block it replaces, when there is one.
    ///     It can throw, so a commit calls it before it changes anything else. The caller holds
    ///     <see cref="ScanContext.WriteGate" /> and <see cref="ScanContext.StateLock" />.
    /// </summary>
    internal void AdvanceGenerationLocked(BlockFile replacement)
    {
        if (CurrentLocked is { } replaced)
        {
            new BlockWriter(replacement).AdvanceGenerationPast(replaced.Block.Generation);
        }
    }

    /// <summary>
    ///     The block's part of a commit, in this order: retires the replaced block, swaps every view's binding,
    ///     releases the growths parked on the production marker, publishes <paramref name="rootBlock" /> with its
    ///     facts and records its catch-up. The marker is cleared here, before the caller drains the retired watch,
    ///     whose pump can be parked on it. The caller holds <see cref="ScanContext.WriteGate" /> and
    ///     <see cref="ScanContext.StateLock" />, and has advanced the replacement's generation.
    /// </summary>
    /// <param name="rootBlock">The root block built over the produced block.</param>
    /// <param name="produced">The produced block with its published facts and what its catch-up proved.</param>
    /// <param name="bindings">Every attached view with its handle on the new block.</param>
    /// <param name="report">The checkpoint report the publication carries, or null.</param>
    /// <param name="clearsCheckpointLoss">Whether a publication without a report clears the root's report.</param>
    /// <param name="releasesUnexposedBlock">Whether a replaced block no view could have reached is handed back.</param>
    /// <returns>The replaced block when the caller is to release it at once; null when it was retired or there was none.</returns>
    internal RootBlock? CommitLocked(RootBlock rootBlock, ProducedBlock produced,
        (IndexView View, RootBlock Block)[] bindings, JournalCheckpointLoss? report, bool clearsCheckpointLoss,
        bool releasesUnexposedBlock)
    {
        var unexposed = SupersedeBlockLocked(CurrentLocked, releasesUnexposedBlock);
        PublishBindingsLocked(bindings);
        ClearProductionMarkerLocked();
        _published = new PublishedSnapshot(rootBlock, produced.Facts);
        _scanFailure = null;
        RecordCatchUpLocked(produced, report, clearsCheckpointLoss);
        return unexposed;
    }

    /// <summary>
    ///     Records a failed or offline attempt. Failure preserves a published snapshot and its watch,
    ///     and replaces the checkpoint report only when the attempt carries one.
    /// </summary>
    internal void RecordOutcome(ScanOutcome outcome)
    {
        lock (Context.StateLock)
        {
            _scanFailure = outcome.Failure;
            if (_scanFailure is null)
            {
                BlocklessStateLocked = RootState.Offline;
                return;
            }

            if (outcome.CheckpointLoss is { } report)
            {
                _checkpointLoss = report;
            }

            if (CurrentLocked is null)
            {
                BlocklessStateLocked = RootState.Failed;
                _cacheSlot.ReleaseCanonicalOwnership();
            }
        }
    }

    /// <summary>Records a published block's catch-up under <see cref="ScanContext.StateLock" />.</summary>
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
    ///     Records the loss a live watch proved over the published block: the root's report, and the proof, which
    ///     the block keeps until it is replaced. The caller holds <see cref="ScanContext.StateLock" /> and has
    ///     checked that the watch was armed on this block.
    /// </summary>
    internal void RecordLiveWatchLossLocked(JournalCheckpointLoss loss)
    {
        if (_published is { } published)
        {
            _checkpointLoss = loss;
            _published = published with { HasProvenLiveWatchLoss = true };
        }
    }

    /// <summary>
    ///     Retires <paramref name="replaced" />, or returns it for release when the publisher may release
    ///     an unexposed block and no view has returned from its open yet: until then no caller holds the
    ///     index, so nothing can have borrowed the block or kept a handle into it. A returned view, even one
    ///     whose open failed or declined, can hold a routed handle, so its presence retires the block. The
    ///     caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    RootBlock? SupersedeBlockLocked(RootBlock? replaced, bool releasesUnexposedBlock)
    {
        if (replaced is null)
        {
            return null;
        }

        if (releasesUnexposedBlock && !Context.AnyOpenCompletedLocked())
        {
            return replaced;
        }

        RetireBlockLocked(replaced);
        return null;
    }

    static void PublishBindingsLocked((IndexView View, RootBlock Block)[] bindings)
    {
        foreach (var (view, bound) in bindings)
        {
            view.Block = bound;
        }
    }
}
