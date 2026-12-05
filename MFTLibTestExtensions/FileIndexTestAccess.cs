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

    internal static FileIndexOptions WithTimeProvider(FileIndexOptions options, TimeProvider timeProvider) =>
        options with { TimeProvider = timeProvider };

    internal static JournalMutator CreateJournalMutator(BlockWriter writer,
        JournalMutator.DeletePendingRenameDetector? isDeletePendingRename = null) =>
        new(writer, isDeletePendingRename: isDeletePendingRename);
}
