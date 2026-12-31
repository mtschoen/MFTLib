namespace MFTLib.Tests.TestSupport;

/// <summary>The file a journal record is about: its MFT record number and sequence number.</summary>
readonly record struct JournalFileReference(ulong RecordNumber, ushort SequenceNumber);

/// <summary>One name of a file in one directory, as a journal record carries it.</summary>
readonly record struct JournalLink(ulong ParentRecordNumber, string Name);

/// <summary>
///     The record sequences NTFS was observed to write for name operations (issue 1823, "Evidence: what the journal
///     records"), in the form the journal mutator consumes. Records an operation writes before its close may carry
///     further reasons on a real volume (data writes during a create, say); only the name records are here.
///     <para>
///         Verified for every sequence, by an unelevated journal read: the reasons, the parent of each record and the
///         order of the records.
///     </para>
///     <para>
///         Verified by the elevated probe of issue 1823 (C:, 2026-12-31): the names of a link added, a link removed
///         (also under another case and by its 8.3 name, where the stored spelling is recorded), one name added and
///         removed, a case-only rename, a move, a rename onto another link of the file and the removal of the last link.
///     </para>
///     <para>
///         Inferred: the names of a removal while a handle is held and of a link replaced by another file. No sequence
///         for a held-handle removal of a file's last link was observed.
///     </para>
///     Every record carries the same USN; a test about journal positions numbers them (<see cref="LinkJournal.Number" />).
/// </summary>
static class ObservedJournalSequences
{
    static readonly DateTime Moment = new(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>A file is created. Verified: create record, then close.</summary>
    public static UsnJournalEntry[] Create(JournalFileReference file, JournalLink link) =>
    [
        Record(file, link, UsnReason.FileCreate),
        Record(file, link, UsnReason.FileCreate | UsnReason.Close)
    ];

    /// <summary>A rename of one link. Verified: old name under the old parent, new name under the new one, close.</summary>
    public static UsnJournalEntry[] Rename(JournalFileReference file, JournalLink before, JournalLink after) =>
    [
        Record(file, before, UsnReason.RenameOldName),
        Record(file, after, UsnReason.RenameNewName),
        Record(file, after, UsnReason.RenameNewName | UsnReason.Close)
    ];

    /// <summary>A move to another directory: the records of a rename, with two parents. Verified.</summary>
    public static UsnJournalEntry[] Move(JournalFileReference file, JournalLink before, ulong toParentRecordNumber) =>
        Rename(file, before, before with { ParentRecordNumber = toParentRecordNumber });

    /// <summary>A rename that changes only the case. Verified: an ordinary rename pair.</summary>
    public static UsnJournalEntry[] CaseOnlyRename(JournalFileReference file, JournalLink before, string newSpelling) =>
        Rename(file, before, before with { Name = newSpelling });

    /// <summary>
    ///     A rename of one link onto another link of the same file. Verified: the rename pair only, with no hard-link
    ///     record for the name that disappears.
    /// </summary>
    public static UsnJournalEntry[] RenameOntoLinkOfSameFile(JournalFileReference file, JournalLink before,
        JournalLink target) => Rename(file, before, target);

    /// <summary>A link is added. Verified: one record with the new link's parent and name.</summary>
    public static UsnJournalEntry[] AddHardLink(JournalFileReference file, JournalLink added) =>
        [Record(file, added, UsnReason.HardLinkChange | UsnReason.Close)];

    /// <summary>
    ///     A link that is not the last is removed. Verified: one record with the removed link's parent and stored name, which
    ///     no flag tells apart from an add.
    /// </summary>
    public static UsnJournalEntry[] RemoveHardLink(JournalFileReference file, JournalLink removed) =>
        [Record(file, removed, UsnReason.HardLinkChange | UsnReason.Close)];

    /// <summary>One name is added and removed again. Verified: two records, not coalesced.</summary>
    public static UsnJournalEntry[] AddThenRemoveHardLink(JournalFileReference file, JournalLink link) =>
        [.. AddHardLink(file, link), .. RemoveHardLink(file, link)];

    /// <summary>
    ///     A link that is not the last is removed while a handle opened through it is held: a rename pair into
    ///     <c>$Extend\$Deleted</c>, then one record when the handle closes. Verified, except the names.
    /// </summary>
    public static UsnJournalEntry[] RemoveHardLinkWhileHeld(JournalFileReference file, JournalLink removed,
        JournalLink pendingDeletion) =>
    [
        Record(file, removed, UsnReason.RenameOldName),
        Record(file, pendingDeletion, UsnReason.RenameNewName),
        Record(file, pendingDeletion, UsnReason.RenameNewName | UsnReason.HardLinkChange | UsnReason.Close)
    ];

    /// <summary>
    ///     Another file is renamed over a link. Verified: a hard-link record for the file that loses the link, then the
    ///     rename of the file that takes the name. Inferred: the hard-link record's name.
    /// </summary>
    public static UsnJournalEntry[] ReplaceLinkByRename(JournalFileReference replaced, JournalLink link,
        JournalFileReference replacement, JournalLink replacementBefore) =>
        [.. RemoveHardLink(replaced, link), .. Rename(replacement, replacementBefore, link)];

    /// <summary>
    ///     Another file takes a link's name by adding a link of its own. Verified: a hard-link record for each file.
    ///     Inferred: their names.
    /// </summary>
    public static UsnJournalEntry[] ReplaceLinkByHardLink(JournalFileReference replaced, JournalLink link,
        JournalFileReference replacement) =>
        [.. RemoveHardLink(replaced, link), .. AddHardLink(replacement, link)];

    /// <summary>The last link is removed. Verified: one delete record, with no hard-link reason.</summary>
    public static UsnJournalEntry[] RemoveLastLink(JournalFileReference file, JournalLink link) =>
        [Record(file, link, UsnReason.FileDelete | UsnReason.Close)];

    static UsnJournalEntry Record(JournalFileReference file, JournalLink link, UsnReason reason) =>
        JournalEntries.Create(file.RecordNumber, 1000, link.Name, reason, FileAttributes.Archive,
            link.ParentRecordNumber, file.SequenceNumber, Moment);
}
