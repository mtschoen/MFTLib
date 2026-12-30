namespace MFTLib.Index;

internal sealed partial class VolumeScan
{
    /// <summary>
    ///     Set while a scan produces a replacement for this root's block, from the moment it renamed the canonical
    ///     file aside until it publishes, or until it restores the file and discards what it produced. Read and
    ///     written under <see cref="ScanContext.StateLock" />, and set with <see cref="ScanContext.WriteGate" /> held,
    ///     so a watch growth, which holds the write gate from its marker check to its publication, never runs while a
    ///     scan owns the canonical slot. A growth that meets the marker parks on it instead.
    /// </summary>
    TaskCompletionSource? _productionMarker;

    /// <summary>What a scan set up before producing: where it writes, and what it renamed aside.</summary>
    readonly record struct ProductionStart(CanonicalCacheSlot.ScanBlockTarget Target,
        CanonicalCacheSlot.RetiredCanonicalFile? Retired);

    /// <summary>
    ///     Takes the write gate briefly to find the block a scan supersedes (the root's published block, or
    ///     none), pick where it writes, rename the canonical file aside, and set the production marker in one
    ///     step, so no watch growth can be between its marker check and its publication while the canonical
    ///     file moves.
    /// </summary>
    /// <param name="ownsCanonicalSlot">Whether the scan writes the canonical slot.</param>
    /// <param name="cancellationToken">Ends the wait for the write gate; nothing has moved yet then.</param>
    async Task<ProductionStart> BeginProductionAsync(bool ownsCanonicalSlot, CancellationToken cancellationToken)
    {
        await Context.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RootBlock? superseded;
            lock (Context.StateLock)
            {
                superseded = Block;
            }

            var target = _cacheSlot.ComputeScanTarget(ownsCanonicalSlot);
            var retired = _cacheSlot.RenameAsideForRescan(target, superseded);
            lock (Context.StateLock)
            {
                _productionMarker ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return new ProductionStart(target, retired);
        }
        finally
        {
            Context.WriteGate.Release();
        }
    }

    /// <summary>
    ///     Derives the replacement's regional minima from the adopted block under the state lock. Read before
    ///     producing: the production marker already parks growth, and a walk block never takes journal writes.
    /// </summary>
    BlockCapacities GrowthMinimum()
    {
        lock (Context.StateLock)
        {
            return Block is null ? default : BlockLayout.GrowthMinimum(in Block.Block.Header);
        }
    }

    /// <summary>
    ///     Ends a production that published nothing: restores or discards what the scan left
    ///     (<paramref name="cleanUp" />) and then releases canonical ownership when
    ///     <paramref name="releaseCanonicalOwnership" /> is true and clears the production marker, so a parked
    ///     growth resumes only once the canonical file is back. Unlike setting the marker, clearing it does not
    ///     take the write gate: no growth runs while the marker is set, so the restore cannot race one, and a
    ///     scan cancelled at the publication gate must clean up without waiting for that gate.
    /// </summary>
    void EndUnpublishedProduction(Action cleanUp, bool releaseCanonicalOwnership)
    {
        try
        {
            cleanUp();
        }
        finally
        {
            lock (Context.StateLock)
            {
                if (releaseCanonicalOwnership)
                {
                    _cacheSlot.ReleaseCanonicalOwnership();
                }

                ClearProductionMarkerLocked();
            }
        }
    }

    /// <summary>
    ///     Releases every growth parked on the production marker. The caller holds
    ///     <see cref="ScanContext.StateLock" />; continuations run asynchronously, so none runs under the lock.
    /// </summary>
    void ClearProductionMarkerLocked()
    {
        _productionMarker?.TrySetResult();
        _productionMarker = null;
    }

    /// <summary>The marker a growth parks on; false when no scan is producing.</summary>
    bool TryGetProductionMarker(out Task marker)
    {
        lock (Context.StateLock)
        {
            marker = _productionMarker?.Task ?? Task.CompletedTask;
            return _productionMarker is not null;
        }
    }
}
