using System.Runtime.InteropServices;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     P/Invoke bindings owned by MFTLib.Tests for native test hooks, fixture generation,
///     and raw-handle parser coverage. Failure-injection and fixture exports are test-only
///     and unsupported; raw parser bindings exercise production exports.
/// </summary>
static partial class NativeTestHooks
{
    const string LibraryName = "MFTLibNative";

    [DllImport(LibraryName, EntryPoint = "GenerateFixtureMftUtf8", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool NativeGenerateFixtureMftUtf8(byte[] filePathUtf8);

    [DllImport(LibraryName, EntryPoint = "GenerateSyntheticMftBuffer", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool NativeGenerateSyntheticMftBuffer(byte[]? buffer, ulong recordCount, uint recordSize,
        in MFTLib.NativeInterop.MFTLibNative.MftSyntheticNativeOptions options);

    internal static byte[] GenerateSyntheticMftBytes(ulong recordCount, uint recordSize = 1024,
        MftSyntheticOptions options = default)
    {
        var nativeOptions = options.ToNative();
        var buffer = new byte[checked((int)(recordCount * recordSize))];
        if (!NativeGenerateSyntheticMftBuffer(buffer, recordCount, recordSize, in nativeOptions))
        {
            throw new InvalidOperationException("Failed to generate synthetic MFT buffer.");
        }

        return buffer;
    }

    // Native test-only exports (MFTLibNative/core/test_hooks.cpp): failure injection and observation.
    [DllImport(LibraryName, EntryPoint = "SetMaxThreads", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetMaxThreads(uint maxThreads);

    internal const int DumpInputException = -8;
    internal const int InlineReaderException = -9;
    internal const int InlineReadException = -10;
    internal const int FileAllocationFailure = -11;

    // Positive values fail the Nth allocation. Exception modes are consumed once:
    // -1 parse allocation, -2 third thread start, -3 USN result allocation,
    // -4 parse worker, -5 I/O worker, -6 USN processing allocation, -7 dump part allocation.
    [DllImport(LibraryName, EntryPoint = "SetAllocFailCountdown", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetAllocFailCountdown(int countdown);

    [DllImport(LibraryName, EntryPoint = "SetReadFailCountdown", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetReadFailCountdown(int countdown);

    // Fails read N since this call (1-based, up to 64) when bit N-1 of mask is set; zero disarms.
    [DllImport(LibraryName, EntryPoint = "SetReadFailMask", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetReadFailMask(ulong mask);

    [DllImport(LibraryName, EntryPoint = "SetFailFileSize", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetFailFileSize(int fail);

    [DllImport(LibraryName, EntryPoint = "SetFailPlatformRead", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetFailPlatformRead(int countdown);

    [DllImport(LibraryName, EntryPoint = "SetFailPlatformWrite", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetFailPlatformWrite(int fail);

    [DllImport(LibraryName, EntryPoint = "TransferPlatformBytesForTest", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I8)]
    internal static extern long NativeTransferPlatformBytes(IntPtr handle, byte[] buffer, nuint count,
        [MarshalAs(UnmanagedType.I1)] bool write);

    // POSIX only: what the platform positioned read and write system calls return (InterruptedIoMode in
    // MFTLibNative/internal.h). The count is the EINTR failures or the first-read byte limit.
    internal enum InterruptedIoMode
    {
        Off = 0,
        InterruptBeforeRealResult = 1,
        ZeroWithStaleInterrupt = 2,
        GenuineError = 3,
        FirstReadShort = 4
    }

    [DllImport(LibraryName, EntryPoint = "SetInterruptedIo", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetInterruptedIo(InterruptedIoMode mode, int interruptionCount);

    // How many positioned reads and writes consulted the hook since NativeSetInterruptedIo.
    [DllImport(LibraryName, EntryPoint = "GetInterruptedIoCalls", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int NativeGetInterruptedIoCalls();

    [DllImport(LibraryName, EntryPoint = "SetVolumeRecordSizeOverride", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetVolumeRecordSizeOverride(uint recordSize);

    // Arms (nonzero) or disarms the run-lookup probe count; NativeResetTestState disarms it.
    [DllImport(LibraryName, EntryPoint = "SetInlineSegmentProbeCounting", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetInlineSegmentProbeCounting(int counting);

    // How many $MFT runs inline content run lookups examined while counting was armed, since the last
    // NativeResetTestState.
    [DllImport(LibraryName, EntryPoint = "GetInlineSegmentProbes", CallingConvention = CallingConvention.Cdecl)]
    internal static extern ulong NativeGetInlineSegmentProbes();

    // Makes sectorBytes the offset and length alignment and memoryBytes the destination address alignment (both
    // powers of two) of raw volumes opened after this call, and fails every volume read that breaks either; a zero
    // sectorBytes disarms.
    [DllImport(LibraryName, EntryPoint = "SetVolumeAlignmentOverride", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetVolumeAlignmentOverride(uint sectorBytes, uint memoryBytes);

    // Serves every volume read of handle from the size bytes at image, which must stay pinned until a call with a
    // null handle (or NativeResetTestState) disarms it; the volume parser then takes the record size from the image's
    // boot sector unless NativeSetVolumeRecordSizeOverride is armed. OpenMemoryVolume owns the arming.
    [DllImport(LibraryName, EntryPoint = "SetVolumeMemorySource", CallingConvention = CallingConvention.Cdecl)]
    static extern void NativeSetVolumeMemorySource(IntPtr handle, IntPtr image, ulong size);

    // Answers the $MFT valid data length a mounted volume reports, once per layout read; null (or NativeResetTestState)
    // disarms. The caller keeps the delegate alive while it is armed.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate ulong MountedValidDataLengthSource();

    [DllImport(LibraryName, EntryPoint = "SetMountedValidDataLengthSource", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetMountedValidDataLengthSource(MountedValidDataLengthSource? source);

    // Answers the scan's file layout query in place of the volume, returning zero or the error the call
    // fails with; null (or NativeResetTestState) disarms. MountedMftFake owns the arming and keeps the delegate alive.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate uint FileRecordControlSource(uint controlCode, IntPtr input, uint inputSize, IntPtr output,
        uint outputSize, out uint returned);

    [DllImport(LibraryName, EntryPoint = "SetFileRecordControlSource", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetFileRecordControlSource(FileRecordControlSource? source);

    // How many volume reads went through the native bounce buffer since the last NativeResetTestState.
    [DllImport(LibraryName, EntryPoint = "GetBouncedVolumeReads", CallingConvention = CallingConvention.Cdecl)]
    internal static extern ulong NativeGetBouncedVolumeReads();

    [DllImport(LibraryName, EntryPoint = "SetUsnIoFailError", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetUsnIoFailError(uint error, int countdown);

    [DllImport(LibraryName, EntryPoint = "SetUsnIoSuccess", CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe void NativeSetUsnIoSuccess(byte* data, uint size, IntPtr observedRequest = default);

    [DllImport(LibraryName, EntryPoint = "SetUsnOverlappedAbort", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetUsnOverlappedAbort();

    [DllImport(LibraryName, EntryPoint = "SetUsnWatchPipe", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetUsnWatchPipe(SafeHandle handle, SafeHandle beforeIssue,
        SafeHandle continueIssue, SafeHandle issued, SafeHandle cancelAttempted, int gateReadNumber);

    // Whether the most recent cancel of the watch pipe found a pending read to cancel (1) or not (0).
    [DllImport(LibraryName, EntryPoint = "GetUsnWatchCancelFoundRequest", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int NativeGetUsnWatchCancelFoundRequest();

    // Copies the cancels (1) and result frees (2) logged while the watch pipe is armed, in call order.
    [DllImport(LibraryName, EntryPoint = "GetUsnCallLog", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int NativeGetUsnCallLog([Out] int[] calls, int capacity);

    [DllImport(LibraryName, EntryPoint = "SetCancelCheckCountdown", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetCancelCheckCountdown(int countdown);

    [DllImport(LibraryName, EntryPoint = "GetNativeHardwareThreadCount", CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint NativeGetNativeHardwareThreadCount();

    [DllImport(LibraryName, EntryPoint = "GetChunkThreadCounts", CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe uint NativeGetChunkThreadCounts(uint* counts, uint capacity);

    [DllImport(LibraryName, EntryPoint = "ResetTestState", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeResetTestState();

    [DllImport(LibraryName, EntryPoint = "ParseMftRecordsWithProgress", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr NativeParseMftRecordsWithProgressRaw(IntPtr volumeHandle, uint includeFreed,
        uint bufferSizeRecords, IntPtr control, IntPtr callback, IntPtr callbackContext);

    // The dump input exports with raw pointers, for calls the typed bindings cannot express:
    // no info block, no input, and a zero buffer size.
    [DllImport(LibraryName, EntryPoint = "OpenMftDumpInput", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr NativeOpenMftDumpInputRaw(byte[] filePathUtf8, IntPtr info);

    [DllImport(LibraryName, EntryPoint = "ParseMftDumpInput", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr NativeParseMftDumpInputRaw(IntPtr input, uint bufferSizeRecords, IntPtr control,
        IntPtr callback, IntPtr callbackContext);

    [DllImport(LibraryName, EntryPoint = "ParseMftDumpInputStreaming", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr NativeParseMftDumpInputStreamingRaw(IntPtr input, uint bufferSizeRecords,
        IntPtr control, IntPtr callback, IntPtr callbackContext, IntPtr sink);

    [DllImport(LibraryName, EntryPoint = "OpenMftDumpInlineReader", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr NativeOpenMftDumpInlineReaderRaw(IntPtr input, IntPtr info);

    [DllImport(LibraryName, EntryPoint = "OpenMftInlineReader", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr NativeOpenMftInlineReaderRaw(IntPtr volumeHandle, IntPtr info);

    [DllImport(LibraryName, EntryPoint = "OpenMftFileRecordReader", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr NativeOpenMftFileRecordReaderRaw(IntPtr volumeHandle, IntPtr info);

    [DllImport(LibraryName, EntryPoint = "ReadMftInlineContent", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeReadMftInlineContentRaw(IntPtr reader, IntPtr request, IntPtr result);

    // Parse entry that takes a raw IntPtr handle and no progress control (for testing with invalid handles)
    static IntPtr NativeParseMFTRecordsRaw(IntPtr volumeHandle, uint bufferSizeRecords)
    {
        return NativeParseMftRecordsWithProgressRaw(volumeHandle, 0, bufferSizeRecords, IntPtr.Zero, IntPtr.Zero,
            IntPtr.Zero);
    }
}
