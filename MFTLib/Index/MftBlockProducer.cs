namespace MFTLib.Index;

/// <summary>
///     Builds one root's block from the Master File Table. Declared here rather than in the
///     broker so <see cref="MFTLib.Index" /> states what it needs without referencing the
///     elevated broker that supplies it, which is the namespace boundary the library keeps.
///     A caller closes over its own broker launcher inside the delegate.
/// </summary>
delegate Task<MftBlockProduceResult> MftBlockProducer(
    MftBlockProduceRequest request, CancellationToken cancellationToken);

/// <summary>
///     What the index needs one root's block to be. The producer creates the file at
///     <see cref="BlockPath" /> exactly: cache mode, no-cache mode, and the private block an
///     in-use canonical slot falls back to are already resolved by the time this request is
///     built, and <see cref="DeleteOnClose" /> says which one it was.
/// </summary>
sealed record MftBlockProduceRequest
{
    /// <summary>The volume to scan: its MFT is read, and the block that results is filed under this letter in the index.</summary>
    public required VolumeKey Volume { get; init; }

    /// <summary>
    ///     The volume serial number to stamp into the block header; a later open rejects a
    ///     cached block whose serial differs from the volume's.
    /// </summary>
    public required ulong VolumeSerial { get; init; }

    /// <summary>Where the producer creates the block file, exactly: the cache slot, a private fallback beside it, or a temporary file, already chosen by the index.</summary>
    public required string BlockPath { get; init; }

    /// <summary>
    ///     True when the block is a temporary file that the operating system deletes when its
    ///     last handle closes, as for a no-cache open or a private block; the producer must
    ///     create the file with that option.
    /// </summary>
    public bool DeleteOnClose { get; init; }

    /// <summary>The store the producer creates the block in; the index passes its own.</summary>
    public BlockStore Store { get; init; } = FileBlockStore.Instance;

    /// <summary>
    ///     Regions the index needs larger than the volume plan, from the block a rescan replaces;
    ///     <see langword="default" /> asks for the plan. A custom producer that plans its own block must honor it.
    /// </summary>
    public BlockCapacities MinimumCapacities { get; init; }

    /// <summary>
    ///     Where the producer reports scan progress, taken from <see cref="FileIndexOptions.ScanProgress" />.
    ///     Null when the caller did not ask for progress.
    /// </summary>
    public IProgress<IndexScanProgress>? Progress { get; init; }

    /// <summary>
    ///     Where the producer logs cleanup actions on failure, taken from <see cref="FileIndexOptions.Diagnostics" />.
    ///     Null when the caller did not ask for diagnostics.
    /// </summary>
    public Action<string>? Diagnostics { get; init; }

    /// <summary>
    ///     The consumer cache tag for the block. A producer must copy this into
    ///     <see cref="BlockFileCreateOptions.CacheTag" /> before calling <see cref="BlockWriter.Complete" />;
    ///     returning a differently tagged block is a producer failure.
    /// </summary>
    public CacheTag CacheTag { get; init; }

    /// <summary>
    ///     The scan shape the index computed from the request's row-shaping options. A producer must copy
    ///     this into <see cref="BlockFileCreateOptions.ScanShape" />; returning a block with another shape is a
    ///     producer failure.
    /// </summary>
    public ulong ScanShape { get; init; }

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

/// <summary>
///     One finished block. <paramref name="SkippedRecordCount" /> counts records the producer could
///     not place, reported as <see cref="RootBlockStatus.SkippedRecordCount" />.
/// </summary>
sealed record MftBlockProduceResult(BlockFile Block, uint SkippedRecordCount)
{
    /// <summary>
    ///     Set only when the journal proved that catch-up after the scan lost the armed cursor: the
    ///     block is complete, but a watch started from its cursor would fail at once. A producer
    ///     never sets it for a catch-up failure the journal did not prove.
    /// </summary>
    public JournalCheckpointLoss? CatchUpLoss { get; init; }
}
