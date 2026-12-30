namespace MFTLib.Index;

internal sealed partial class BlockProduction
{
    /// <summary>
    ///     Produces one root's block through <see cref="ProduceRootBlockCoreAsync" /> and ends the
    ///     root's scan with exactly one <see cref="IndexScanPhase.Finished" /> sample to
    ///     <see cref="FileIndexOptions.ScanProgress" />, after the producer's last sample, whether the
    ///     scan produced a block, failed, or was cancelled. Every scan entry point (open, catch-up
    ///     retry, rescan) goes through here, so each scan reports its own.
    ///     <paramref name="minimumCapacities" /> are the regional minima from the block being replaced.
    /// </summary>
    internal async Task<ScanOutcome> ProduceAsync(CanonicalCacheSlot.ScanBlockTarget target,
        CacheLocation? cacheLocation, BlockCapacities minimumCapacities, CancellationToken cancellationToken)
    {
        var outcome = IndexScanOutcome.Failed;
        uint rowsWritten = 0;
        try
        {
            var produced = await ProduceRootBlockCoreAsync(target.Path, target.DeleteOnClose, cacheLocation,
                minimumCapacities, cancellationToken).ConfigureAwait(false);
            if (produced.Block is { } block)
            {
                outcome = IndexScanOutcome.Succeeded;
                rowsWritten = block.Header.RowCount;
            }

            return produced;
        }
        catch (OperationCanceledException)
        {
            outcome = IndexScanOutcome.Cancelled;
            throw;
        }
        finally
        {
            ReportFinished(outcome, rowsWritten);
        }
    }

    /// <summary>
    ///     Reports the Finished sample. A throwing handler is contained and logged to
    ///     <see cref="FileIndexOptions.Diagnostics" />: the scan's result is already decided, so the
    ///     handler must neither replace the original exception nor strand a produced block.
    /// </summary>
    void ReportFinished(IndexScanOutcome outcome, uint rowsWritten)
    {
        try
        {
            ((IProgress<IndexScanProgress>)Context).Report(
                new IndexScanProgress(Context.Root, IndexScanPhase.Finished, rowsWritten)
                {
                    Outcome = outcome
                });
        }
        catch (Exception exception)
        {
            DiagnosticsReport.Send(Context.Diagnostics,
                $"Root {Context.Root}: the progress handler threw on the Finished sample: {exception.Message}");
        }
    }
}
