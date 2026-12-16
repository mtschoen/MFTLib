using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.NativeInterop;

// Seam delegate for NativeDeviceIoControl: DeviceIoControl's out parameter rules out a
// plain Func<...>, so it uses a named delegate type for the swappable field, as
// Win32Hooks._createFile does with a Func.
delegate bool DeviceIoControl(
    SafeFileHandle device,
    uint ioControlCode,
    IntPtr inBuffer,
    uint inBufferSize,
    IntPtr outBuffer,
    uint outBufferSize,
    out uint bytesReturned,
    IntPtr overlapped);

// Reads the full serial the file system reports for the volume holding an open handle.
delegate bool ReadVolumeSerialByHandle(SafeFileHandle handle, out ulong volumeSerial);

// Reads the 32-bit serial GetVolumeInformationW reports for a volume root path.
delegate bool ReadVolumeSerialByRoot(string rootPath, out uint volumeSerial);

delegate int GetDiskSpaceInformation(
    string rootPath,
    out DiskSpaceInformation diskSpaceInformation);

// Mirrors the Win32 DISK_SPACE_INFORMATION layout returned by GetDiskSpaceInformationW.
[StructLayout(LayoutKind.Sequential)]
struct DiskSpaceInformation
{
    public ulong ActualTotalAllocationUnits;
    public ulong ActualAvailableAllocationUnits;
    public ulong ActualPoolUnavailableAllocationUnits;
    public ulong CallerTotalAllocationUnits;
    public ulong CallerAvailableAllocationUnits;
    public ulong CallerPoolUnavailableAllocationUnits;
    public ulong UsedAllocationUnits;
    public ulong TotalReservedAllocationUnits;
    public ulong VolumeStorageReserveAllocationUnits;
    public ulong AvailableCommittedAllocationUnits;
    public ulong PoolAvailableAllocationUnits;
    public uint SectorsPerAllocationUnit;
    public uint BytesPerSector;
}

// Mirrors the Win32 BY_HANDLE_FILE_INFORMATION layout. Every member is 4-aligned, so a
// uint pair stands in for each FILETIME; only FileIndexHigh/FileIndexLow are read -
// together they are the file's 64-bit NTFS file reference number.
[StructLayout(LayoutKind.Sequential)]
struct ByHandleFileInformation
{
    public uint FileAttributes;
    public uint CreationTimeLow;
    public uint CreationTimeHigh;
    public uint LastAccessTimeLow;
    public uint LastAccessTimeHigh;
    public uint LastWriteTimeLow;
    public uint LastWriteTimeHigh;
    public uint VolumeSerialNumber;
    public uint FileSizeHigh;
    public uint FileSizeLow;
    public uint NumberOfLinks;
    public uint FileIndexHigh;
    public uint FileIndexLow;
}

static partial class Kernel32
{
    internal const uint FileReadAttributes = 0x80;
    internal const uint ShareAll = 0x7; // FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE
    internal const uint OpenExisting = 3;
    internal const uint GenericRead = 0x80000000;
    internal const uint ShareReadWrite = 0x3; // FILE_SHARE_READ | FILE_SHARE_WRITE
    internal const uint FileFlagOverlapped = 0x40000000;
    internal const uint FileFlagBackupSemantics = 0x02000000;

    internal static readonly Win32Hooks Hooks = new();

    internal static SafeFileHandle OpenAttributesOnly(string path) =>
        Hooks._createFile(path, FileReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics,
            IntPtr.Zero);

    internal sealed class Win32Hooks
    {
        internal Func<string, uint, uint, IntPtr, uint, uint, IntPtr, SafeFileHandle>
            _createFile = NativeCreateFile;
        internal DeviceIoControl _deviceIoControl = NativeDeviceIoControl;
        internal Func<SafeFileHandle, long, uint, uint, SafeFileHandle> _openFileById = WindowsFileById.NativeOpenFileById;
        internal Func<SafeFileHandle, bool> _markLastAccessUnchanged = LastAccessMarker.NativeMark;
        internal GetDiskSpaceInformation _getDiskSpaceInformation = NativeGetDiskSpaceInformation;
        internal ReadVolumeSerialByHandle _readVolumeSerialByHandle = HandleBoundFile.TryReadVolumeSerial;
        internal ReadVolumeSerialByRoot _readVolumeSerialByRoot = NativeReadVolumeSerialByRoot;

        internal void ResetToDefaults()
        {
            _createFile = NativeCreateFile;
            _deviceIoControl = NativeDeviceIoControl;
            _openFileById = WindowsFileById.NativeOpenFileById;
            _markLastAccessUnchanged = LastAccessMarker.NativeMark;
            _getDiskSpaceInformation = NativeGetDiskSpaceInformation;
            _readVolumeSerialByHandle = HandleBoundFile.TryReadVolumeSerial;
            _readVolumeSerialByRoot = NativeReadVolumeSerialByRoot;
        }
    }

    // GetVolumeInformationW's serial: 32 bits, the whole serial of a FAT or exFAT volume and the low half of an
    // NTFS one.
    static bool NativeReadVolumeSerialByRoot(string rootPath, out uint volumeSerial) =>
        GetVolumeInformationW(rootPath, IntPtr.Zero, 0, out volumeSerial, out _, out _, IntPtr.Zero, 0);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle NativeCreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [LibraryImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool NativeDeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskSpaceInformationW",
        StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NativeGetDiskSpaceInformation(
        string rootPath,
        out DiskSpaceInformation diskSpaceInformation);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);

    [LibraryImport("kernel32.dll", EntryPoint = "FlushViewOfFile", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool FlushViewOfFile(byte* baseAddress, nuint numberOfBytesToFlush);

    /// <summary>
    ///     Called on a range that was never locked, removes its pages from the working set and reports
    ///     <c>ERROR_NOT_LOCKED</c> (158) with a FALSE return. That failure is the expected success signal of
    ///     <c>BlockFile.TryReleaseResidentPages</c>.
    /// </summary>
    [LibraryImport("kernel32.dll", EntryPoint = "VirtualUnlock", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool VirtualUnlock(byte* address, nuint size);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformationW(
        string rootPathName, IntPtr volumeNameBuffer, uint volumeNameSize,
        out uint volumeSerialNumber, out uint maximumComponentLength, out uint fileSystemFlags,
        IntPtr fileSystemNameBuffer, uint fileSystemNameSize);
}

