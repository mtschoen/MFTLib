using MFTLib.Index;

namespace MFTLibTestExtensions;

/// <summary>Applies synthetic journal batches to an index in consumer tests.</summary>
public static class FileIndexTestAccess
{
    /// <summary>
    ///     Applies entries to the current block, advances its cursor and raises
    ///     <see cref="FileIndex.Changed" /> before returning the changes routed to <paramref name="index" />.
    /// </summary>
    /// <param name="index">The index receiving the synthetic batch.</param>
    /// <param name="volume">The root whose block receives the entries.</param>
    /// <param name="entries">The synthetic journal records to apply.</param>
    /// <param name="cursor">The journal identifier and post-batch cursor stamped into the block.</param>
    /// <returns>The applied changes inside the receiving index's view.</returns>
    /// <exception cref="ArgumentException"><paramref name="volume" /> is not part of <paramref name="index" />.</exception>
    public static Task<IReadOnlyList<FileChange>> ApplyJournalEntriesAsync(FileIndex index, VolumeKey volume,
        IReadOnlyList<SyntheticJournalRecord> entries, SyntheticJournalCursor cursor)
    {
        ArgumentNullException.ThrowIfNull(index);
        return index.ApplyJournalEntriesAsync(volume, entries.ToProduction(), cursor.JournalIdentifier,
            cursor.NextUsn);
    }

    /// <summary>
    ///     Blocks the calling thread until a persistent <paramref name="condition" /> holds. The condition is
    ///     evaluated on the calling thread at once, then re-evaluated on coalescing wake-ups from
    ///     <paramref name="index" />'s watch pump. The pump signals before and after delivering
    ///     <see cref="FileIndex.Changed" /> for an applied batch, before and after delivering
    ///     <see cref="FileIndex.WatchStateChanged" /> for the caught-up marker, and for pump-ending faults
    ///     once the fault and any recovery it queued are readable through <see cref="FileIndex.Status" />
    ///     and again once <see cref="FileIndex.WatchStateChanged" /> and <see cref="FileIndex.WatchFaulted" />
    ///     are delivered. Multiple signals before the caller runs coalesce into one re-evaluation, so
    ///     <paramref name="condition" /> must observe persistent state rather than a transient edge. A
    ///     synchronous handler that holds a lock its own event handlers need can therefore wait for the
    ///     library to record an item whose delivery that lock holds back. Non-fatal
    ///     <see cref="FileIndex.WatchFaulted" /> notifications (such as capacity exhaustion after a batch's
    ///     <see cref="FileIndex.Changed" /> delivery) and state recorded only by a later rescan or recovery
    ///     do not signal until the pump's next step.
    /// </summary>
    /// <param name="index">The index whose root's watch pump is observed.</param>
    /// <param name="condition">The state to wait for; it must not wait for the pump.</param>
    /// <param name="cancellationToken">Ends the wait with <see cref="OperationCanceledException" />.</param>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was cancelled before the condition held.</exception>
    public static void WaitForWatchCondition(FileIndex index, Func<bool> condition,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(condition);
        var signal = WatchPumpSignal.For(index);
        while (true)
        {
            var step = signal.Next;
            if (condition())
            {
                return;
            }

            TestGate.WaitSynchronously(step, cancellationToken);
        }
    }

    internal static FileIndexOptions WithTimeProvider(FileIndexOptions options, TimeProvider timeProvider) =>
        options with { TimeProvider = timeProvider };

    internal static JournalMutator CreateJournalMutator(BlockWriter writer,
        JournalMutator.DeletePendingRenameDetector? isDeletePendingRename = null) =>
        new(writer, isDeletePendingRename: isDeletePendingRename);
}
