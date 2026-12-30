using System.Runtime.CompilerServices;
using MFTLib.NativeInterop;

namespace MFTLib;

sealed partial class UsnJournalVolume
{
    /// <summary>
    ///     Yields batches of USN journal entries and their post-batch cursors as filesystem changes arrive.
    ///     Blocks on the kernel (zero CPU) until new entries appear.
    ///     Cancellation remains observable across read issuance and interrupts an idle kernel wait.
    ///     The pending read completes before its native buffers and cancellation event are released.
    ///     A read error, a malformed record included, throws InvalidOperationException without
    ///     yielding that buffer or moving the cursor.
    /// </summary>
    internal async IAsyncEnumerable<(UsnJournalEntry[] Entries, UsnJournalCursor Cursor)> WatchUsnJournal(
        UsnJournalCursor since,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_volumeHandle.IsClosed, this);
        var current = since;

        using var session = new UsnWatchSession(FileUtilities.Hooks._getWatchVolumeHandle(MFTUtilities.GetVolumePath(_volume)));
        await using var registration = cancellationToken.Register(session.Cancel);

        while (!cancellationToken.IsCancellationRequested)
        {
            ObjectDisposedException.ThrowIf(_volumeHandle.IsClosed, this);

            var resultPtr = await session.ReadBatchAsync(current, cancellationToken)
                .ConfigureAwait(false);

            var (entries, cursor) = ConsumeNativeJournalResult(resultPtr, "WatchUsnJournalBatch");
            current = cursor;

            if (entries.Length == 0)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    yield break;
                }

                // If ERROR_OPERATION_ABORTED (995) arrives without a requested cancellation,
                // the loop silently retries instead of surfacing an error; acceptable today
                // because CancelIoEx is only invoked from this token's registration.
                continue;
            }

            yield return (entries, cursor);
        }
    }
}
