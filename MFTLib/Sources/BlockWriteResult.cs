namespace MFTLib;

readonly record struct BlockWriteResult(
    long RowCount, long NamePoolUsedBytes, long SkippedRecordCount);
