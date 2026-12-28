using System.Runtime.CompilerServices;
using MFTLibTestExtensions;

namespace MFTLib.Tests.TestSupport;

static class ScriptedJournalStreams
{
    public static IAsyncEnumerable<(
        IReadOnlyList<SyntheticJournalRecord> Entries, SyntheticJournalCursor Cursor)> OneBatchThenQuiet(
        SyntheticJournalRecord[] entries, SyntheticJournalCursor cursor,
        CancellationToken cancellationToken) =>
        BatchesThenQuiet([(entries, cursor)], cancellationToken);

    public static async IAsyncEnumerable<(
        IReadOnlyList<SyntheticJournalRecord> Entries, SyntheticJournalCursor Cursor)> BatchesThenQuiet(
        (SyntheticJournalRecord[] Entries, SyntheticJournalCursor Cursor)[] batches,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var batch in batches)
        {
            yield return batch;
        }

        await CancellationWaits.UntilCancelledAsync(cancellationToken).ConfigureAwait(false);
    }
}
