using System.Runtime.InteropServices;
using MFTLib.NativeInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Tests.TestSupport;

static partial class NativeTestHooks
{
    // Returns copied metadata only. Entries and EntryStrings are freed addresses:
    // their values may be compared with zero, but must never be dereferenced.
    // The image is read from memory (OpenMemoryVolume), so no file is written.
    internal static MftParseResult ParseImage(byte[] image, uint bufferSizeRecords = 256)
    {
        using var volume = OpenMemoryVolume(image);
        return ParseHandle(volume.Handle.DangerousGetHandle(), bufferSizeRecords)
            ?? throw new AssertFailedException("The native volume parser returned a null result.");
    }

    // As ParseImage, but through a real file handle: for the cases whose subject is how a file read behaves.
    internal static MftParseResult ParseImageFile(byte[] image, uint bufferSizeRecords = 256)
    {
        using var file = new TempFile();
        File.WriteAllBytes(file.Path, image);
        using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ParseHandle(stream.SafeFileHandle.DangerousGetHandle(), bufferSizeRecords)
            ?? throw new AssertFailedException("The native volume parser returned a null result.");
    }

    // A volume handle whose native reads come from image until the returned volume is disposed.
    internal static MemoryVolume OpenMemoryVolume(byte[] image)
    {
        return OpenMemoryVolume(image, OperatingSystem.IsWindows() ? @"\\.\NUL" : "/dev/null");
    }

    // As above, over a handle to handlePath instead of the null device: volume queries reach that handle.
    internal static MemoryVolume OpenMemoryVolume(byte[] image, string handlePath)
    {
        return new MemoryVolume(image, handlePath);
    }

    // Borrows the handle; owns and frees any allocated result before returning.
    // Null means native result allocation failed. Pointer fields are metadata only.
    internal static MftParseResult? ParseHandle(IntPtr volumeHandle, uint bufferSizeRecords = 256)
    {
        var resultPointer = NativeParseMFTRecordsRaw(volumeHandle, bufferSizeRecords);
        if (resultPointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStructure<MftParseResult>(resultPointer);
        }
        finally
        {
            MFTLibNative.Hooks._freeMftResult(resultPointer);
        }
    }

    // The handle is the null device unless a test names another file. The null device is a real handle, unique while open, that no other code reads and whose volume
    // queries fail, so the native parser answers its reads from the pinned image (SetVolumeMemorySource) instead.
    internal sealed class MemoryVolume : IDisposable
    {
        GCHandle _pin;

        public SafeFileHandle Handle { get; }

        public MemoryVolume(byte[] image, string handlePath)
        {
            Handle = File.OpenHandle(handlePath);
            _pin = GCHandle.Alloc(image, GCHandleType.Pinned);
            NativeSetVolumeMemorySource(Handle.DangerousGetHandle(), _pin.AddrOfPinnedObject(), (ulong)image.Length);
        }

        public void Dispose()
        {
            NativeSetVolumeMemorySource(IntPtr.Zero, IntPtr.Zero, 0);
            _pin.Free();
            Handle.Dispose();
        }
    }
}
