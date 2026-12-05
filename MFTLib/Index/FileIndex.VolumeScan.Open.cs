namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class VolumeScan
    {
        /// <summary>
        ///     Settles the root while opening: warm-starts it from its cached block or scans it into a
        ///     <see cref="PendingRootResult" /> that nothing shared has seen yet, then adopts that result
        ///     under <see cref="StateLock" />. A root that ends with no block is recorded as blockless instead.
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
            var opened = new PendingRootResult
            {
                CheckpointLoss = warmStart.CheckpointLoss,
                CacheLocation = DescribeCacheLocation(ownsCanonicalSlot)
            };

            if (warmStart.Block is { } warmStartedBlock)
            {
                try
                {
                    _ = await AdoptOpenedRootAsync(warmStartedBlock, opened with
                    {
                        Block = warmStartedBlock,
                        Origin = BlockOrigin.WarmStartedFromCache,
                        CacheOnlyUnresumable = warmStart.CacheOnlyUnresumable
                    }).ConfigureAwait(false);
                }
                catch
                {
                    warmStartedBlock.Dispose();
                    throw;
                }
                return;
            }

            var failureKind = warmStart.DiscardedBlock is BlockValidationResult.WrongCacheTag
                or BlockValidationResult.WrongScanShape ? RootFailureKind.CacheIdentityMismatch : RootFailureKind.CacheDeclined;
            DeclineWarmStart(failureKind);
            if (!writes)
            {
                RecordFailedRoot(failureKind, opened with
                {
                    ProducerFailureMessage = DescribeExistingOnlyRefusal(Root, failureKind)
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
                        CheckpointLoss = opened.CheckpointLoss,
                        CacheLocation = opened.CacheLocation
                    });
                return;
            }

            await Task.Run(() => ScanOpenedRootAsync(ownsCanonicalSlot, opened, cancellationToken),
                CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        ///     Adopts an opened root's settled result: builds its <see cref="RootBlock" /> over
        ///     <paramref name="block" /> and records the result on the runtime in one step under
        ///     <see cref="StateLock" />, which also clears the production marker of the scan that produced it.
        ///     Returns the adopted block and the count of lost catch-ups in a row.
        /// </summary>
        async Task<(RootBlock Adopted, int ConsecutiveLostCatchUps)> AdoptOpenedRootAsync(
            BlockFile block, PendingRootResult settled, RootBlock? replacing = null)
        {
            await WriteGate.WaitAsync(ClosingToken).ConfigureAwait(false);
            try
            {
                if (replacing is not null)
                {
                    new BlockWriter(block).AdvanceGenerationPast(replacing.Block.Generation);
                }

                var adopted = BuildRootBlock(block);
                var bindings = BindViews(adopted.Mapped);
                lock (StateLock)
                {
                    PublishBindingsLocked(adopted, bindings);
                    ClearProductionMarkerLocked();
                    RecordPendingResultLocked(settled, clearsCheckpointLoss: false);
                    return (adopted, _consecutiveLostCatchUps);
                }
            }
            finally
            {
                WriteGate.Release();
            }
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
        ///     Records a root that opening left with no block.
        /// </summary>
        void RecordFailedRoot(RootFailureKind failureKind, PendingRootResult settled)
        {
            lock (StateLock)
            {
                BlocklessState = RootState.Failed;
                _lastResult = settled;
                _lastMftFailure = failureKind == RootFailureKind.MftUnavailable ? settled.MftUnavailable : null;
                _failure = new RootFailure(failureKind, settled.RequireFailureMessage(Root));
                _checkpointLoss = settled.CheckpointLoss;
                ReleaseCanonicalOwnershipLocked();
            }
        }

        void RecordOpenProducerFailure(PendingRootResult failed, bool lostBlockInPlace)
        {
            if (lostBlockInPlace)
            {
                lock (StateLock)
                {
                    RecordRescanProducerFailure(failed);
                }

                return;
            }

            RecordFailedRoot(failed.ScanFailureKind, failed);
        }
    }
}
