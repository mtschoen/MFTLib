using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MFTLib.NativeInterop;

static partial class MFTLibNative
{
    [LibraryImport(LibraryName, EntryPoint = "ReadUsnJournal")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial IntPtr NativeReadUsnJournal(SafeHandle volumeHandle, long startUsn, ulong journalIdentifier,
        uint maximumBufferReads);

    [LibraryImport(LibraryName, EntryPoint = "FreeUsnJournalResult")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void NativeFreeUsnJournalResult(IntPtr result);

    [LibraryImport(LibraryName, EntryPoint = "WatchUsnJournalBatchCancelable")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial IntPtr NativeWatchUsnJournalBatchCancelable(SafeHandle volumeHandle, long startUsn,
        ulong journalIdentifier, SafeHandle cancellationEvent);

    [LibraryImport(LibraryName, EntryPoint = "CancelUsnJournalWatch")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool NativeCancelUsnJournalWatch(SafeHandle volumeHandle);
}
