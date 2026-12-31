namespace MFTLib.Index;

sealed partial class JournalMutator
{
    /// <summary>What one <see cref="ApplyUntilRefusal" /> call has done so far, and what its records need to know of the batch.</summary>
    sealed class BatchProgress(RootBlock rootBlock, UsnJournalCursor cursor, LinkChangeNote? interruptedLinkChange)
    {
        public RootBlock RootBlock { get; } = rootBlock;

        /// <summary>
        ///     The hard-link record the block's journal position stands on, when an earlier attempt at it began: this
        ///     batch replays it. Read once, so a note this batch stores never decides one of its own records.
        /// </summary>
        public LinkChangeNote? InterruptedLinkChange { get; } = interruptedLinkChange;

        public List<FileChange> Changes { get; } = [];

        /// <summary>Set when a row changed without an event.</summary>
        public bool RowMutated { get; set; }

        /// <summary>Hard-link records of files the block has no row for.</summary>
        public int SkippedLinkChanges { get; set; }

        public UsnJournalCursor PositionOf(UsnJournalEntry entry) => cursor with { NextUsn = entry.Usn };
    }

    /// <summary>
    ///     Starts a batch. A block that holds every name is marked open first, before any change a power loss could
    ///     persist out of order. Its note counts as interrupted only while the journal position still stands on it.
    /// </summary>
    BatchProgress BeginBatch(RootBlock rootBlock, UsnJournalCursor cursor)
    {
        if (!_holdsEveryName)
        {
            return new BatchProgress(rootBlock, cursor, null);
        }

        Writer.MarkOpenForThisBoot();
        var note = Writer.LinkChange;
        return new BatchProgress(rootBlock, cursor, note?.Usn == Writer.Block.Header.UsnNextUsn ? note : null);
    }
}
