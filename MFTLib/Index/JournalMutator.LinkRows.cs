namespace MFTLib.Index;

/// <summary>
///     The rules of a file with several rows, one per hard link (<c>docs/index-format.md</c>, "Journal rules for link
///     rows"). A file whose record row has no <see cref="RowFlags.HasOtherLinks" /> flag never reaches them, except with
///     a hard-link record of a block that <see cref="BlockHeader.HoldsEveryName" />. Names are compared exactly, because
///     NTFS records the stored spelling whatever spelling the caller used.
///     <para>
///         Applying a name change twice is not harmless here, so each one first stores its own journal position: a replay
///         after a crash starts at the last change begun and never before it. Each is safe to repeat from there: a
///         rename finds its row by a flag the renaming store clears, and an add or remove follows the crash note.
///     </para>
/// </summary>
sealed partial class JournalMutator
{
    const RowFlags CopiedFlags =
        RowFlags.InUse | RowFlags.Directory | RowFlags.SizeUnknown | RowFlags.LastWriteTimeUnknown;

    /// <summary>What one name record did: the row whose event it already raised, or the refusal that stopped it.</summary>
    readonly record struct NameChange(uint? ReportedRow = null, WriteRefusal Refusal = WriteRefusal.None,
        bool Growable = true);

    readonly List<uint> _fileRows = [];

    /// <summary>
    ///     Applies one record to every row of its file. A refusal can follow rows already deleted, whose events are
    ///     kept: the record applied again finds only what is left.
    /// </summary>
    ApplyOutcome ApplyToLinkedFile(BatchProgress batch, UsnJournalEntry entry, uint recordNumber,
        UsnReason classification, UsnReason meaningful)
    {
        var isLinkChange = (meaningful & UsnReason.HardLinkChange) != 0;
        var stored = Writer.Block.FileSequenceAt(recordNumber);
        var isOtherFile = stored != 0 && stored != entry.SequenceNumber;
        if (isOtherFile && (classification & UsnReason.FileCreate) == 0)
        {
            return ApplyOutcome.Applied(null);
        }

        if ((classification & UsnReason.FileDelete) != 0)
        {
            return DeleteRows(batch, entry, recordNumber, includeRecordRow: true);
        }

        var replacesUnsequenced = stored == 0 && entry.SequenceNumber != 0 &&
                                  (classification & UsnReason.FileCreate) != 0;
        if ((isOtherFile || replacesUnsequenced) && !isLinkChange)
        {
            // The record number belongs to a new file, so the old file's links are gone, whatever the journal lost.
            var removal = DeleteRows(batch, entry, recordNumber, includeRecordRow: false);
            return removal.Refusal != WriteRefusal.None
                ? removal
                : ApplyCreate(batch.RootBlock, entry, recordNumber, entry.FileName, entry.ParentRecordNumber);
        }

        if (isOtherFile || !TryFindRowToCopy(recordNumber, out var source))
        {
            batch.SkippedLinkChanges += isLinkChange ? 1 : 0;
            return ApplyOutcome.Applied(null);
        }

        var change = default(NameChange);
        if (isLinkChange)
        {
            change = ApplyLinkToggle(batch, entry, recordNumber, source);
        }
        else if ((entry.Reason & UsnReason.RenameOldName) != 0)
        {
            MarkOldName(entry, recordNumber);
        }
        else if ((classification & UsnReason.RenameNewName) != 0)
        {
            change = ApplyLinkRename(batch, entry, recordNumber, source);
        }

        if (change.Refusal != WriteRefusal.None)
        {
            return ApplyOutcome.Refused(change.Refusal, change.Growable);
        }

        UpdateEveryRow(batch, entry, recordNumber, classification, change.ReportedRow);
        return ApplyOutcome.Applied(null);
    }

    /// <summary>
    ///     Applies a hard-link record. NTFS writes the same record for an add and a remove, so a name with a row was
    ///     removed and one without was added, unless the crash note already says which this record is.
    /// </summary>
    NameChange ApplyLinkToggle(BatchProgress batch, UsnJournalEntry entry, uint recordNumber, uint source)
    {
        if (entry.ParentRecordNumber > uint.MaxValue)
        {
            return new NameChange(null, WriteRefusal.Slots, Growable: false);
        }

        var parentRow = (uint)entry.ParentRecordNumber;
        LinkChangeKind? interrupted = batch.InterruptedLinkChange is { } note && note.Usn == entry.Usn ? note.Kind : null;
        var hasRow = Writer.TryFindFileRow(recordNumber, parentRow, entry.FileName, out var row);
        if (!hasRow && _isDeletePendingRename(Writer.Block, parentRow, entry.FileName))
        {
            return FinishPendingDeletion(batch, entry, recordNumber, isReplay: interrupted is not null);
        }

        var kind = interrupted ?? (hasRow ? LinkChangeKind.Removed : LinkChangeKind.Added);
        if (hasRow == (kind == LinkChangeKind.Added))
        {
            // The interrupted attempt finished this change.
            return default;
        }

        Writer.NoteLinkChange(batch.PositionOf(entry), new LinkChangeNote(entry.Usn, kind));
        return hasRow ? DeleteRow(batch, entry, row) : AddRow(batch, entry, recordNumber, source);
    }

    /// <summary>
    ///     Finishes a name whose removal waited for a handle. The record names the entry in <c>$Extend\$Deleted</c>,
    ///     which no row holds, so with two such names the first found is finished; both are gone from their folders
    ///     already. The chosen row is flagged before the note is stored, so a replay never finishes another one.
    /// </summary>
    NameChange FinishPendingDeletion(BatchProgress batch, UsnJournalEntry entry, uint recordNumber, bool isReplay)
    {
        uint? pending = null;
        foreach (var row in RowsOf(recordNumber))
        {
            var flags = Writer.ReadRowFlags(row);
            if ((flags & RowFlags.DeletePending) == 0)
            {
                continue;
            }

            if ((flags & RowFlags.RenamePending) != 0)
            {
                pending = row;
                break;
            }

            pending ??= isReplay ? null : row;
        }

        if (pending is not { } chosen)
        {
            return default;
        }

        Writer.SetRenamePending(chosen, pending: true);
        Writer.NoteLinkChange(batch.PositionOf(entry), new LinkChangeNote(entry.Usn, LinkChangeKind.Removed));
        return DeleteRow(batch, entry, chosen);
    }

    /// <summary>
    ///     Flags the row whose old name a rename gives, in the block, so the pair can be split across batches and across
    ///     a restart. Any flag a lost rename left goes.
    /// </summary>
    void MarkOldName(UsnJournalEntry entry, uint recordNumber)
    {
        var renamed = 0u;
        var hasRow = entry.ParentRecordNumber <= uint.MaxValue &&
                     Writer.TryFindFileRow(recordNumber, (uint)entry.ParentRecordNumber, entry.FileName, out renamed);
        foreach (var row in RowsOf(recordNumber))
        {
            var isRenamed = hasRow && row == renamed;
            if (isRenamed != ((Writer.ReadRowFlags(row) & RowFlags.RenamePending) != 0))
            {
                Writer.SetRenamePending(row, isRenamed);
            }
        }
    }

    /// <summary>
    ///     Applies a new name. The flagged row takes it, or is deleted when another row of the file already has it, for
    ///     which NTFS writes no hard-link record. With no flagged row the file has the name now, so it gets a row unless
    ///     it has one; which of its rows lost its name is unknown, so none is touched.
    /// </summary>
    NameChange ApplyLinkRename(BatchProgress batch, UsnJournalEntry entry, uint recordNumber, uint source)
    {
        if (entry.ParentRecordNumber > uint.MaxValue)
        {
            return new NameChange(null, WriteRefusal.Slots, Growable: false);
        }

        var parentRow = (uint)entry.ParentRecordNumber;
        var hasTarget = Writer.TryFindFileRow(recordNumber, parentRow, entry.FileName, out var target);
        var isDeletePending = _isDeletePendingRename(Writer.Block, parentRow, entry.FileName);
        Writer.SetJournalCursor(batch.PositionOf(entry));
        if (FindFlaggedRow(recordNumber) is not { } flagged)
        {
            return hasTarget || isDeletePending ? default : AddRow(batch, entry, recordNumber, source);
        }

        if (hasTarget && target != flagged)
        {
            return DeleteRow(batch, entry, flagged);
        }

        var previousSite = SiteOf(batch, flagged);
        var refusal = isDeletePending
            ? Writer.MarkDeletePending(flagged, previousSite.Path ?? previousSite.Name)
            : Writer.TryRenameRow(flagged, entry.FileName, parentRow);
        if (refusal != WriteRefusal.None)
        {
            return new NameChange(null, refusal);
        }

        if (isDeletePending)
        {
            Report(batch, FileChangeKind.DeletePending, flagged, previousSite, entry);
        }
        else
        {
            Report(batch, FileChangeKind.Renamed, flagged, SiteOf(batch, flagged), entry, previousSite.Path);
        }

        return new NameChange(flagged);
    }

    uint? FindFlaggedRow(uint recordNumber)
    {
        foreach (var row in RowsOf(recordNumber))
        {
            var flags = Writer.ReadRowFlags(row);
            if ((flags & RowFlags.RenamePending) != 0 && FileRow.IsLiveFlags(flags))
            {
                return row;
            }
        }

        return null;
    }

    /// <summary>
    ///     Applies the record's attributes, and what its other reasons invalidate, to every live row, and reports each as
    ///     modified when there is such a reason, except the row whose own event the record already raised.
    /// </summary>
    void UpdateEveryRow(BatchProgress batch, UsnJournalEntry entry, uint recordNumber, UsnReason classification,
        uint? reportedRow)
    {
        // A create of a file that has rows is the rest of its open create cycle, met again after a restart. The writes
        // of that cycle are not in the record by themselves, so the content is unknown.
        var freshness = (classification & UsnReason.FileCreate) != 0
            ? RowFreshness.ContentInvalidated
            : FreshnessFor(classification);
        var isModified = (classification & ~(UsnReason.HardLinkChange | UsnReason.RenameNewName)) != 0;
        foreach (var row in RowsOf(recordNumber))
        {
            batch.RowMutated |= Writer.UpdateRowMetadata(row, (uint)entry.FileAttributes, freshness);
            if (isModified && row != reportedRow && FileRow.IsLiveFlags(Writer.ReadRowFlags(row)))
            {
                Report(batch, FileChangeKind.Modified, row, SiteOf(batch, row), entry);
            }
        }
    }

    /// <summary>
    ///     Deletes every remaining row of a file, delete-pending ones included, or its link rows alone. The record row
    ///     goes first, while its flag still brackets the change.
    /// </summary>
    ApplyOutcome DeleteRows(BatchProgress batch, UsnJournalEntry entry, uint recordNumber, bool includeRecordRow)
    {
        foreach (var row in RowsOf(recordNumber))
        {
            if ((row != recordNumber || includeRecordRow) && DeleteRow(batch, entry, row) is
                { Refusal: not WriteRefusal.None } refused)
            {
                return ApplyOutcome.Refused(refused.Refusal);
            }
        }

        return ApplyOutcome.Applied(null);
    }

    NameChange DeleteRow(BatchProgress batch, UsnJournalEntry entry, uint row)
    {
        // Before the store: a delete-pending row holds the path it had until its tombstone restores the bare name.
        var site = SiteOf(batch, row);
        var refusal = Writer.MarkTombstone(row);
        if (refusal != WriteRefusal.None)
        {
            return new NameChange(null, refusal);
        }

        Report(batch, FileChangeKind.Deleted, row, site, entry);
        return new NameChange(row);
    }

    /// <summary>Adds the record's name as a row with the file data of <paramref name="source" />.</summary>
    NameChange AddRow(BatchProgress batch, UsnJournalEntry entry, uint recordNumber, uint source)
    {
        var data = Writer.Block.RowAt(source);
        var columns = new RowColumns((uint)entry.ParentRecordNumber, data.Flags & CopiedFlags, data.Attributes,
            data.Size, data.ModifiedTicks, Writer.Block.FileSequenceAt(recordNumber));
        var refusal = Writer.TryAddLinkRow(recordNumber, entry.FileName, in columns, out var row);
        if (refusal != WriteRefusal.None)
        {
            return new NameChange(null, refusal);
        }

        Report(batch, FileChangeKind.Created, row, SiteOf(batch, row), entry);
        return new NameChange(row);
    }

    /// <summary>A row of the file whose data a new name can copy: a live one, else a delete-pending one.</summary>
    bool TryFindRowToCopy(uint recordNumber, out uint source)
    {
        uint? pending = null;
        foreach (var row in RowsOf(recordNumber))
        {
            if (FileRow.IsLiveFlags(Writer.ReadRowFlags(row)))
            {
                source = row;
                return true;
            }

            pending ??= row;
        }

        source = pending.GetValueOrDefault();
        return pending.HasValue;
    }

    /// <summary>The file's rows that are not deleted, record row first. The list is reused, so one walk at a time reads it.</summary>
    List<uint> RowsOf(uint recordNumber)
    {
        _fileRows.Clear();
        if ((Writer.ReadRowFlags(recordNumber) & (RowFlags.InUse | RowFlags.Tombstone)) == RowFlags.InUse)
        {
            _fileRows.Add(recordNumber);
        }

        Writer.CollectLinkRows(recordNumber, _fileRows);
        return _fileRows;
    }

    ChangeSite SiteOf(BatchProgress batch, uint row) =>
        IndexNavigation.BuildChangeSite(Written(batch.RootBlock), row);

    void Report(BatchProgress batch, FileChangeKind kind, uint row, ChangeSite site, UsnJournalEntry entry,
        string? previousPath = null) =>
        batch.Changes.Add(new FileChange(kind, FileEntry.CreateForChange(Written(batch.RootBlock), row), site,
            entry.TimestampUtc, previousPath));
}
