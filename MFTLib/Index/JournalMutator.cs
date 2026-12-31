namespace MFTLib.Index;

/// <summary>
///     Applies USN journal batches to a block in place. Handed-out handles never dangle and
///     never read garbage; their values simply become current. A journal record carries only
///     its own event time, never the file's size or last-write time, so the mutator keeps those
///     scanned observations when an event cannot have changed them and marks them unknown when
///     it can have; every row write goes through <see cref="BlockWriter" />, which holds the
///     block's access scope. The batch also holds an access scope across incarnation checks,
///     handle creation and event path reads between writer calls. A record the block cannot store is
///     refused whole: nothing of it is written and its cycle is not marked.
///     <see cref="ApplyUntilRefusal" /> stops there with the cursor on the refused record, and the index either grows
///     the block and resumes at that record or, when no growth can store it, flags the block, skips the record and
///     resumes after it. NTFS closes every open cycle with a record
///     that repeats the cycle's reasons plus <see cref="UsnReason.Close" />; the mutator
///     coalesces that close record against the reasons the cycle already reported (tracked per
///     root block in <see cref="ReportedReasonCycles" />), so one real transition raises one
///     change while the row still takes the close record's attributes.
///     A data write that happens inside the create cycle (a record whose reasons still include
///     <see cref="UsnReason.FileCreate" /> before the cycle's close) is part of the creation
///     and raises nothing extra.
///     Suppression is keyed on what the cycle applied, not on the reason bit alone: a second
///     rename inside one open cycle (NTFS writes one record pair per rename and requires no
///     close between renames) carries a new name or parent and classifies again; only the
///     repetition of the applied name and parent is the echo.
///     A file with several names has a row for each; its records go to <see cref="ApplyToLinkedFile" />.
///     Change sites come from <see cref="IndexNavigation.BuildChangeSite" />, which never fails on content: a parent
///     chain that cannot be rooted degrades that one change to its name without a path, so the batch still commits
///     and the cursor still advances.
/// </summary>
sealed partial class JournalMutator
{
    internal delegate bool DeletePendingRenameDetector(BlockFile block, ulong newParentRecordNumber, string newName);

    readonly DeletePendingRenameDetector _isDeletePendingRename;
    readonly bool _holdsEveryName;

    /// <summary>A mutator of the block <paramref name="writer" /> writes.</summary>
    /// <param name="writer">The writer of the block this mutator applies batches to.</param>
    /// <param name="fileNames">
    ///     The source's re-read of each file the batch reports a hard-link change for; a link change of a file it does
    ///     not answer for is applied as unreadable.
    /// </param>
    /// <param name="isDeletePendingRename">Recognizes a rename into <c>\$Extend\$Deleted</c>; null is the NTFS default.</param>
    public JournalMutator(BlockWriter writer, IReadOnlyList<FileNameResolution>? fileNames = null,
        DeletePendingRenameDetector? isDeletePendingRename = null)
    {
        ArgumentNullException.ThrowIfNull(writer);
        Writer = writer;
        _holdsEveryName = writer.Block.Header.HoldsEveryName;
        _isDeletePendingRename = isDeletePendingRename ?? ExtendDeletedTarget.Matches;
        RememberFileNames(fileNames);
    }

    public BlockWriter Writer { get; }

    /// <summary>
    ///     <paramref name="rootBlock" /> pinned on the block this mutator writes, so a change's path and handle are read
    ///     on the rows and names it just wrote, whatever mapping the lineage publishes as current.
    /// </summary>
    PinnedRootBlock Written(RootBlock rootBlock) => new(rootBlock, Writer.Block);

    internal MutationHooks Hooks { get; } = new();

    /// <summary>Per-mutator observation immediately before modification path materialization.</summary>
    internal sealed class MutationHooks
    {
        internal Action? _beforeModificationPath;
    }

    public bool CapacityExhausted => Writer.CapacityExhausted;

    /// <summary>
    ///     Applies <paramref name="entries" /> from <paramref name="firstIndex" /> in order and stops at the first record
    ///     the block cannot store. Entries are applied sequentially rather than grouped, because a create and a delete
    ///     for one record can share a batch. A refusal writes nothing of its record and leaves its cycle unmarked, so
    ///     the block is exactly consistent: rows reflect the records before the refused index, and the cursor is
    ///     written as <c>cursor with { NextUsn = entries[i].Usn }</c> for the refused index <c>i</c>. Without a refusal the
    ///     cursor is <paramref name="cursor" />. The generation is bumped once if the applied prefix changed anything.
    /// </summary>
    /// <param name="rootBlock">The root block the changes are minted against.</param>
    /// <param name="entries">The batch.</param>
    /// <param name="firstIndex">Index of the first record to apply, from 0 to the entry count.</param>
    /// <param name="cursor">Journal cursor to store when the whole range applies.</param>
    /// <returns>The applied prefix's changes and the refusal it stopped at, if any.</returns>
    public JournalApplyResult ApplyUntilRefusal(RootBlock rootBlock,
        IReadOnlyList<UsnJournalEntry> entries, int firstIndex, UsnJournalCursor cursor)
    {
        ArgumentNullException.ThrowIfNull(rootBlock);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentOutOfRangeException.ThrowIfNegative(firstIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(firstIndex, entries.Count);

        // Writer methods protect only their own accesses. Keep incarnation reads, handle creation
        // and event path materialization mapped across the gaps between those methods as well.
        using var access = Writer.Block.TakeAccess();
        var batch = BeginBatch(rootBlock, cursor);
        JournalRefusal? refusal = null;
        for (var index = firstIndex; index < entries.Count; index++)
        {
            var outcome = ApplyOne(batch, entries[index]);
            if (outcome.Refusal != WriteRefusal.None)
            {
                refusal = new JournalRefusal { Index = index, Reason = outcome.Refusal, Growable = outcome.Growable };
                break;
            }

            if (outcome.Change is not null)
            {
                batch.Changes.Add(outcome.Change);
            }
        }

        Writer.SetJournalCursor(refusal is { } stopped ? cursor with { NextUsn = entries[stopped.Index].Usn } : cursor);
        if (batch.Changes.Count > 0 || batch.RowMutated)
        {
            Writer.BumpGeneration();
        }

        return new JournalApplyResult(batch.Changes, refusal) { SkippedLinkChanges = batch.SkippedLinkChanges };
    }

    /// <summary>The result of one record: the change it minted, or the refusal that left it unapplied.</summary>
    readonly record struct ApplyOutcome(FileChange? Change, WriteRefusal Refusal = WriteRefusal.None,
        bool Growable = false)
    {
        public static ApplyOutcome Applied(FileChange? change) => new(change);

        public static ApplyOutcome Refused(WriteRefusal reason, bool growable = true) => new(null, reason, growable);
    }

    ApplyOutcome ApplyOne(BatchProgress batch, UsnJournalEntry entry)
    {
        var rowIndex = (uint)entry.RecordNumber;
        if (entry.RecordNumber > uint.MaxValue)
        {
            return ApplyOutcome.Refused(WriteRefusal.Slots, growable: false);
        }

        if (rowIndex >= Writer.SlotCapacity)
        {
            return ApplyOutcome.Refused(WriteRefusal.Slots);
        }

        // NTFS accumulates reason flags while a file handle is open and closes it with a final
        // record that repeats every reason already delivered for that open cycle plus
        // USN_REASON_CLOSE. Every record in the cycle (intermediate or close) is therefore
        // classified only by the reasons this cycle has not reported yet; bits already reported
        // must not classify a subsequent record a second time. A data write inside the create
        // cycle is part of the creation and raises nothing extra, so a cycle that reported
        // FileCreate treats all modification reasons as reported. RenameOldName never
        // classifies: it is the paired frame whose RenameNewName sibling carries the rename.
        var cycles = batch.RootBlock.ReportedCycles;
        var reported = cycles.GetReportedReasons(rowIndex, entry.SequenceNumber);
        var meaningful = entry.Reason & ~(UsnReason.Close | UsnReason.RenameOldName);
        var classification = meaningful & ~reported;

        // Only the exact repetition of the name and parent this cycle already applied is a rename echo;
        // a different name or parent inside the same open cycle classifies as the new rename it is.
        if ((classification & UsnReason.RenameNewName) == 0
            && (meaningful & UsnReason.RenameNewName) != 0
            && !cycles.IsReportedRenameEcho(rowIndex, entry.SequenceNumber, entry.FileName,
                entry.ParentRecordNumber))
        {
            classification |= UsnReason.RenameNewName;
        }

        var outcome = ApplyClassified(batch, entry, rowIndex, classification, meaningful);

        // A refused record is applied whole later, so its cycle must not read as reported: a later close record
        // of the same cycle would otherwise be taken for an echo.
        if (outcome.Refusal != WriteRefusal.None)
        {
            return outcome;
        }

        if (entry.IsClose)
        {
            cycles.CloseCycle(rowIndex);
        }
        else if (meaningful != UsnReason.None)
        {
            cycles.MarkReported(rowIndex, entry.SequenceNumber, meaningful, entry.FileName,
                entry.ParentRecordNumber);
        }

        return outcome;
    }

    /// <summary>Applies one record by the first arm its classification selects.</summary>
    ApplyOutcome ApplyClassified(BatchProgress batch, UsnJournalEntry entry, uint rowIndex, UsnReason classification,
        UsnReason meaningful)
    {
        // The one test a file with one name pays. The flag outlives the record row's own name, so a file whose first
        // name was deleted is still reached.
        if ((Writer.Block.RowAt(rowIndex).Flags & RowFlags.HasOtherLinks) != 0)
        {
            return ApplyToLinkedFile(batch, entry, rowIndex, classification, meaningful);
        }

        var rootBlock = batch.RootBlock;
        if ((classification & UsnReason.FileCreate) == 0 && IsEarlierIncarnation(rowIndex, entry))
        {
            return ApplyOutcome.Applied(null);
        }

        if ((classification & UsnReason.FileDelete) != 0)
        {
            return ApplyDelete(rootBlock, entry, rowIndex);
        }

        if ((meaningful & UsnReason.HardLinkChange) != 0)
        {
            return _holdsEveryName
                ? ApplyToLinkedFile(batch, entry, rowIndex, classification, meaningful)
                : ApplyLinkChange(batch, entry, rowIndex, classification);
        }

        if ((classification & UsnReason.FileCreate) != 0)
        {
            return ApplyCreate(rootBlock, entry, rowIndex, entry.FileName, entry.ParentRecordNumber);
        }

        if ((classification & UsnReason.RenameNewName) != 0)
        {
            return ApplyRenameArm(rootBlock, entry, rowIndex, classification);
        }

        if (classification != UsnReason.None)
        {
            return ApplyModification(rootBlock, entry, rowIndex, classification);
        }

        if (entry.IsClose && ApplyCloseMetadata(entry, rowIndex))
        {
            batch.RowMutated = true;
        }

        return ApplyOutcome.Applied(null);
    }

    ApplyOutcome ApplyDelete(RootBlock rootBlock, UsnJournalEntry entry, uint rowIndex)
    {
        var flags = Writer.ReadRowFlags(rowIndex);
        if ((flags & RowFlags.Tombstone) != 0)
        {
            return ApplyOutcome.Applied(null);
        }

        var hydration = TryHydrateRow(entry, rowIndex, out _);
        if (hydration.Refusal != WriteRefusal.None)
        {
            return hydration;
        }

        // A pending row stores its pre-move full path verbatim in the name column, so completing
        // the tombstone never walks a parent chain that may have been renamed or reused since.
        var site = IndexNavigation.BuildChangeSite(Written(rootBlock), rowIndex);
        var refusal = Writer.MarkTombstone(rowIndex);
        if (refusal != WriteRefusal.None)
        {
            return ApplyOutcome.Refused(refusal);
        }

        return ApplyOutcome.Applied(new FileChange(FileChangeKind.Deleted, FileEntry.Create(Written(rootBlock), rowIndex),
            site, entry.TimestampUtc));
    }

    /// <summary>
    ///     The rename arm of <see cref="ApplyOne" />: a rename of a row the index never
    ///     had is reported as a create, because there is no real previous path to give it.
    /// </summary>
    ApplyOutcome ApplyRenameArm(RootBlock rootBlock, UsnJournalEntry entry, uint rowIndex,
        UsnReason classification)
    {
        if (IsDeletedRow(rowIndex))
        {
            return ApplyOutcome.Applied(null);
        }

        var hydration = TryHydrateRow(entry, rowIndex, out var hydrated);
        if (hydration.Refusal != WriteRefusal.None)
        {
            return hydration;
        }

        if (hydrated)
        {
            return ApplyOutcome.Applied(new FileChange(FileChangeKind.Created,
                FileEntry.Create(Written(rootBlock), rowIndex), IndexNavigation.BuildChangeSite(Written(rootBlock), rowIndex),
                entry.TimestampUtc));
        }

        return ApplyRename(rootBlock, entry, rowIndex, classification, entry.FileName, entry.ParentRecordNumber);
    }

    /// <summary>
    ///     Applies a close record's attributes without a change notification when its cycle already
    ///     reported every meaningful reason. Scanned size and last-write observations are preserved,
    ///     and unused or deleted slots stay untouched.
    /// </summary>
    bool ApplyCloseMetadata(UsnJournalEntry entry, uint rowIndex)
    {
        return Writer.UpdateRowMetadata(rowIndex, (uint)entry.FileAttributes, RowFreshness.Unchanged);
    }

    ApplyOutcome ApplyCreate(RootBlock rootBlock, UsnJournalEntry entry, uint rowIndex, string name,
        ulong parentRecordNumber)
    {
        if (parentRecordNumber > uint.MaxValue)
        {
            return ApplyOutcome.Refused(WriteRefusal.Slots, growable: false);
        }

        var columns = BuildColumns(entry, (uint)parentRecordNumber);
        var refusal = Writer.TryWriteRow(rowIndex, name, in columns);
        if (refusal != WriteRefusal.None)
        {
            return ApplyOutcome.Refused(refusal);
        }

        Writer.InvalidateDeletedDescendants(rowIndex);

        return ApplyOutcome.Applied(new FileChange(FileChangeKind.Created, FileEntry.Create(Written(rootBlock), rowIndex),
            IndexNavigation.BuildChangeSite(Written(rootBlock), rowIndex), entry.TimestampUtc));
    }

    /// <summary>Moves the row to <paramref name="name" /> under <paramref name="parentRecordNumber" />.</summary>
    ApplyOutcome ApplyRename(RootBlock rootBlock, UsnJournalEntry entry, uint rowIndex,
        UsnReason classification, string name, ulong parentRecordNumber)
    {
        if (parentRecordNumber > uint.MaxValue)
        {
            return ApplyOutcome.Refused(WriteRefusal.Slots, growable: false);
        }

        var previousSite = IndexNavigation.BuildChangeSite(Written(rootBlock), rowIndex);
        var previousPath = previousSite.Path;
        if (_isDeletePendingRename(Writer.Block, parentRecordNumber, name))
        {
            var pendingRefusal = Writer.MarkDeletePending(rowIndex, previousPath ?? previousSite.Name);
            return pendingRefusal != WriteRefusal.None
                ? ApplyOutcome.Refused(pendingRefusal)
                : ApplyOutcome.Applied(new FileChange(FileChangeKind.DeletePending,
                    FileEntry.Create(Written(rootBlock), rowIndex), previousSite, entry.TimestampUtc));
        }

        // A refused rename leaves the row whole: the record's attributes are not applied without its name.
        var renameRefusal = Writer.TryRenameRow(rowIndex, name, (uint)parentRecordNumber);
        if (renameRefusal != WriteRefusal.None)
        {
            return ApplyOutcome.Refused(renameRefusal);
        }

        Writer.UpdateRowMetadata(rowIndex, (uint)entry.FileAttributes, FreshnessFor(classification));
        return ApplyOutcome.Applied(new FileChange(FileChangeKind.Renamed,
            FileEntry.Create(Written(rootBlock), rowIndex), IndexNavigation.BuildChangeSite(Written(rootBlock), rowIndex),
            entry.TimestampUtc, previousPath));
    }

    /// <summary>
    ///     Handles any reason other than create, delete, or rename, updating attributes and
    ///     invalidating scanned observations per <see cref="FreshnessFor" />.
    /// </summary>
    ApplyOutcome ApplyModification(RootBlock rootBlock, UsnJournalEntry entry, uint rowIndex,
        UsnReason classification)
    {
        if (IsDeletedRow(rowIndex))
        {
            return ApplyOutcome.Applied(null);
        }

        var hydration = TryHydrateRow(entry, rowIndex, out _);
        if (hydration.Refusal != WriteRefusal.None)
        {
            return hydration;
        }

        Writer.UpdateRowMetadata(rowIndex, (uint)entry.FileAttributes, FreshnessFor(classification));
        Hooks._beforeModificationPath?.Invoke();
        return ApplyOutcome.Applied(new FileChange(FileChangeKind.Modified, FileEntry.Create(Written(rootBlock), rowIndex),
            IndexNavigation.BuildChangeSite(Written(rootBlock), rowIndex), entry.TimestampUtc));
    }

    static RowFreshness FreshnessFor(UsnReason classification)
    {
        const UsnReason contentReasons = UsnReason.DataOverwrite | UsnReason.DataExtend | UsnReason.DataTruncation;
        if ((classification & contentReasons) != 0)
        {
            return RowFreshness.ContentInvalidated;
        }

        return (classification & UsnReason.BasicInfoChange) != 0
            ? RowFreshness.LastWriteInvalidated
            : RowFreshness.Unchanged;
    }

    /// <summary>
    ///     True when the row holds a file whose sequence number differs from the record's: the record belongs to
    ///     another incarnation of the record number and must not mutate this one.
    /// </summary>
    bool IsEarlierIncarnation(uint rowIndex, UsnJournalEntry entry)
    {
        ref readonly var row = ref Writer.Block.RowAt(rowIndex);
        var stored = Writer.Block.FileSequenceAt(rowIndex);
        return row.IsInUse && (row.Flags & RowFlags.Tombstone) == 0 && stored != 0 && stored != entry.SequenceNumber;
    }

    bool IsDeletedRow(uint rowIndex)
    {
        return (Writer.ReadRowFlags(rowIndex) & FileRow.DeletedFlags) != 0;
    }
}
