using MFTLib.Index;

namespace MFTLib;

/// <summary>
///     The one implementation that turns a scan's parsed slices into an index block. Direct producers complete it
///     locally; the broker streams its link plan to the client, which extends and completes its own mapping.
/// </summary>
static class MftBlockScan
{
    // The processing step each flushed range of the completed block publishes.
    internal const string FlushStep = "block flush";

    // The processing step the posting build publishes, so a host sees progress while the base is written.
    internal const string PostingBuildStep = "posting build";

    internal static BlockWriteResult WriteToBrokerBlock(
        BlockFile block, UsnJournalCursor cursor, IMftSliceSource source, MftScanOptions scanOptions,
        BlockWriteReporting reporting, CancellationToken cancellationToken)
    {
        var writer = new BlockWriter(block);
        return MftBlockRowWriter.WriteRows(writer, source, scanOptions, reporting, rows =>
        {
            var frames = reporting.LinkFrames ?? throw new InvalidOperationException("The broker scan has no link frame sink.");
            long windowSkipped = 0;
            if (!writer.NameRegionsNeedGrowth)
            {
                rows.Links.Preflight();
                windowSkipped = reporting.Window?.Restore(writer, rows.Links) ?? 0;
                frames.Capacity(LinkLayout.PlanScanCapacity(rows.Links.AcceptedCount, block.SlotCapacity));
                var batching = new BatchingLinkSink(frames);
                rows.Links.Write(batching);
                batching.Flush();
            }
            else
            {
                frames.Capacity(0);
            }

            writer.SetJournalCursor(cursor);
            if (!writer.NameRegionsNeedGrowth)
            {
                reporting.Progress?.Report(BlockWriteProgress.Indexing);
            }

            if (block.FlushesOnCompletion)
            {
                block.Flush(reporting.Operation is null ? null : _ => reporting.Operation.Processing(FlushStep));
            }

            return new BlockWriteResult(writer.RowCount, block.NamePoolUsed,
                rows.BaseWrite.SkippedRecordCount + rows.Links.SkippedCount + rows.Links.WriteSkippedCount + windowSkipped);
        }, cancellationToken);
    }

    sealed class BatchingLinkSink(IBlockScanFrameSink frames) : IMftLinkRowSink
    {
        const int MaximumBatchBytes = 1 << 20;
        readonly List<MftScannedLink> _links = [];
        readonly List<string> _names = [];
        int _bytes = sizeof(int);

        public WriteRefusal TryAddLink(BlockWriter writer, BlockAccessScope access, in MftScannedLink link,
            ReadOnlySpan<char> name)
        {
            var bytes = 14 + (name.Length * 2);
            if (_links.Count > 0 && _bytes + bytes > MaximumBatchBytes)
            {
                Flush();
            }

            _links.Add(link);
            _names.Add(name.ToString());
            _bytes += bytes;
            if (_bytes >= MaximumBatchBytes)
            {
                Flush();
            }

            return WriteRefusal.None;
        }

        internal void Flush()
        {
            if (_links.Count == 0)
            {
                return;
            }

            frames.Batch([.. _links], [.. _names]);
            _links.Clear();
            _names.Clear();
            _bytes = sizeof(int);
        }
    }

    /// <summary>Fits a scan's skipped count into the public diagnostic without failing a completed scan.</summary>
    internal static uint SaturateSkippedRecordCount(long skippedRecordCount) =>
        (uint)Math.Clamp(skippedRecordCount, 0L, uint.MaxValue);

    /// <summary>
    ///     Writes the source's rows as it parses, stamps the journal cursor, reports <see cref="BlockScanPhase.Indexing" />
    ///     and completes the block. An attempt skips posting construction and <see cref="BlockScanPhase.Indexing" /> only
    ///     when it will be retried with a larger name region and discarded; a clamped attempt cannot grow, so it builds
    ///     postings and reports <see cref="BlockScanPhase.Indexing" />.
    /// </summary>
    /// <param name="block">The block section to fill.</param>
    /// <param name="stamp">The journal cursor and completion clock to stamp into the block; a dump or uncached local producer passes a zero cursor.</param>
    /// <param name="source">The scan's slices; the caller disposes it.</param>
    /// <param name="scanOptions">Freed-record inclusion for the scan.</param>
    /// <param name="reporting">Where the write publishes its progress and processing steps.</param>
    /// <param name="cancellationToken">Cancels the write between slices and the posting build every 4096 rows.</param>
    /// <returns>The row count, name pool usage and skipped record count of the completed block.</returns>
    internal static BlockWriteResult WriteToBlock(
        BlockFile block, BlockStamp stamp, IMftSliceSource source, MftScanOptions scanOptions,
        BlockWriteReporting reporting, CancellationToken cancellationToken)
    {
        var writer = new BlockWriter(block);
        var operation = reporting.Operation;
        var result = MftBlockRowWriter.Write(writer, source, scanOptions, reporting, cancellationToken);
        writer.SetJournalCursor(stamp.Cursor);
        // An attempt skips posting construction and the Indexing report only when it will be retried with a larger name
        // region and discarded; a clamped attempt cannot grow, so it builds postings and reports Indexing.
        var buildPostings = !writer.NameRegionsNeedGrowth;
        if (buildPostings)
        {
            reporting.Progress?.Report(BlockWriteProgress.Indexing);
        }

        writer.Complete(stamp.TimeProvider.GetUtcNow().UtcDateTime,
            operation is null ? null : _ => operation.Processing(FlushStep),
            operation is null ? null : () => operation.Processing(PostingBuildStep),
            buildPostings, cancellationToken);
        return result;
    }
}

/// <summary>What a completed block records about when and where in the journal it was written.</summary>
/// <param name="Cursor">The journal cursor armed before the scan; zero for a dump or uncached local scan.</param>
/// <param name="TimeProvider">Read once, after the last row is written, for the completion time stamped into the block header.</param>
readonly record struct BlockStamp(UsnJournalCursor Cursor, TimeProvider TimeProvider);
