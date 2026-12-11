
namespace MFTLib;

/// <summary>Grows one volume's USN journal in place.</summary>
sealed partial class JournalBrokerHost
{
    // Exactly one reply per request, carrying its id: UsnJournalGrowthResult with the classified
    // growth result on success, Error carrying the argument or OS failure otherwise.
    async Task HandleGrowUsnJournalAsync(ControlSession session, GrowUsnJournalFrame request)
    {
        var requestId = request.RequestId;
        UsnJournalGrowthResult growth;
        try
        {
            growth = _volumeAccess.GrowUsnJournal(
                request.Volume,
                request.MaximumSize,
                request.AllocationDelta,
                request.AllowAboveMaximumRecommendedSize);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await WriteControlErrorAsync(session, requestId, exception.Message).ConfigureAwait(false);
            return;
        }

        await WriteControlFrameAsync(session,
                new UsnJournalGrowthResultFrame(requestId, growth))
            .ConfigureAwait(false);
    }
}
