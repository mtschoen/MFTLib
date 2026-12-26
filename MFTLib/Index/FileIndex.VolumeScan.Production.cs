namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class VolumeScan
    {
        /// <summary>
        ///     Picks the producer for one root's scan and returns what it produced, keyed by nothing:
        ///     the finished block with its access-denied count and its lost catch-up, or no block and
        ///     the selected producer's failure. Enumeration walks the directory tree; operational
        ///     failures from either policy are returned so only that root fails. Cancellation propagates.
        ///     The caller builds the <see cref="RootBlock" /> when it publishes; <paramref name="cacheLocation" /> is
        ///     the backing its target gives the block.
        /// </summary>
        async Task<ScanOutcome> ProduceRootBlockCoreAsync(string blockPath,
            bool deleteOnClose, CacheLocation? cacheLocation, CancellationToken cancellationToken)
        {
            try
            {
                if (Resolved.Kind == RootKind.DirectoryWalk)
                {
                    using var walkLease = await EnumerationWalkLimit.EnterAsync(cancellationToken).ConfigureAwait(false);
                    // ReSharper disable once AccessToDisposedClosure
                    var scannedBlock = await Task
                        .Run(() => CreateAndPopulateBlock(blockPath, deleteOnClose, walkLease, cancellationToken),
                            cancellationToken)
                        .ConfigureAwait(false);
                    return ScanOutcome.Published(scannedBlock,
                        new PublishedBlockFacts(BlockOrigin.ProducedByScan, cacheLocation, SkippedRecordCount: 0));
                }

                // The producer is fixed at open, so a root the MFT cannot serve fails here, on every attempt, and
                // never walks. MftOnly over an ineligible volume or path is the only way Resolved carries a reason.
                if (DescribeIneligible() is { } ineligible)
                {
                    return ineligible;
                }

                if (Options.MftSource is not { } source)
                {
                    return DescribeUnavailable(MftUnavailableReason.NoMftSource);
                }

                var producer = source.Producer;
                var produced = await RunMftProducerAsync(blockPath, deleteOnClose, producer, cancellationToken)
                    .ConfigureAwait(false);
                return ScanOutcome.Published(produced.Block,
                    new PublishedBlockFacts(BlockOrigin.ProducedByScan, cacheLocation, produced.SkippedRecordCount),
                    produced.CatchUpLoss);
            }
            catch (MftUnavailableException exception)
            {
                return ScanOutcome.Failed(RootFailureKind.MftUnavailable, RequireFailureMessage(exception),
                    exception.Reason, exception);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return ScanOutcome.Failed(RootFailureKind.ProducerFailed, RequireFailureMessage(exception),
                    cause: exception);
            }
        }

        /// <summary>
        ///     A producer failure's message, which a failed outcome requires. An exception type can override
        ///     <see cref="Exception.Message" /> to return null; that attempt then fails without recording anything,
        ///     rather than publishing a failure with no reason.
        /// </summary>
        /// <exception cref="InvalidOperationException">The failure carries no message.</exception>
        string RequireFailureMessage(Exception failure) =>
            (string?)failure.Message ?? throw new InvalidOperationException(
                $"Root {Root} failed without a failure message.", failure);

        /// <summary>
        ///     The failed outcome of a root the open found the MFT cannot serve, for its volume or for its own path; null
        ///     when the MFT can.
        /// </summary>
        ScanOutcome? DescribeIneligible() =>
            Resolved.MftUnavailable is { } reason ? DescribeUnavailable(reason)
            : Resolved.MftRefusal is { } refusal ? ScanOutcome.Failed(RootFailureKind.MftUnavailable,
                $"Root {Root}: the MFT cannot serve this root ({refusal}) and FileIndexOptions.Producer is MftOnly.")
            : null;

        /// <summary>The failed outcome of an attempt the MFT could not serve because of a volume fact or a missing source.</summary>
        ScanOutcome DescribeUnavailable(MftUnavailableReason reason) => ScanOutcome.Failed(
            RootFailureKind.MftUnavailable,
            reason switch
            {
                MftUnavailableReason.NoMftSource => $"Volume {Root}: no MFT source is available to scan this volume.",
                MftUnavailableReason.PlatformWithoutMft =>
                    $"Root {Root}: the MFT is read on Windows only (PlatformWithoutMft) and FileIndexOptions.Producer is MftOnly.",
                _ => $"Root {Root}: the MFT cannot serve this root ({reason}) and FileIndexOptions.Producer is MftOnly."
            },
            reason);

        /// <summary>
        ///     Runs the MFT producer for one volume and checks its finished block before anything adopts
        ///     it. The returned header contains the durable pre-scan cursor, independently validated
        ///     by the producer. <see cref="DescribeLocked" /> derives
        ///     <see cref="RootBlockStatus.IsCapacityExhausted" /> from the header's own
        ///     <see cref="BlockFlags.CapacityExhausted" /> flag, which the producer sets on the block directly.
        /// </summary>
        async Task<MftBlockProduceResult> RunMftProducerAsync(string blockPath,
            bool deleteOnClose, MftBlockProducer producer, CancellationToken cancellationToken)
        {
            var request = new MftBlockProduceRequest
            {
                Volume = Volume,
                VolumeSerial = Resolved.VolumeSerial,
                BlockPath = blockPath,
                DeleteOnClose = deleteOnClose,
                Store = Store,
                MinimumCapacities = GrowthMinimumLocked(),
                Progress = this,
                CacheTag = Options.CacheTag,
                ScanShape = _cacheSlot.ExpectedScanShape,
                Diagnostics = Diagnostics
            };

            var produceResult = await producer(request, cancellationToken).ConfigureAwait(false);
            ValidateProducedBlock(produceResult, request);
            return produceResult;
        }

        /// <summary>Derives the replacement's regional minima from the adopted block under the state lock.</summary>
        BlockCapacities GrowthMinimumLocked()
        {
            lock (StateLock)
            {
                return Block is null ? default : BlockLayout.GrowthMinimum(in Block.Block.Header);
            }
        }

        /// <summary>
        ///     Creates a fresh block at <paramref name="blockPath" /> and runs the enumeration
        ///     producer to completion. If the producer throws for any reason, including
        ///     cancellation, the partially written block is disposed (deleting its file when
        ///     <paramref name="deleteOnClose" /> is set) before the exception propagates, so a failed
        ///     or cancelled scan never leaves an unreachable mapping, and a no-cache attempt never
        ///     leaves an orphaned temp file, behind. The returned <see cref="BlockFile" /> is the
        ///     caller's to own from here.
        ///     A block that runs out of rows, name entries or name pool is grown while the walk continues:
        ///     only its exhausted regions double, and no directory is read twice.
        /// </summary>
        BlockFile CreateAndPopulateBlock(string blockPath, bool deleteOnClose,
            EnumerationWalkLimit.Lease walkLease, CancellationToken cancellationToken)
        {
            var capacities = BlockLayout.PlanCapacities(
                EnumerationProducer.EstimateRowCount(Resolved.RootDirectory, DirectorySource), GrowthMinimumLocked());

            cancellationToken.ThrowIfCancellationRequested();
            using var growth = new EnumerationBlockGrowth(this, blockPath, deleteOnClose, capacities);
            var producer = new EnumerationProducer(new EnumerationProducerOptions
            {
                RootDirectory = Resolved.RootDirectory,
                Root = BlockRoot,
                DirectoryWalk = Options.DirectoryWalk,
                DirectorySource = DirectorySource
            })
            {
                GrowWriter = growth.Grow
            };

            producer.Produce(new BlockWriter(growth.Block), this, walkLease, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            ((IProgress<IndexScanProgress>)this).Report(new IndexScanProgress(Root, IndexScanPhase.Indexing, 0));
            new BlockWriter(growth.Block).Complete(Options.TimeProvider.GetUtcNow().UtcDateTime, null, cancellationToken: cancellationToken);
            return growth.Release();
        }

        BlockFile CreateEnumerationBlock(string blockPath, bool deleteOnClose, BlockCapacities capacities) =>
            BlockFile.Create(new BlockFileCreateOptions
            {
                Path = blockPath,
                Root = BlockRoot,
                VolumeSerial = Resolved.VolumeSerial,
                ProducerKind = ProducerKind.Enumeration,
                Store = Store,
                SlotCapacity = capacities.SlotCapacity,
                NameEntryCapacity = capacities.NameEntryCapacity,
                NamePoolCapacity = capacities.NamePoolCapacity,
                DeltaCapacity = capacities.DeltaCapacity,
                DeleteOnClose = deleteOnClose,
                Diagnostics = Diagnostics,
                CacheTag = Options.CacheTag,
                ScanShape = _cacheSlot.ExpectedScanShape
            });

        /// <summary>
        ///     The one place the generic block checks run for every producer; a failing block is disposed and its file
        ///     deleted before the exception propagates.
        /// </summary>
        internal static void ValidateProducedBlock(MftBlockProduceResult result, MftBlockProduceRequest request)
        {
            try
            {
                var header = result.Block.Header;
                if (header.RowCount == 0)
                {
                    throw new InvalidOperationException("Block RowCount must be greater than zero.");
                }

                var validation = BlockHeader.Validate(in header, request.VolumeSerial, result.Block.Length);
                if (validation is not null)
                {
                    throw new InvalidOperationException($"Block validation failed: {validation}.");
                }

                if (header.ProducerKind != ProducerKind.Mft)
                {
                    throw new InvalidOperationException("Block ProducerKind must be Mft.");
                }

                if (header.CacheTag != request.CacheTag)
                {
                    throw new InvalidOperationException(
                        $"The MFT producer's block carries cache tag {header.CacheTag}, but the request requires {request.CacheTag}.");
                }

                if (header.ScanShape != request.ScanShape)
                {
                    throw new InvalidOperationException(FormattableString.Invariant(
                        $"The MFT producer's block carries scan shape {header.ScanShape:X16}, but the request requires {request.ScanShape:X16}."));
                }
            }
            catch (Exception exception)
            {
                result.Block.Dispose();
                request.Store.TryDeleteFailedCreate(request.BlockPath, request.Diagnostics,
                    $"the MFT producer's returned block failed validation: {exception.Message}");
                throw;
            }
        }
    }
}
