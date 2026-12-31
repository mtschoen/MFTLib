using System.Runtime.CompilerServices;
using MFTLib.Index;

namespace MFTLib;

/// <summary>The production volume operations: the native scan, journal and volume calls a broker host and a direct producer share.</summary>
sealed class LiveVolumeAccess : IVolumeAccess
{
    internal static LiveVolumeAccess Instance { get; } = new();
    LiveVolumeAccess() { }

    // Opens the volume and prepares its streaming parse for the block writer, without resolving paths. The scan's
    // allowance and token reach the native parse, so a rebalance takes effect at its next chunk and a closed pipe
    // stops it. The returned source owns the volume. The full serial of the scan handle must equal the one the block
    // records, so the block's header serial proves which volume its rows came from.
    public IMftSliceSource OpenVolumeScan(VolumeKey volume, ParseThreadAllowance parseThreads,
        BlockWriteReporting reporting, MftScanOptions scanOptions, ulong expectedVolumeSerial,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        reporting.Operation?.WaitingOnVolume();
        var bytesPerFileRecordSegment = QueryVolumeInformation(volume).BytesPerFileRecordSegment;
        // aislop-ignore-next-line dotnet/IDISP001 -- ownership moves to the returned stream, which closes it once the parse has returned
        var mftVolume = MftVolume.Open(volume, MftVolume.HostScanChunkRecords(bytesPerFileRecordSegment));
        try
        {
            if (OperatingSystem.IsWindows())
            {
                RequireVolumeSerial(mftVolume, volume, expectedVolumeSerial);
            }
            reporting.Operation?.Processing("MFT parse");
            var mftProgress = MftBlockProgressAdapter.CreateParse(reporting.Progress, reporting.Operation);
            return mftVolume.OpenSliceStream(mftProgress, parseThreads, scanOptions, cancellationToken);
        }
        catch
        {
            mftVolume.Dispose();
            throw;
        }
    }

    // Opens the volume, reads the resident content of the requested records through the native reader and closes
    // the volume. The reader is disposed before the volume it borrows. A block that records no serial cannot prove
    // which volume it was scanned from, so its read is refused before the volume is opened.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void ReadInlineContent(VolumeKey volume, ulong volumeSerial,
        ReadOnlyMemory<MftRecordReadRequest> requests, MftRecordReadSink sink, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (volumeSerial == 0)
        {
            throw new IOException(
                $"The block of volume {volume} records no volume serial, so the volume cannot be confirmed as the one scanned.");
        }

        using var mftVolume = MftVolume.Open(volume);
        RequireVolumeSerial(mftVolume, volume, volumeSerial);
        using var reader = mftVolume.OpenMftRecordReader();
        reader.ReadContent(requests.Span, sink, cancellationToken);
    }

    // No serial is checked: the caller asks about files the same volume's journal just reported.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public IFileNameLookup OpenFileNameLookup(VolumeKey volume, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new VolumeFileNameLookup(volume);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    sealed class VolumeFileNameLookup(VolumeKey volume) : IFileNameLookup
    {
        readonly MftVolume _volume = MftVolume.Open(volume);

        public void Read(ReadOnlyMemory<MftRecordReadRequest> requests, MftRecordReadSink sink,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // NTFS answers with its current copy of each record, so one handle stays right for a whole watch. A raw read
            // would see only what is on disk: the old name of a file just relinked. The record count is a snapshot, so
            // each batch opens a reader.
            using var reader = _volume.OpenMountedRecordReader();
            reader.ReadFileNames(requests.Span, sink, cancellationToken);
        }

        public void Dispose() => _volume.Dispose();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void RequireVolumeSerial(MftVolume opened, VolumeKey volume, ulong expected)
    {
        if (opened.QueryVolumeInformation().VolumeSerialNumber != expected)
        {
            throw new IOException($"Volume {volume} does not have the expected serial.");
        }
    }

    // Open the volume, stream cursor-tagged batches until cancelled, and dispose the volume when
    // the watch ends. The native read blocks until the journal changes, so the source reports
    // waiting on the volume before each read and processing once a batch arrives.
    public async IAsyncEnumerable<(UsnJournalEntry[] Entries, UsnJournalCursor Cursor)> WatchVolume(
        VolumeKey volume, UsnJournalCursor since, ISourceOperationReporter operation,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        operation.WaitingOnVolume();
        using var mftVolume = MftVolume.Open(volume);
        var batches = mftVolume.Journal.WatchUsnJournal(since, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                operation.WaitingOnVolume();
                if (!await batches.MoveNextAsync().ConfigureAwait(false))
                {
                    yield break;
                }

                operation.Processing("journal batch");
                yield return batches.Current;
            }
        }
        finally
        {
            await batches.DisposeAsync().ConfigureAwait(false);
        }
    }

    public UsnJournalGrowthResult GrowUsnJournal(
        VolumeKey volume,
        long maximumSize,
        long allocationDelta,
        bool allowAboveMaximumRecommendedSize)
    {
        using var mftVolume = MftVolume.Open(volume);
        return mftVolume.Journal.GrowUsnJournal(maximumSize, allocationDelta, allowAboveMaximumRecommendedSize);
    }

    public UsnJournalCursor QueryCursor(VolumeKey volume)
    {
        using var mftVolume = MftVolume.Open(volume);
        return mftVolume.Journal.QueryUsnJournalCursor();
    }

    // The internal overload carries the platform refusal, so a broker built for this cross-platform
    // library throws a clear PlatformNotSupportedException on a non-Windows host instead of failing to
    // compile there.
    public NtfsVolumeInformation QueryVolumeInformation(VolumeKey volume)
    {
        return NtfsVolumeInformation.Query(volume, OperatingSystem.IsWindows());
    }

    public (UsnJournalEntry[] Entries, UsnJournalCursor Updated) ReadJournal(VolumeKey volume, UsnJournalCursor since,
        int maximumBufferReads)
    {
        using var mftVolume = MftVolume.Open(volume);
        return mftVolume.Journal.ReadUsnJournalBounded(since, maximumBufferReads);
    }
}
