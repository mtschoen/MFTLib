namespace MFTLib.Index;

internal sealed partial class VolumeScan
{
    // I11 Settles: one run at a time, selected under StateLock. Writes is frozen after
    // taking LifecycleGate, so joined cache-only readers never change an active production.
    SettleRun? _settle;

    sealed class SettleRun
    {
        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> WarmVerdict { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Writes { get; set; }
        internal bool RequestedWrites { get; set; }
        internal bool ModeSelected { get; set; }
        internal RootFailureKind Decline { get; set; } = RootFailureKind.CacheDeclined;
        internal string? DeclineDirectoryFailure { get; set; }
    }

    internal async Task<MftUnavailableReason?> SettleViewAsync(IndexView view, CancellationToken cancellationToken)
    {
        await AttachToCurrentBlockAsync(view, cancellationToken).ConfigureAwait(false);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, view.DisposalToken);
        while (true)
        {
            SettleRun run;
            SettleRun? started = null;
            lock (Context.StateLock)
            {
                if (Block.CurrentLocked is not null && _settle is null)
                {
                    DeclinePrivateFallbackLocked(view);
                    return null;
                }
                if (Block.CurrentLocked is null && _runningRescan is not null && view.Options.CacheMode == CacheMode.ExistingOnly)
                {
                    RecordViewDeclineLocked(view, RootFailureKind.CacheDeclined);
                    return null;
                }
                if (_settle is null)
                {
                    started = new SettleRun();
                    _settle = started;
                }
                run = _settle;
                if (!run.ModeSelected && view.Options.CacheMode != CacheMode.ExistingOnly)
                {
                    run.RequestedWrites = true;
                }
            }
            if (started is not null)
            {
                _ = RunSettleAsync(started);
            }

            if (view.Options.CacheMode == CacheMode.ExistingOnly)
            {
                var warm = await run.WarmVerdict.Task.WaitAsync(wait.Token).ConfigureAwait(false);
                if (!run.Writes)
                {
                    await run.Completion.Task.WaitAsync(wait.Token).ConfigureAwait(false);
                }
                else
                {
                    lock (Context.StateLock)
                    {
                        if (!warm)
                        {
                            RecordViewDeclineLocked(view, run.Decline, run.DeclineDirectoryFailure);
                        }
                        else
                        {
                            // A run that found a rescan's block already published counts it warm.
                            DeclinePrivateFallbackLocked(view);
                        }
                    }
                }
                return null;
            }

            await run.Completion.Task.WaitAsync(wait.Token).ConfigureAwait(false);
            lock (Context.StateLock)
            {
                if (view.Options.Producer == ProducerSelection.Automatic && Block.CurrentLocked is null &&
                    Block.ScanFailureLocked is { Failure.Kind: RootFailureKind.MftUnavailable } unavailable)
                {
                    return unavailable.MftUnavailable;
                }
                if (run.Writes || Block.CurrentLocked is not null || Block.BlocklessStateLocked == RootState.Offline)
                {
                    return null;
                }
            }
        }
    }

    async Task RunSettleAsync(SettleRun run)
    {
        try
        {
            await PreviousClosed.WaitAsync(Context.ClosingToken).ConfigureAwait(false);
            await Context.LifecycleGate.WaitAsync(Context.ClosingToken).ConfigureAwait(false);
            try
            {
                bool needsSettle;
                lock (Context.StateLock)
                {
                    run.Writes = run.RequestedWrites;
                    run.ModeSelected = true;
                    needsSettle = Block.CurrentLocked is null;
                }
                if (needsSettle)
                {
                    await SettleAsync(run.Writes, Context.ClosingToken).ConfigureAwait(false);
                }
            }
            finally
            {
                Context.LifecycleGate.Release();
            }
            lock (Context.StateLock)
            {
                run.WarmVerdict.TrySetResult(Block.CurrentLocked is not null);
                _settle = null;
                run.Completion.TrySetResult();
            }
        }
        catch (Exception exception)
        {
            lock (Context.StateLock)
            {
                _settle = null;
                run.WarmVerdict.TrySetException(exception);
                run.Completion.TrySetException(exception);
            }
        }
    }

    void DeclineWarmStart(RootFailureKind kind)
    {
        lock (Context.StateLock)
        {
            if (_settle is { } run)
            {
                run.Decline = kind;
                // Kept with the kind: a later rescan that secures the directory clears the slot's own record.
                run.DeclineDirectoryFailure = _cacheSlot.DirectoryFailure;
                run.WarmVerdict.TrySetResult(false);
            }
        }
    }

    /// <summary>
    ///     A cache-only view lends no private fallback block: it is not the cache, whether the view joined the
    ///     settle that produced it or opened afterwards. The view records the refusal that block was published
    ///     with. The caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    void DeclinePrivateFallbackLocked(IndexView view)
    {
        if (view.Options.CacheMode == CacheMode.ExistingOnly &&
            Block.FactsLocked is { PrivateFallbackRefusal: { } refusal })
        {
            RecordViewDeclineLocked(view, refusal.Kind, refusal.DirectoryFailure);
        }
    }

    static void RecordViewDeclineLocked(IndexView view, RootFailureKind kind, string? directoryFailure = null) =>
        view.OpenFailure = new RootFailure(kind, DescribeExistingOnlyRefusal(view.Root, kind, directoryFailure));

    /// <summary>
    ///     The refusal sentence of a <see cref="CacheMode.ExistingOnly" /> open that found no adoptable block:
    ///     the block is in use for <see cref="RootFailureKind.InUse" />, the directory's own reason for
    ///     <see cref="RootFailureKind.CacheDirectoryUnusable" />, otherwise the block is unusable.
    /// </summary>
    static string DescribeExistingOnlyRefusal(RootKey root, RootFailureKind kind, string? directoryFailure)
    {
        var reason = kind switch
        {
            RootFailureKind.InUse => "cache block is in use by another FileIndex",
            RootFailureKind.CacheDirectoryUnusable => directoryFailure,
            _ => "no usable cache (missing, corrupt, or incompatible)"
        };
        return $"Root {root}: {reason} and CacheMode.ExistingOnly forbids a scan.";
    }

    internal async Task AttachToCurrentBlockAsync(IndexView view, CancellationToken cancellationToken)
    {
        await Context.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RootBlock? current;
            lock (Context.StateLock)
            {
                current = Block.CurrentLocked;
            }
            var bound = current is null ? null : view.BindBlock(current.Mapped);
            lock (Context.StateLock)
            {
                Context.AddViewLocked(view);
                view.Block = bound;
            }
        }
        finally
        {
            Context.WriteGate.Release();
        }
    }

    /// <summary>
    ///     Settles the root while opening: warm-starts it from its cached block or runs the root's scan
    ///     operation, and either way commits the block through the one publish step under
    ///     <see cref="ScanContext.StateLock" />. A root that ends with no block is recorded as blockless instead.
    ///     A root missing at open settles Offline before selection, except that an MftOnly open on a platform without
    ///     an MFT fails first with that reason. An <see cref="ProducerSelection.Automatic" />
    ///     open whose cold scan finds the MFT unusable (no source, no broker, elevation declined) settles once
    ///     more as a walk: the swap releases the MFT cache slot first, because a directory root's walk is named
    ///     differently from the volume block, and it happens only here, before the index is returned.
    /// </summary>
    async Task SettleAsync(bool writes, CancellationToken cancellationToken)
    {
        // A platform without an MFT is a fact about the host, not about the root: an MftOnly open reports it
        // even though the root's host path (a drive letter off Windows) does not exist there.
        if (Context.Resolved is
            { Kind.ProducerKind: ProducerKind.Mft, MftUnavailable: MftUnavailableReason.PlatformWithoutMft })
        {
            SettleWithoutBlock(_production.DescribeUnavailable(MftUnavailableReason.PlatformWithoutMft));
            return;
        }

        if (!Context.Resolved.Kind.IsDump && !Context.Resolved.IsPresent)
        {
            SettleWithoutBlock(ScanOutcome.Offline);
            return;
        }

        if (Context.Resolved is { Kind.ProducerKind: ProducerKind.Mft, MftUnavailable: { } ineligible })
        {
            SettleWithoutBlock(_production.DescribeUnavailable(ineligible));
            return;
        }

        await SettleResolvedRootAsync(writes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Records the outcome of an open that reaches no cache slot, after creating or securing the cache
    ///     directory as every cached open does.
    /// </summary>
    void SettleWithoutBlock(ScanOutcome outcome)
    {
        _cacheSlot.PrepareUnusedDirectory();
        Block.RecordOutcome(outcome);
    }

    /// <summary>
    ///     One settle of the resolved root, which settles with a block, fails, or declines. <paramref name="writes" />
    ///     is false for a <see cref="CacheMode.ExistingOnly" /> run: it adopts or refuses and never scans, deletes a
    ///     rejected block, or takes a slot another index holds. The run's mode is frozen under
    ///     <c>LifecycleGate</c>, so it is a parameter here rather than state.
    /// </summary>
    async Task SettleResolvedRootAsync(bool writes, CancellationToken cancellationToken)
    {
        var slotOutcome = _cacheSlot.ResolveCanonicalOwnership(writes);
        if (slotOutcome == CanonicalCacheSlot.CanonicalSlotOutcome.Declined)
        {
            var refusal = _cacheSlot.OwnershipRefusal;
            DeclineWarmStart(refusal);
            Block.RecordOutcome(ScanOutcome.Failed(refusal,
                DescribeExistingOnlyRefusal(Context.Root, refusal, _cacheSlot.DirectoryFailure)));
            return;
        }

        var ownsCanonicalSlot = slotOutcome == CanonicalCacheSlot.CanonicalSlotOutcome.Owned;
        var warmStart = ownsCanonicalSlot
            ? _cacheSlot.TryOpenExistingBlock(writes)
            : new CanonicalCacheSlot.WarmStartResult(null, null);
        warmStart = _cacheSlot.RejectUnresumableCheckpoint(warmStart, writes);

        if (warmStart.Block is { } warmStartedBlock)
        {
            await AdoptWarmStartedBlockAsync(warmStartedBlock, warmStart, cancellationToken).ConfigureAwait(false);
            return;
        }

        // A writing settle without the slot read no block: a cache-only view that joined it is declined for
        // what kept the slot from it.
        var failureKind = !ownsCanonicalSlot && _cacheSlot.CanOwnCanonicalSlot
            ? _cacheSlot.OwnershipRefusal
            : warmStart.DiscardedBlock is BlockValidationResult.WrongCacheTag or BlockValidationResult.WrongScanShape
                ? RootFailureKind.CacheIdentityMismatch
                : RootFailureKind.CacheDeclined;
        DeclineWarmStart(failureKind);
        if (!writes)
        {
            Block.RecordOutcome(ScanOutcome.Failed(failureKind,
                    DescribeExistingOnlyRefusal(Context.Root, failureKind, directoryFailure: null))
                .WithCheckpointLoss(warmStart.CheckpointLoss));
            return;
        }

        // A missing source is judged here and only here at open: the open has to produce, and a cached block
        // would already have been adopted above.
        if (Context.Resolved.Kind.ProducerKind == ProducerKind.Mft && Context.Options.MftSource is null)
        {
            Block.RecordOutcome(_production.DescribeUnavailable(MftUnavailableReason.NoMftSource)
                .WithCheckpointLoss(warmStart.CheckpointLoss));
            return;
        }

        // On the thread pool: with free gates the settle starts inline on the opener's own call, and the MFT
        // producer is invoked directly, so without it a synchronous producer would block OpenAsync itself.
        _ = await Task.Run(() => RunScanOperationAsync(ForSettle(ownsCanonicalSlot, warmStart.CheckpointLoss),
            cancellationToken), CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    ///     Publishes a warm-started block through the one publish step. A warm adoption has no scan
    ///     target, so it states its own backing: the canonical slot this settle owns, its cache origin,
    ///     whether a cache-only open adopted it unresumable, and the report its checkpoint raised. A block
    ///     that does not publish is never shared, so its mapping is closed here.
    /// </summary>
    async Task AdoptWarmStartedBlockAsync(BlockFile block, CanonicalCacheSlot.WarmStartResult warmStart,
        CancellationToken cancellationToken)
    {
        Publication publication;
        try
        {
            var adopted = new ProducedBlock(block,
                new PublishedBlockFacts(BlockOrigin.WarmStartedFromCache, CacheLocation.OwnedCanonical,
                    SkippedRecordCount: 0),
                CatchUpLoss: null, warmStart.CacheOnlyUnresumable);
            publication = await PublishBlockAsync(adopted, warmStart.CheckpointLoss, clearsCheckpointLoss: false, recovery: null,
                releasesUnexposedBlock: false, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            block.Dispose();
            throw;
        }

        await CompletePublicationAsync(publication).ConfigureAwait(false);
    }
}
