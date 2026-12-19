using MFTLib;
using MFTLib.Index;

namespace MFTLibTestExtensions;

/// <summary>
///     Streams one volume's MFT records in bounded batches for the packed block output path.
///     <paramref name="parseThreads" /> is the scan's share of the host's parse threads, which the
///     host rewrites while the scan runs; <paramref name="reporting" /> carries the scan's progress and tells
///     the host's watchdog what the source is doing. <paramref name="scanOptions" /> carries the scan-wide choices a
///     source honors; a source yields freed records, with <see cref="MftRecord.InUse" /> false, only when
///     it sets <see cref="MftScanOptions.IncludeFreed" />. <paramref name="recordsOmitted" /> is told, before
///     the first batch, how many records the source left out because it could not trust them, so the
///     block write counts them with the records it skips.
/// </summary>
delegate IEnumerable<IReadOnlyList<MftRecord>> MftRecordBatchSource(VolumeKey volume,
    ParseThreadAllowance parseThreads, BlockWriteReporting reporting, MftScanOptions scanOptions,
    Action<long> recordsOmitted, CancellationToken cancellationToken);
