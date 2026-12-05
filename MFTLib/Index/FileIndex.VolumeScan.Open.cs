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
        public async Task SettleAsync(bool writes, CancellationToken cancellationToken)
        {
            // A platform without an MFT is a fact about the host, not about the root: an MftOnly open reports it
            // even though the root's host path (a drive letter off Windows) does not exist there.
            if (Resolved is { Producer: ProducerKind.Mft, MftUnavailable: MftUnavailableReason.PlatformWithoutMft })
            {
                RecordFailedRoot(RootFailureKind.MftUnavailable, DescribeUnavailable(MftUnavailableReason.PlatformWithoutMft));
                return;
            }

            if (!Resolved.IsDump && !Directory.Exists(Resolved.RootDirectory))
            {
                RecordOfflineRoot();
                return;
            }

            if (Resolved is { Producer: ProducerKind.Mft, MftUnavailable: { } ineligible })
            {
                RecordFailedRoot(RootFailureKind.MftUnavailable, DescribeUnavailable(ineligible));
                return;
            }

            await SettleResolvedRootAsync(writes, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        ///     One settle of the resolved root, which settles with a block, fails, or declines. <paramref name="writes" />
        ///     is false for a <see cref="CacheMode.ExistingOnly" /> run: it adopts or refuses and never scans, deletes a
        ///     rejected block, or takes a slot another index holds. The run's mode is frozen under
        ///     <c>LifecycleGate</c>, so it is a parameter here rather than state.
        /// </summary>
        async Task SettleResolvedRootAsync(bool writes, CancellationToken cancellationToken)
        {
            var slotOutcome = ResolveCanonicalOwnership(writes);
            if (slotOutcome == CanonicalSlotOutcome.DeclinedInUse)
            {
                DeclineWarmStart(RootFailureKind.InUse);
                RecordFailedRoot(RootFailureKind.InUse, new PendingRootResult
                {
                    ProducerFailureMessage = DescribeExistingOnlyRefusal(Root, RootFailureKind.InUse)
                });
                return;
            }

            var ownsCanonicalSlot = slotOutcome == CanonicalSlotOutcome.Owned;
            var warmStart = ownsCanonicalSlot
                ? TryOpenExistingBlock(writes)
                : new WarmStartResult(null, null);
            warmStart = RejectUnresumableCheckpoint(warmStart, writes);

            if (warmStart.Block is { } warmStartedBlock)
            {
                await AdoptWarmStartedBlockAsync(warmStartedBlock, warmStart, cancellationToken).ConfigureAwait(false);
                return;
            }

            var failureKind = warmStart.DiscardedBlock is BlockValidationResult.WrongCacheTag
                or BlockValidationResult.WrongScanShape ? RootFailureKind.CacheIdentityMismatch : RootFailureKind.CacheDeclined;
            DeclineWarmStart(failureKind);
            if (!writes)
            {
                RecordFailedRoot(failureKind, new PendingRootResult
                {
                    ProducerFailureMessage = DescribeExistingOnlyRefusal(Root, failureKind),
                    CheckpointLoss = warmStart.CheckpointLoss
                });
                return;
            }

            // A missing source is judged here and only here at open: the open has to produce, and a cached block
            // would already have been adopted above.
            if (Resolved.Producer == ProducerKind.Mft && Options.MftSource is null)
            {
                RecordFailedRoot(RootFailureKind.MftUnavailable,
                    DescribeUnavailable(MftUnavailableReason.NoMftSource) with
                    {
                        CheckpointLoss = warmStart.CheckpointLoss
                    });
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
        async Task AdoptWarmStartedBlockAsync(BlockFile block, WarmStartResult warmStart,
            CancellationToken cancellationToken)
        {
            Publication publication;
            try
            {
                publication = await PublishBlockAsync(block, new PendingRootResult
                {
                    Block = block,
                    Origin = BlockOrigin.WarmStartedFromCache,
                    CacheLocation = CacheLocation.OwnedCanonical,
                    CacheOnlyUnresumable = warmStart.CacheOnlyUnresumable,
                    CheckpointLoss = warmStart.CheckpointLoss
                }, clearsCheckpointLoss: false, recovery: null, releasesUnexposedBlock: false, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                block.Dispose();
                throw;
            }

            await CompletePublicationAsync(publication).ConfigureAwait(false);
        }

        void RecordOfflineRoot()
        {
            lock (StateLock)
            {
                BlocklessState = RootState.Offline;
                Block = null;
                _lastResult = null;
                _failure = null;
            }
        }

        /// <summary>
        ///     Records a root that opening declined before production, leaving it with no block. A decline that
        ///     carries a report replaces the root's report; with none, the root keeps the report it has, which
        ///     an earlier view's open may have proven.
        /// </summary>
        void RecordFailedRoot(RootFailureKind failureKind, PendingRootResult settled)
        {
            lock (StateLock)
            {
                BlocklessState = RootState.Failed;
                _lastResult = settled;
                _lastMftFailure = failureKind == RootFailureKind.MftUnavailable ? settled.MftUnavailable : null;
                _failure = new RootFailure(failureKind, settled.RequireFailureMessage(Root));
                if (settled.CheckpointLoss is { } report)
                {
                    _checkpointLoss = report;
                }

                ReleaseCanonicalOwnershipLocked();
            }
        }
    }
}
