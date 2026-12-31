using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace MFTLib.NativeInterop;

static partial class MFTLibNative
{
    // .NET's DllImport resolver adds the right platform suffix:
    //   Windows -> MFTLibNative.dll
    //   Linux   -> libMFTLibNative.so
    //   macOS   -> libMFTLibNative.dylib (tests and development only; the package ships none)
    const string LibraryName = "MFTLibNative";

    internal const uint ExpectedMftNativeAbiVersion = 21;
    internal const uint NativeCompactEntrySize = 52;
    internal const uint NativeCompactLinkSize = 30;

    internal static readonly NativeHooks Hooks = new();

    internal sealed class NativeHooks
    {
        internal Func<uint> _getMftNativeAbiVersion = NativeGetMftNativeAbiVersion;
        internal Func<SafeHandle, bool, uint, IntPtr, NativeProgressCallback, IntPtr>
            _parseMftRecordsWithProgress = NativeParseMftRecordsWithProgressDefault;
        internal Func<SafeHandle, bool, uint, IntPtr, NativeProgressCallback, IntPtr, IntPtr>
            _parseMftRecordsStreaming = NativeParseMftRecordsStreamingDefault;
        internal Action<IntPtr> _freeMftResult = NativeFreeMftResult;
        internal ReadInlineContentFunction _readMftInlineContent = NativeReadMftInlineContentDefault;

        internal void ResetToDefaults()
        {
            _readMftInlineContent = NativeReadMftInlineContentDefault;
            _getMftNativeAbiVersion = NativeGetMftNativeAbiVersion;
            _parseMftRecordsWithProgress = NativeParseMftRecordsWithProgressDefault;
            _parseMftRecordsStreaming = NativeParseMftRecordsStreamingDefault;
            _freeMftResult = NativeFreeMftResult;
        }
    }

    static IntPtr NativeParseMftRecordsWithProgressDefault(
        SafeHandle volumeHandle, bool includeFreed, uint bufferSizeRecords, IntPtr control,
        NativeProgressCallback progress)
    {
        return NativeParseMftRecordsWithProgress(volumeHandle, includeFreed ? 1u : 0u, bufferSizeRecords, control,
            progress.Function, progress.Context);
    }

    static IntPtr NativeParseMftRecordsStreamingDefault(
        SafeHandle volumeHandle, bool includeFreed, uint bufferSizeRecords, IntPtr control,
        NativeProgressCallback progress, IntPtr sink)
    {
        return NativeParseMftRecordsStreaming(volumeHandle, includeFreed ? 1u : 0u, bufferSizeRecords, control,
            progress.Function, progress.Context, sink);
    }

    internal static IntPtr ParseMftDumpInput(MftDumpInputHandle input, uint bufferSizeRecords, IntPtr control,
        NativeProgressCallback progress)
    {
        return NativeParseMftDumpInput(input, bufferSizeRecords, control, progress.Function, progress.Context);
    }

    internal static IntPtr ParseMftDumpInputStreaming(MftDumpInputHandle input, uint bufferSizeRecords, IntPtr control,
        NativeProgressCallback progress, IntPtr sink)
    {
        return NativeParseMftDumpInputStreaming(input, bufferSizeRecords, control, progress.Function,
            progress.Context, sink);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal readonly struct MftSyntheticNativeOptions(
        ulong seed,
        uint linkedFilePartsPerMillion,
        uint extraNamesPerLinkedFile)
    {
        internal readonly ulong Seed = seed;
        internal readonly uint LinkedFilePartsPerMillion = linkedFilePartsPerMillion;
        internal readonly uint ExtraNamesPerLinkedFile = extraNamesPerLinkedFile;
    }

    internal static bool GenerateSyntheticMftSized(string filePath, ulong recordCount, uint bufferSizeRecords,
        uint recordSize, in MftSyntheticNativeOptions options = default)
    {
        return NativeGenerateSyntheticMftSizedUtf8(NullTerminatedUtf8(filePath), recordCount, bufferSizeRecords,
            recordSize, in options);
    }

    // The UTF-8 exports read the path up to its first null byte.
    internal static byte[] NullTerminatedUtf8(string path)
    {
        return Encoding.UTF8.GetBytes(path + '\0');
    }

    // P/Invoke declarations.
    [LibraryImport(LibraryName, EntryPoint = "GetMftNativeAbiVersion")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial uint NativeGetMftNativeAbiVersion();

    [LibraryImport(LibraryName, EntryPoint = "ParseMftRecordsWithProgress")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial IntPtr NativeParseMftRecordsWithProgress(SafeHandle volumeHandle, uint includeFreed,
        uint bufferSizeRecords, IntPtr control, IntPtr callback, IntPtr callbackContext);

    // sink points at an MftParseSink the caller keeps in place for the whole call.
    [LibraryImport(LibraryName, EntryPoint = "ParseMftRecordsStreaming")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial IntPtr NativeParseMftRecordsStreaming(SafeHandle volumeHandle, uint includeFreed,
        uint bufferSizeRecords, IntPtr control, IntPtr callback, IntPtr callbackContext, IntPtr sink);

    [LibraryImport(LibraryName, EntryPoint = "FreeMftResult")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void NativeFreeMftResult(IntPtr result);

    [LibraryImport(LibraryName, EntryPoint = "GenerateSyntheticMftSizedUtf8")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [return: MarshalAs(UnmanagedType.I1)]
    private static partial bool NativeGenerateSyntheticMftSizedUtf8([In] byte[] filePathUtf8, ulong recordCount,
        uint bufferSizeRecords, uint recordSize, in MftSyntheticNativeOptions options);

    // The dump input exports exist on every platform and take the path as null-terminated UTF-8
    // bytes. They have no swappable field: a dump is exercised with real files, never a
    // substituted native call.
    [LibraryImport(LibraryName, EntryPoint = "OpenMftDumpInput")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial MftDumpInputHandle OpenMftDumpInput([In] byte[] filePathUtf8, out MftDumpInputInfo info);

    [LibraryImport(LibraryName, EntryPoint = "ParseMftDumpInput")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial IntPtr NativeParseMftDumpInput(MftDumpInputHandle input, uint bufferSizeRecords,
        IntPtr control, IntPtr callback, IntPtr callbackContext);

    // sink points at an MftParseSink the caller keeps in place for the whole call.
    [LibraryImport(LibraryName, EntryPoint = "ParseMftDumpInputStreaming")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial IntPtr NativeParseMftDumpInputStreaming(MftDumpInputHandle input, uint bufferSizeRecords,
        IntPtr control, IntPtr callback, IntPtr callbackContext, IntPtr sink);

    [LibraryImport(LibraryName, EntryPoint = "CloseMftDumpInput")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void CloseMftDumpInput(IntPtr input);

    internal static void EnsureCompatibleNativeAbi()
    {
        var actual = Hooks._getMftNativeAbiVersion();
        if (actual != ExpectedMftNativeAbiVersion)
        {
            throw new InvalidOperationException(
                $"MFTLib managed/native ABI mismatch: managed expects {ExpectedMftNativeAbiVersion}, native reports {actual}.");
        }
    }
}
