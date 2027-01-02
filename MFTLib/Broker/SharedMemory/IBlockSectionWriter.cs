namespace MFTLib;

/// <summary>Writes a scan's base rows into a client-created block section and streams its link plan.</summary>
interface IBlockSectionWriter
{
    /// <summary>Writes the source's base rows as it parses, stamps the armed cursor, and sends capacity then link batches. The client completes the block.</summary>
    BlockWriteResult Write(
        BlockSectionTarget target,
        UsnJournalCursor cursor,
        IMftSliceSource source,
        MftScanOptions scanOptions,
        BlockWriteReporting reporting,
        CancellationToken cancellationToken);
}

/// <summary>The client-created section a scan writes into and whether its block is delete-on-close, so never flushed.</summary>
readonly record struct BlockSectionTarget(string SectionName, bool DeleteOnClose);

interface IBlockScanFrameSink
{
    void Capacity(uint capacity);

    void Batch(MftScannedLink[] links, string[] names);
}
