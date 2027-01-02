using MFTLib.Index;
using MFTLib.NativeInterop;
using Microsoft.Win32.SafeHandles;

namespace MFTLib;

/// <summary>
///     Controls hard-link generation and seeding for <see cref="MftVolume.GenerateSyntheticMFT" />.
///     All option combinations (including default seed 0, zero links) use the same seeded layout.
/// </summary>
/// <param name="LinkedFileShare">Share of generated files in [0, 1] that receive extra names.</param>
/// <param name="ExtraNamesPerLinkedFile">Extra non-DOS names per linked file in [0, 1023] (up to 1,024 total names).</param>
/// <param name="Seed">Deterministic seed; all seeds (including 0) use the same seeded generator layout.</param>
readonly record struct MftSyntheticOptions(
    double LinkedFileShare = 0.0,
    uint ExtraNamesPerLinkedFile = 0,
    ulong Seed = 0)
{
    internal const uint MaximumExtraNamesPerLinkedFile = 1023;
    internal const uint PartsPerMillionScale = 1_000_000;

    void Validate()
    {
        if (!double.IsFinite(LinkedFileShare) || LinkedFileShare is < 0.0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(LinkedFileShare), LinkedFileShare,
                "Linked file share must be a finite value between 0 and 1.");
        }

        if (ExtraNamesPerLinkedFile > MaximumExtraNamesPerLinkedFile)
        {
            throw new ArgumentOutOfRangeException(nameof(ExtraNamesPerLinkedFile), ExtraNamesPerLinkedFile,
                $"Extra names per linked file must be at most {MaximumExtraNamesPerLinkedFile}.");
        }

        if ((LinkedFileShare > 0.0) != (ExtraNamesPerLinkedFile > 0))
        {
            throw new ArgumentException(
                "LinkedFileShare and ExtraNamesPerLinkedFile must either both be zero or both be positive.");
        }
    }

    internal MFTLibNative.MftSyntheticNativeOptions ToNative()
    {
        Validate();
        return new MFTLibNative.MftSyntheticNativeOptions(Seed, LinkedFileShare <= 0.0
            ? 0u
            : Math.Clamp((uint)Math.Round(LinkedFileShare * PartsPerMillionScale, MidpointRounding.AwayFromZero), 1u,
                PartsPerMillionScale), ExtraNamesPerLinkedFile);
    }
}

/// <summary>
///     Optional execution controls for <see cref="MftDumpInput.Parse" />: progress reporting, thread
///     allowance, chunk buffer size, and cancellation.
/// </summary>
/// <param name="Progress">Receives one sample per native progress callback.</param>
/// <param name="ParseThreads">The thread count the parse reads at every chunk; null uses every processor.</param>
/// <param name="BufferSizeRecords">Records the native parser reads per chunk; zero reads one host chunk.</param>
/// <param name="CancellationToken">Stops the native parse; a stopped parse throws <see cref="OperationCanceledException" />.</param>
readonly record struct MftFileScanOptions(
    IProgress<MftScanProgress>? Progress = null,
    ParseThreadAllowance? ParseThreads = null,
    uint BufferSizeRecords = 0,
    CancellationToken CancellationToken = default);

/// <summary>
///     A raw read handle on one NTFS volume. Opening needs the Administrator role because it
///     opens the volume device itself. Dispose releases the handle. The scan members here parse
///     the MFT natively; USN journal operations are provided by <see cref="Journal" />.
/// </summary>
sealed class MftVolume : IDisposable
{
    /// <summary>The records the native parser reads per chunk when the caller names no buffer size: 262144.</summary>
    internal const uint DefaultBufferSizeRecords = 262144;

    /// <summary>The MFT bytes a host scan reads per chunk, so a progress callback lands at least this often.</summary>
    internal const long HostScanChunkBytes = 64L * 1024 * 1024;

    /// <summary>The records per chunk that read <see cref="HostScanChunkBytes" /> of MFT.</summary>
    internal static uint HostScanChunkRecords(long bytesPerFileRecordSegment)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesPerFileRecordSegment);
        return (uint)Math.Max(1, HostScanChunkBytes / bytesPerFileRecordSegment);
    }

    readonly uint _bufferSizeRecords;
    readonly SafeFileHandle _volumeHandle;
    MftFileLayout? _layout;

    internal FileLayoutResult QueryLinks(ulong reference, CancellationToken cancellationToken) =>
        (_layout ??= new MftFileLayout(_volumeHandle)).Query(reference, cancellationToken);
    bool _disposed;

    internal UsnJournalVolume Journal { get; }

    MftVolume(SafeFileHandle volumeHandle, VolumeKey volume, uint bufferSizeRecords)
    {
        _volumeHandle = volumeHandle;
        _bufferSizeRecords = bufferSizeRecords;
        Journal = new UsnJournalVolume(volumeHandle, volume);
    }

    /// <summary>Closes the volume handle. Safe to call more than once.</summary>
    internal void Dispose()
    {
        if (!_disposed)
        {
            _volumeHandle.Dispose();
            _disposed = true;
        }
    }

    void IDisposable.Dispose() => Dispose();

    /// <summary>Opens a volume for reading.</summary>
    /// <param name="volume">The root to open.</param>
    /// <param name="bufferSizeRecords">Records the native parser reads per chunk; also the unit at which cancellation is observed.</param>
    /// <returns>The open volume, which the caller disposes.</returns>
    /// <exception cref="ArgumentException"><paramref name="volume" /> is invalid.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferSizeRecords" /> is zero.</exception>
    /// <exception cref="IOException">The volume could not be opened, for example without elevation.</exception>
    internal static MftVolume Open(VolumeKey volume, uint bufferSizeRecords = DefaultBufferSizeRecords)
    {
        ArgumentOutOfRangeException.ThrowIfZero(bufferSizeRecords);
        var volumePath = MFTUtilities.GetVolumePath(volume);
        var handle = FileUtilities.Hooks._getVolumeHandle(volumePath);

        return new MftVolume(handle, volume, bufferSizeRecords);
    }

    /// <summary>
    ///     Parses every allocated base record of the volume, then yields them in batches of at most
    ///     <paramref name="batchSize" />. The records are materialized; the native result is freed when the
    ///     enumeration ends or is disposed.
    /// </summary>
    /// <param name="batchSize">The maximum number of records per batch.</param>
    /// <param name="progress">
    ///     Receives one <see cref="MftScanProgress" /> sample per native progress callback.
    ///     <see cref="IProgress{T}.Report" /> is invoked synchronously on the parse thread after each
    ///     chunk, not after the parse completes, so implementations must be cheap and must not throw:
    ///     any exception raised while constructing a sample or reporting it is swallowed here to
    ///     preserve the never-throw-across-the-unmanaged-boundary guarantee, and that sample is
    ///     simply dropped.
    /// </param>
    /// <param name="parseThreads">
    ///     The thread count the parse reads at every chunk; null uses every processor. The allowance
    ///     attaches to this parse until it returns, and one allowance serves one running parse at a time.
    /// </param>
    /// <param name="cancellationToken">
    ///     Stops the native parse between chunks and between 4096-record sub-slices; a stopped parse
    ///     throws <see cref="OperationCanceledException" />. The token is also checked before each batch is yielded.
    /// </param>
    /// <param name="options">
    ///     Whether the parse also returns the base records NTFS has freed, with <see cref="MftRecord.InUse" /> false;
    ///     null returns allocated records only.
    /// </param>
    /// <param name="recordsOmitted">
    ///     Told, once the parse ends and before the first batch, how many allocated records the scan passed over
    ///     because it could not decode them: a signature other than FILE, an invalid fixup, or a
    ///     malformed attribute.
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     <paramref name="parseThreads" /> is attached to another parse that is still running. The
    ///     parse starts on the first enumeration, so that is when this is thrown.
    /// </exception>
    /// <exception cref="ObjectDisposedException">This volume has been disposed.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="batchSize" /> is not positive.</exception>
    internal IEnumerable<MftRecord[]> ReadRecordBatches(int batchSize, IProgress<MftScanProgress>? progress,
        ParseThreadAllowance? parseThreads, CancellationToken cancellationToken, MftScanOptions? options = null,
        Action<long>? recordsOmitted = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        return ParseRecordBatches(batchSize, progress, parseThreads, options, recordsOmitted, cancellationToken);
    }

    IEnumerable<MftRecord[]> ParseRecordBatches(int batchSize, IProgress<MftScanProgress>? progress,
        ParseThreadAllowance? parseThreads, MftScanOptions? options, Action<long>? recordsOmitted,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        MFTLibNative.EnsureCompatibleNativeAbi();

        var includeFreed = options?.IncludeFreed ?? false;
        using var result = ParseToResult(
            (control, callback) => MFTLibNative.Hooks._parseMftRecordsWithProgress(
                _volumeHandle, includeFreed, _bufferSizeRecords, control, callback),
            "ParseMftRecordsWithProgress", progress, parseThreads, cancellationToken);
        recordsOmitted?.Invoke(checked((long)result.OmittedRecordCount));
        foreach (var batch in result.ReadBatches(batchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return batch;
        }
    }

    /// <summary>
    ///     A streaming parse of the volume's base records, which starts when its slices are enumerated. The stream
    ///     owns this volume and closes it once the parse has returned.
    /// </summary>
    /// <param name="progress">Receives native parse progress on the parse thread, under the contract of <see cref="ReadRecordBatches" />.</param>
    /// <param name="parseThreads">The thread count the parse reads at every chunk; null uses every processor.</param>
    /// <param name="options">Whether the parse also streams the base records NTFS has freed.</param>
    /// <param name="cancellationToken">Stops the native parse between chunks and between 4096-record sub-slices.</param>
    internal MftSliceStream OpenSliceStream(IProgress<MftScanProgress>? progress, ParseThreadAllowance? parseThreads,
        MftScanOptions options, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var includeFreed = options.IncludeFreed;
        return new MftSliceStream(
            new MftStreamingParse((control, callback, sink) => MFTLibNative.Hooks._parseMftRecordsStreaming(
                _volumeHandle, includeFreed, _bufferSizeRecords, control, callback, sink), "ParseMftRecordsStreaming"),
            progress, parseThreads, this, MftRowValidation.None, cancellationToken);
    }

    /// <summary>
    ///     Opens a native reader of specific MFT records on this volume. The reader borrows the volume handle, so
    ///     the caller disposes it before this volume.
    /// </summary>
    /// <exception cref="ObjectDisposedException">This volume has been disposed.</exception>
    /// <exception cref="IOException">The volume is not a readable NTFS volume; the message says why.</exception>
    internal NativeMftRecordReader OpenMftRecordReader()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return NativeMftRecordReader.Open(_volumeHandle);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal NtfsVolumeInformation QueryVolumeInformation()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return NtfsVolumeInformation.Query(_volumeHandle);
    }

    // The one place a native parse is assembled, for a volume or a dump alike: the
    // progress adapter, the control block and its allowance and cancellation hooks, the null
    // check and the result wrapper. Only the native call differs.
    internal static MftResult ParseToResult(
        Func<IntPtr, NativeProgressCallback, IntPtr> nativeParse, string nativeName,
        IProgress<MftScanProgress>? progress, ParseThreadAllowance? parseThreads, CancellationToken cancellationToken)
    {
        IntPtr resultPtr;
        using (var registration = new NativeProgressRegistration(progress))
        using (var control = new NativeParseControlScope(cancellationToken, parseThreads))
        {
            resultPtr = nativeParse(control.Address, registration.Callback);
        }

        if (resultPtr == IntPtr.Zero)
        {
            throw new InvalidOperationException($"{nativeName} returned null");
        }

        return new MftResult(resultPtr, cancellationToken);
    }

    const uint DefaultSyntheticRecordSize = 1024;

    internal static void GenerateSyntheticMFT(string filePath, ulong recordCount,
        uint bufferSizeRecords = DefaultBufferSizeRecords, uint recordSize = DefaultSyntheticRecordSize,
        MftSyntheticOptions options = default)
    {
        var nativeOptions = options.ToNative();
        if (!MFTLibNative.GenerateSyntheticMftSized(filePath, recordCount, bufferSizeRecords, recordSize,
                in nativeOptions))
        {
            throw new InvalidOperationException("Failed to generate synthetic MFT file");
        }
    }
}
