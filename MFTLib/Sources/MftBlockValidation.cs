using MFTLib.Index;

namespace MFTLib;

/// <summary>
///     Checks the producer's published cursors and armed journal position. The shared block validator runs
///     before a growth retry discards a candidate or the index accepts the final result.
/// </summary>
static class MftBlockValidation
{
    static void Validate(BlockFile block, UsnJournalCursor armed)
    {
        var header = block.Header;

        // A broker writes the block through its own mapping, so this block's cursors learn the
        // published row count and name-pool length here, checked against its own capacities.
        if (!block.TryAdoptPublishedCursors(header))
        {
            throw new InvalidOperationException($"Block validation failed: {BlockValidationResult.InconsistentRegions}.");
        }

        if (header.UsnJournalIdentifier != armed.JournalIdentifier || header.UsnNextUsn != armed.NextUsn)
        {
            throw new InvalidOperationException("Block journal cursor does not match the armed cursor.");
        }
    }

    internal static MftBlockProduceResult Finish(MftBlockProduceRequest request, BlockFile block,
        UsnJournalCursor armed, uint skippedRecordCount, JournalCheckpointLoss? catchUpLoss)
    {
        try
        {
            Validate(block, armed);
            return new MftBlockProduceResult(block, skippedRecordCount) { CatchUpLoss = catchUpLoss };
        }
        catch (Exception exception)
        {
            block.Dispose();
            request.Store.TryDeleteFailedCreate(request.BlockPath, request.Diagnostics,
                $"the MFT producer's completed block failed validation: {exception.Message}");
            throw;
        }
    }
}
