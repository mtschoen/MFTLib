using MFTLibTestExtensions;

namespace MFTLib.Tests.TestSupport;

/// <summary>The terse form most tests want: a journal entry under the root directory.</summary>
static class JournalEntries
{
    const ulong RootRecordNumber = 5;

    public static UsnJournalEntry Create(
        ulong recordNumber,
        long usn,
        string fileName,
        UsnReason reason = UsnReason.Close,
        FileAttributes fileAttributes = FileAttributes.Normal,
        ulong parentRecordNumber = RootRecordNumber,
        ushort sequenceNumber = 0,
        DateTime? timestampUtc = null)
    {
        return UsnJournalEntry.Create(new UsnJournalEntryOptions
        {
            RecordNumber = recordNumber,
            ParentRecordNumber = parentRecordNumber,
            SequenceNumber = sequenceNumber,
            Usn = usn,
            TimestampUtc = timestampUtc ?? DateTime.UnixEpoch,
            FileName = fileName,
            Reason = reason,
            FileAttributes = fileAttributes
        });
    }

    /// <summary>The same entry as a public synthetic record, for the test package's scripted watches and volumes.</summary>
    public static SyntheticJournalRecord CreateSynthetic(
        ulong recordNumber,
        long usn,
        string fileName,
        SyntheticJournalReason reason = SyntheticJournalReason.Close,
        FileAttributes fileAttributes = FileAttributes.Normal)
    {
        return new SyntheticJournalRecord
        {
            RecordNumber = recordNumber,
            ParentRecordNumber = RootRecordNumber,
            Usn = usn,
            FileName = fileName,
            Reason = reason,
            FileAttributes = fileAttributes
        };
    }
}
