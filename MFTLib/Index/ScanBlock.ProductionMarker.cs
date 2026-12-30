namespace MFTLib.Index;

internal sealed partial class ScanBlock
{
    /// <summary>
    ///     Set while a scan produces a replacement for this root's block, from the moment it renamed the canonical
    ///     file aside until it publishes, or until it restores the file and discards what it produced. Read and
    ///     written under <see cref="ScanContext.StateLock" />, and set with <see cref="ScanContext.WriteGate" /> held,
    ///     so a watch growth, which holds the write gate from its marker check to its publication, never runs while a
    ///     scan owns the canonical slot. A growth that meets the marker parks on it instead.
    /// </summary>
    TaskCompletionSource? _productionMarker;

    /// <summary>What a scan set up before producing, which <see cref="AbandonProduction" /> undoes.</summary>
    /// <param name="Target">Where the scan writes.</param>
    /// <param name="Retired">The canonical file it renamed aside, or null when it renamed none.</param>
    /// <param name="TookOwnerLock">Whether this attempt took the canonical slot's owner lock, rather than finding it held.</param>
    internal readonly record struct ProductionStart(CanonicalCacheSlot.ScanBlockTarget Target,
        CanonicalCacheSlot.RetiredCanonicalFile? Retired, bool TookOwnerLock);

    /// <summary>
    ///     Takes the write gate briefly to find the block a scan supersedes (the root's published block, or
    ///     none), pick where it writes, rename the canonical file aside, and set the production marker in one
    ///     step, so no watch growth can be between its marker check and its publication while the canonical
    ///     file moves.
    /// </summary>
    /// <param name="ownsCanonicalSlot">Whether the scan writes the canonical slot.</param>
    /// <param name="tookOwnerLock">Whether this attempt took the slot's owner lock, which giving up then releases.</param>
    /// <param name="cancellationToken">Ends the wait for the write gate; nothing has moved yet then.</param>
    internal async Task<ProductionStart> BeginProductionAsync(bool ownsCanonicalSlot, bool tookOwnerLock,
        CancellationToken cancellationToken)
    {
        await Context.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RootBlock? superseded;
            lock (Context.StateLock)
            {
                superseded = CurrentLocked;
            }

            var target = _cacheSlot.ComputeScanTarget(ownsCanonicalSlot);
            var retired = _cacheSlot.RenameAsideForRescan(target, superseded);
            lock (Context.StateLock)
            {
                _productionMarker ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return new ProductionStart(target, retired, tookOwnerLock);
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
    internal BlockCapacities GrowthMinimum()
    {
        lock (Context.StateLock)
        {
            return CurrentLocked is null ? default : BlockLayout.GrowthMinimum(in CurrentLocked.Block.Header);
        }
    }

    /// <summary>
    ///     Ends a production that published nothing. Without a <paramref name="producedBlock" /> the scan left at
    ///     most a partial file, so its target is discarded. A produced block was never published, so it owns no
    ///     references: its mapping is closed directly, and only then is the renamed-aside file restored, over
    ///     the produced file. With nothing renamed aside, a complete canonical file stays in the slot. Then
    ///     releases the owner lock when this attempt took it and clears the production marker, so a parked growth
    ///     resumes only once the canonical file is back. Unlike setting the marker, clearing it does not take the
    ///     write gate: no growth runs while the marker is set, so the restore cannot race one, and a scan
    ///     cancelled at the publication gate must clean up without waiting for that gate.
    /// </summary>
    internal void AbandonProduction(ProductionStart start, BlockFile? producedBlock)
    {
        producedBlock?.Dispose();
        try
        {
            if (producedBlock is null)
            {
                _cacheSlot.DiscardUnproducedTarget(start.Target, start.Retired);
            }
            else
            {
                _cacheSlot.RestoreRetiredFile(start.Retired);
            }
        }
        finally
        {
            lock (Context.StateLock)
            {
                if (start.TookOwnerLock)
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
