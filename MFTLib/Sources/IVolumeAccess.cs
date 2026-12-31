using MFTLib.Index;

namespace MFTLib;

/// <summary>
/// Internal volume operations required by block production and the broker host.
/// Methods may throw, streams stay lazy, disposal terminates their volume lifetime,
/// the scan preserves the mutable allowance/options/cancellation token, and bounded
/// journal reads preserve their maximum-buffer-read contract.
/// </summary>
interface IVolumeAccess
{
    UsnJournalCursor QueryCursor(VolumeKey volume);

    /// <summary>
    ///     Opens the volume for a scan whose slices <see cref="MftBlockRowWriter" /> writes while it parses. The scan
    ///     starts when its slices are enumerated; disposing the source waits for it to end and closes the volume.
    ///     <paramref name="expectedVolumeSerial" /> is the full serial the block being written records; it is required
    ///     so that every scan checks it on the handle it parses, and a mismatch throws <see cref="IOException" />
    ///     before any row.
    /// </summary>
    IVolumeScan OpenVolumeScan(
        VolumeKey volume, ParseThreadAllowance parseThreads, BlockWriteReporting reporting,
        MftScanOptions scanOptions, ulong expectedVolumeSerial, CancellationToken cancellationToken);

    (UsnJournalEntry[] Entries, UsnJournalCursor Updated) ReadJournal(
        VolumeKey volume, UsnJournalCursor since, int maximumBufferReads);
    IAsyncEnumerable<(UsnJournalEntry[] Entries, UsnJournalCursor Cursor)> WatchVolume(
        VolumeKey volume, UsnJournalCursor since, ISourceOperationReporter operation,
        CancellationToken cancellationToken);
    NtfsVolumeInformation QueryVolumeInformation(VolumeKey volume);

    /// <summary>
    ///     Reads the resident <c>$DATA</c> of the requested records of the volume's MFT, which needs the same
    ///     access as a scan. Answers every request exactly once through <paramref name="sink" />, serially and in
    ///     unspecified order, on the calling thread; an exception the sink throws propagates. The volume is opened
    ///     for the call and closed before it returns.
    /// </summary>
    /// <param name="volume">The volume to read.</param>
    /// <param name="volumeSerial">
    ///     The full serial the scanned block records. The read is refused with <see cref="IOException" /> before any
    ///     answer when it is zero or differs from the serial of the opened volume.
    /// </param>
    /// <param name="requests">The requests, ascending by record number.</param>
    /// <param name="sink">Receives each answer.</param>
    /// <param name="cancellationToken">Stops the read with <see cref="OperationCanceledException" />.</param>
    void ReadInlineContent(VolumeKey volume, ulong volumeSerial, ReadOnlyMemory<MftRecordReadRequest> requests,
        MftRecordReadSink sink, CancellationToken cancellationToken);

    UsnJournalGrowthResult GrowUsnJournal(
        VolumeKey volume,
        long maximumSize,
        long allocationDelta,
        bool allowAboveMaximumRecommendedSize);
}

/// <summary>Queries the volume of a finished parse while its scan handle is still open.</summary>
interface IVolumeScan : IMftSliceSource
{
    FileLayoutResult QueryLinks(ulong fileReference, CancellationToken cancellationToken);
}
