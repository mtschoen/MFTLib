namespace MFTLib.Index;

/// <summary>
///     Produces one unpublished block from the MFT or a walk. It takes no gate and no lock: what it needs from the
///     published block, its caller reads first and passes in.
/// </summary>
internal sealed partial class BlockProduction(ScanContext context)
{
    ScanContext Context { get; } = context;

    ulong ExpectedScanShape => ScanShape.For(Context.Resolved, Context.Options);

    /// <summary>
    ///     Picks the producer for one root's scan and returns what it produced, keyed by nothing:
    ///     the finished block with its access-denied count and its lost catch-up, or no block and
    ///     the selected producer's failure. The walk reads the directory tree; operational
    ///     failures from either policy are returned so only that root fails. Cancellation propagates.
    ///     The caller builds the <see cref="RootBlock" /> when it publishes; <paramref name="cacheLocation" /> is
    ///     the backing its target gives the block.
    /// </summary>
    async Task<ScanOutcome> ProduceRootBlockCoreAsync(string blockPath,
        bool deleteOnClose, CacheLocation? cacheLocation, BlockCapacities minimumCapacities,
        CancellationToken cancellationToken)
    {
        try
        {
            if (Context.Resolved.Kind == RootKind.DirectoryWalk)
            {
                using var walkLease = await WalkLimit.EnterAsync(cancellationToken).ConfigureAwait(false);
                // ReSharper disable once AccessToDisposedClosure
                var scannedBlock = await Task
                    .Run(() => CreateAndPopulateBlock(blockPath, deleteOnClose, walkLease, minimumCapacities,
                            cancellationToken),
                        cancellationToken)
                    .ConfigureAwait(false);
                return ScanOutcome.Published(scannedBlock,
                    new PublishedBlockFacts(BlockOrigin.ProducedByScan, cacheLocation, SkippedRecordCount: 0));
            }

            // The producer is fixed at open, so a root the MFT cannot serve fails here, on every attempt, and
            // never walks. MftOnly over an ineligible volume is the only way Resolved carries a reason.
            if (Context.Resolved.MftUnavailable is { } ineligible)
            {
                return DescribeUnavailable(ineligible);
            }

            if (Context.Options.MftSource is not { } source)
            {
                return DescribeUnavailable(MftUnavailableReason.NoMftSource);
            }

            var producer = source.Producer;
            var produced = await RunMftProducerAsync(blockPath, deleteOnClose, producer, minimumCapacities,
                    cancellationToken)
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
            $"Root {Context.Root} failed without a failure message.", failure);

    /// <summary>The failed outcome of an attempt the MFT could not serve because of a volume fact or a missing source.</summary>
    internal ScanOutcome DescribeUnavailable(MftUnavailableReason reason) => ScanOutcome.Failed(
        RootFailureKind.MftUnavailable,
        reason switch
        {
            MftUnavailableReason.NoMftSource =>
                $"Volume {Context.Root}: no MFT source is available to scan this volume.",
            MftUnavailableReason.PlatformWithoutMft =>
                $"Root {Context.Root}: the MFT is read on Windows only (PlatformWithoutMft) and " +
                "FileIndexOptions.Producer is MftOnly.",
            _ => $"Root {Context.Root}: the MFT cannot serve this root ({reason}) and " +
                "FileIndexOptions.Producer is MftOnly."
        },
        reason);

    /// <summary>
    ///     Runs the MFT producer for one volume and checks its finished block before anything adopts
    ///     it. The returned header contains the durable pre-scan cursor, independently validated
    ///     by the producer. <see cref="VolumeScan.DescribeLocked" /> derives
    ///     <see cref="RootBlockStatus.IsCapacityExhausted" /> from the header's own
    ///     <see cref="BlockFlags.CapacityExhausted" /> flag, which the producer sets on the block directly.
    /// </summary>
    async Task<MftBlockProduceResult> RunMftProducerAsync(string blockPath,
        bool deleteOnClose, MftBlockProducer producer, BlockCapacities minimumCapacities,
        CancellationToken cancellationToken)
    {
        var request = new MftBlockProduceRequest
        {
            Volume = Context.Volume,
            VolumeSerial = Context.Resolved.VolumeSerial,
            BlockPath = blockPath,
            DeleteOnClose = deleteOnClose,
            Store = Context.Store,
            MinimumCapacities = minimumCapacities,
            Progress = Context,
            CacheTag = Context.Options.CacheTag,
            ScanShape = ExpectedScanShape,
            Diagnostics = Context.Diagnostics
        };

        var produceResult = await producer(request, cancellationToken).ConfigureAwait(false);
        MftBlockProduceRequest.ValidateProducedBlock(produceResult, request);
        return produceResult;
    }

    /// <summary>
    ///     Creates a fresh block at <paramref name="blockPath" /> and runs the walk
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
        WalkLimit.Lease walkLease, BlockCapacities minimumCapacities, CancellationToken cancellationToken)
    {
        var capacities = BlockLayout.PlanCapacities(
            WalkProducer.EstimateRowCount(Context.Resolved.RootDirectory, Context.DirectorySource),
            minimumCapacities) with
        {
            // A walk writes one row per path, so it has no link rows.
            LinkCapacity = 0
        };

        cancellationToken.ThrowIfCancellationRequested();
        using var growth = new WalkBlockGrowth(this, blockPath, deleteOnClose, capacities);
        var producer = new WalkProducer(new WalkProducerOptions
        {
            RootDirectory = Context.Resolved.RootDirectory,
            Root = Context.BlockRoot,
            DirectoryWalk = Context.Options.DirectoryWalk,
            DirectorySource = Context.DirectorySource
        })
        {
            GrowWriter = growth.Grow
        };

        producer.Produce(new BlockWriter(growth.Block), Context, walkLease, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        ((IProgress<IndexScanProgress>)Context).Report(new IndexScanProgress(Context.Root, IndexScanPhase.Indexing, 0));
        new BlockWriter(growth.Block).Complete(Context.Options.TimeProvider.GetUtcNow().UtcDateTime, null,
            cancellationToken: cancellationToken);
        return growth.Release();
    }

    BlockFile CreateWalkBlock(string blockPath, bool deleteOnClose, BlockCapacities capacities) =>
        BlockFile.Create(new BlockFileCreateOptions
        {
            Path = blockPath,
            Root = Context.BlockRoot,
            VolumeSerial = Context.Resolved.VolumeSerial,
            ProducerKind = ProducerKind.Walk,
            Store = Context.Store,
            SlotCapacity = capacities.SlotCapacity,
            NameEntryCapacity = capacities.NameEntryCapacity,
            NamePoolCapacity = capacities.NamePoolCapacity,
            DeltaCapacity = capacities.DeltaCapacity,
            LinkCapacity = capacities.LinkCapacity,
            DeleteOnClose = deleteOnClose,
            Diagnostics = Context.Diagnostics,
            CacheTag = Context.Options.CacheTag,
            ScanShape = ExpectedScanShape
        });
}
