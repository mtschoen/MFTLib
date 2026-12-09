using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.NativeInterop;

static class FileUtilities
{
    internal static readonly VolumeHandleHooks Hooks = new();

    internal sealed class VolumeHandleHooks
    {
        internal Func<string, SafeFileHandle> _getVolumeHandle = NativeGetVolumeHandle;
        internal Func<string, SafeFileHandle> _getWatchVolumeHandle = NativeGetWatchVolumeHandle;

        internal void ResetToDefaults()
        {
            _getVolumeHandle = NativeGetVolumeHandle;
            _getWatchVolumeHandle = NativeGetWatchVolumeHandle;
        }
    }

    static SafeFileHandle NativeGetVolumeHandle(string volume) => OpenVolumeHandle(volume, 0);

    static SafeFileHandle NativeGetWatchVolumeHandle(string volume) => OpenVolumeHandle(volume, Kernel32.FileFlagOverlapped);

    static SafeFileHandle OpenVolumeHandle(string volume, uint flags)
    {
        var volumeHandle = Kernel32.Hooks._createFile(
            volume,
            Kernel32.GenericRead,
            Kernel32.ShareReadWrite,
            IntPtr.Zero,
            Kernel32.OpenExisting,
            flags,
            IntPtr.Zero);

        if (volumeHandle.IsInvalid)
        {
            throw new IOException($"Unable to open volume {volume}", Marshal.GetLastWin32Error());
        }

        return volumeHandle;
    }
}
