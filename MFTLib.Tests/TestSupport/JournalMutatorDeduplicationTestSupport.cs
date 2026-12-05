namespace MFTLib.Tests.TestSupport;

static class JournalMutatorDeduplicationTestSupport
{
    public static UsnJournalEntry CreateEntry(ulong recordNumber, ulong parentRecordNumber, string fileName,
        UsnReason reason, DateTime timestamp, ushort sequenceNumber = 0,
        FileAttributes fileAttributes = FileAttributes.Archive)
    {
        return JournalEntries.Create(recordNumber, 1000, fileName, reason, fileAttributes, parentRecordNumber,
            sequenceNumber, timestamp);
    }
}
