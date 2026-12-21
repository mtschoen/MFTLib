using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MFTLib.NativeInterop;

namespace MFTLib.Tests;

// The native sinks and the pinned slice the streaming tests hand to a fake or real native parse.
public sealed unsafe partial class MftSliceStreamTests
{
    // A sink that accepts everything, keeping the rows of every slice in the order they arrive.
    sealed class CollectingSink
    {
        internal List<string> Rows { get; } = [];

        internal int ExtensionCalls { get; private set; }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        internal static int OnSlice(IntPtr context, byte* entries, ulong entryCount, ushort* strings, ulong stringUnits)
        {
            ((CollectingSink)GCHandle.FromIntPtr(context).Target!).Rows.AddRange(
                Decode(MftParsedSlice.CopyFromNative(entries, entryCount, strings, stringUnits)));
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        internal static int OnExtensions(IntPtr context, MftExtensionDataSize* sizes, ulong count)
        {
            ((CollectingSink)GCHandle.FromIntPtr(context).Target!).ExtensionCalls++;
            return 0;
        }
    }

    // A sink that stops the parse at its first slice or at its extension data sizes, noting what it was handed in order.
    sealed class StoppingSink
    {
        internal bool StopAtFirstSlice { get; init; }

        internal List<string> Events { get; } = [];

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        internal static int OnSlice(IntPtr context, byte* entries, ulong entryCount, ushort* strings, ulong stringUnits)
        {
            var script = (StoppingSink)GCHandle.FromIntPtr(context).Target!;
            script.Events.Add("slice");
            return script.StopAtFirstSlice ? 1 : 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        internal static int OnExtensions(IntPtr context, MftExtensionDataSize* sizes, ulong count)
        {
            ((StoppingSink)GCHandle.FromIntPtr(context).Target!).Events.Add("extensions");
            return 1;
        }
    }

    // One packed slice held at fixed addresses for a fake native parse to hand its sink.
    sealed class PinnedSlice : IDisposable
    {
        readonly MftParsedSlice _slice;
        GCHandle _entries;
        GCHandle _strings;

        internal PinnedSlice(MftParsedSlice slice)
        {
            _slice = slice;
            _entries = GCHandle.Alloc(slice.Entries, GCHandleType.Pinned);
            _strings = GCHandle.Alloc(slice.Strings, GCHandleType.Pinned);
        }

        internal byte* Entries => (byte*)_entries.AddrOfPinnedObject();

        internal ushort* Strings => (ushort*)_strings.AddrOfPinnedObject();

        public void Dispose()
        {
            _entries.Free();
            _strings.Free();
            _slice.Return();
        }
    }
}
