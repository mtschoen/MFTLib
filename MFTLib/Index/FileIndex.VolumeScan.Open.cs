namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class VolumeScan
    {
        /// <summary>
        ///     Settles the root while opening: warm-starts it from its cached block or runs the root's scan
        ///     operation, and either way commits the block through the one publish step under
        ///     <see cref="StateLock" />. A root that ends with no block is recorded as blockless instead.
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
            if (Resolved is { Kind.ProducerKind: ProducerKind.Mft, MftUnavailable: MftUnavailableReason.PlatformWithoutMft })
            {
                SettleWithoutBlock(DescribeUnavailable(MftUnavailableReason.PlatformWithoutMft));
                return;
            }

            if (!Resolved.Kind.IsDump && !Resolved.IsPresent)
            {
                SettleWithoutBlock(ScanOutcome.Offline);
                return;
            }

            if (Resolved is { Kind.ProducerKind: ProducerKind.Mft, MftUnavailable: { } ineligible })
            {
                SettleWithoutBlock(DescribeUnavailable(ineligible));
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
            RecordOutcome(outcome);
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
                RecordOutcome(ScanOutcome.Failed(refusal,
                    DescribeExistingOnlyRefusal(Root, refusal, _cacheSlot.DirectoryFailure)));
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
                RecordOutcome(ScanOutcome.Failed(failureKind, DescribeExistingOnlyRefusal(Root, failureKind, directoryFailure: null))
                    .WithCheckpointLoss(warmStart.CheckpointLoss));
                return;
            }

            // A missing source is judged here and only here at open: the open has to produce, and a cached block
            // would already have been adopted above.
            if (Resolved.Kind.ProducerKind == ProducerKind.Mft && Options.MftSource is null)
            {
                RecordOutcome(DescribeUnavailable(MftUnavailableReason.NoMftSource)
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
}
