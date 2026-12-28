using MFTLib;
using MFTLib.Index;

namespace MFTLibTestExtensions;

sealed class ScriptedVolumeAccess : IVolumeAccess
{
    internal Func<VolumeKey, UsnJournalCursor> CursorQuery { get; init; } =
        _ => throw new NotSupportedException("Broker has no cursor source");
    internal MftRecordBatchSource RecordBatches { get; init; } = UnsupportedScan;
    internal Func<VolumeKey, UsnJournalCursor, int,
        (UsnJournalEntry[] Entries, UsnJournalCursor Updated)> JournalRead
    { get; init; } =
        (_, _, _) => throw new NotSupportedException("Broker has no scan source");
    internal Func<VolumeKey, UsnJournalCursor, ISourceOperationReporter, CancellationToken,
        IAsyncEnumerable<(UsnJournalEntry[] Entries, UsnJournalCursor Cursor)>> JournalWatch
    { get; init; } = UnsupportedWatch;
    internal Func<VolumeKey, NtfsVolumeInformation> VolumeInformation { get; init; } =
        _ => throw new NotSupportedException("Broker has no volume information source");
    internal Func<VolumeKey, long, long, bool, UsnJournalGrowthResult> JournalGrow { get; init; } = UnsupportedGrow;
    internal Action<VolumeKey, ulong, ReadOnlyMemory<MftRecordReadRequest>, MftRecordReadSink, CancellationToken>
        InlineContentRead
    { get; init; } = UnsupportedInlineContentRead;

    /// <summary>Answers a watch's file name lookups; by default every lookup throws, so its files read as unresolved.</summary>
    internal Action<VolumeKey, ReadOnlyMemory<MftRecordReadRequest>, MftRecordReadSink, CancellationToken> FileNameRead
    { get; init; } = UnsupportedFileNameRead;
    internal Func<VolumeKey, CancellationToken, IFileNameLookup>? FileNameLookup { get; init; }

    /// <summary>Runs as a scan opens, with the serial the caller asked to be checked; a throw refuses the scan as a serial mismatch would.</summary>
    internal Action<VolumeKey, ulong>? ScanOpened { get; init; }

    internal static void UnsupportedInlineContentRead(VolumeKey volume, ulong expectedVolumeSerial,
        ReadOnlyMemory<MftRecordReadRequest> requests, MftRecordReadSink sink, CancellationToken cancellationToken)
    {
        throw new NotSupportedException("Broker has no inline content source");
    }

    internal static void UnsupportedFileNameRead(VolumeKey volume, ReadOnlyMemory<MftRecordReadRequest> requests,
        MftRecordReadSink sink, CancellationToken cancellationToken)
    {
        throw new NotSupportedException("Broker has no file name source");
    }

    internal static IEnumerable<IReadOnlyList<MftRecord>> UnsupportedScan(
        VolumeKey volume, ParseThreadAllowance parseThreads, BlockWriteReporting reporting,
        MftScanOptions scanOptions, Action<long> recordsOmitted, CancellationToken cancellationToken)
    {
        throw new NotSupportedException("Broker has no scan source");
    }

    internal static IAsyncEnumerable<(UsnJournalEntry[] Entries, UsnJournalCursor Cursor)> UnsupportedWatch(
        VolumeKey volume, UsnJournalCursor since, ISourceOperationReporter operation,
        CancellationToken cancellationToken)
    {
        throw new NotSupportedException("Broker has no watch source");
    }

    internal static UsnJournalGrowthResult UnsupportedGrow(
        VolumeKey volume,
        long maximumSize,
        long allocationDelta,
        bool allowAboveMaximumRecommendedSize)
    {
        throw new NotSupportedException("Broker has no journal grow source");
    }

    public UsnJournalCursor QueryCursor(VolumeKey volume) => CursorQuery(volume);
    public IMftSliceSource OpenVolumeScan(
        VolumeKey volume, ParseThreadAllowance parseThreads, BlockWriteReporting reporting,
        MftScanOptions scanOptions, ulong expectedVolumeSerial, CancellationToken cancellationToken)
    {
        ScanOpened?.Invoke(volume, expectedVolumeSerial);
        return new MftRecordSliceSource(recordsOmitted =>
            RecordBatches(volume, parseThreads, reporting, scanOptions, recordsOmitted, cancellationToken));
    }
    public (UsnJournalEntry[] Entries, UsnJournalCursor Updated) ReadJournal(
        VolumeKey volume, UsnJournalCursor since, int maximumBufferReads) =>
        JournalRead(volume, since, maximumBufferReads);
    public IAsyncEnumerable<(UsnJournalEntry[] Entries, UsnJournalCursor Cursor)> WatchVolume(
        VolumeKey volume, UsnJournalCursor since, ISourceOperationReporter operation,
        CancellationToken cancellationToken) => JournalWatch(volume, since, operation, cancellationToken);
    public NtfsVolumeInformation QueryVolumeInformation(VolumeKey volume) => VolumeInformation(volume);
    public void ReadInlineContent(VolumeKey volume, ulong expectedVolumeSerial,
        ReadOnlyMemory<MftRecordReadRequest> requests, MftRecordReadSink sink, CancellationToken cancellationToken) =>
        InlineContentRead(volume, expectedVolumeSerial, requests, sink, cancellationToken);
    public IFileNameLookup OpenFileNameLookup(VolumeKey volume, CancellationToken cancellationToken) =>
        FileNameLookup?.Invoke(volume, cancellationToken) ?? new ScriptedFileNameLookup(this, volume);
    public UsnJournalGrowthResult GrowUsnJournal(
        VolumeKey volume,
        long maximumSize,
        long allocationDelta,
        bool allowAboveMaximumRecommendedSize) =>
        JournalGrow(volume, maximumSize, allocationDelta, allowAboveMaximumRecommendedSize);

    sealed class ScriptedFileNameLookup(ScriptedVolumeAccess source, VolumeKey volume) : IFileNameLookup
    {
        public void Read(ReadOnlyMemory<MftRecordReadRequest> requests, MftRecordReadSink sink,
            CancellationToken cancellationToken) => source.FileNameRead(volume, requests, sink, cancellationToken);

        public void Dispose() { }
    }
}
