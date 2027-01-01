using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.NativeInterop;

// Marks source-generated LibraryImport stubs whose native entry point exists only on Windows so non-Windows coverlet
// runs omit the other platform's stubs without excluding any hand-written code.
[AttributeUsage(AttributeTargets.Method)]
sealed class WindowsOnlyLibraryImportAttribute : Attribute;

// Marks source-generated LibraryImport stubs whose native entry point exists only on POSIX so Windows coverlet runs
// omit the other platform's stubs without excluding any hand-written code.
[AttributeUsage(AttributeTargets.Method)]
sealed class PosixOnlyLibraryImportAttribute : Attribute;

// Marks source-generated LibraryImport stubs whose native entry point is used only on macOS.
[AttributeUsage(AttributeTargets.Method)]
sealed class MacOsOnlyLibraryImportAttribute : Attribute;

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
    internal const uint FileFlagOpenReparsePoint = 0x00200000;

    internal static readonly Win32Hooks Hooks = new();

    internal static SafeFileHandle OpenAttributesOnly(string path) =>
        Hooks._createFile(path, FileReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics,
            IntPtr.Zero);

    internal sealed class Win32Hooks
    {
        internal Func<string, uint, uint, IntPtr, uint, uint, IntPtr, SafeFileHandle>
            _createFile = NativeCreateFile;
        internal DeviceIoControl _deviceIoControl = NativeDeviceIoControl;
        internal Func<SafeFileHandle, long, uint, uint, SafeFileHandle> _openFileById = NativeOpenFileById;
        internal Func<SafeFileHandle, bool> _markLastAccessUnchanged = NativeMark;
        internal GetDiskSpaceInformation _getDiskSpaceInformation = NativeGetDiskSpaceInformation;
        internal ReadVolumeSerialByHandle _readVolumeSerialByHandle = HandleBoundFile.TryReadVolumeSerial;
        internal ReadVolumeSerialByRoot _readVolumeSerialByRoot = NativeReadVolumeSerialByRoot;

        internal void ResetToDefaults()
        {
            _createFile = NativeCreateFile;
            _deviceIoControl = NativeDeviceIoControl;
            _openFileById = NativeOpenFileById;
            _markLastAccessUnchanged = NativeMark;
            _getDiskSpaceInformation = NativeGetDiskSpaceInformation;
            _readVolumeSerialByHandle = HandleBoundFile.TryReadVolumeSerial;
            _readVolumeSerialByRoot = NativeReadVolumeSerialByRoot;
        }
    }

    // GetVolumeInformationW's serial: 32 bits, the whole serial of a FAT or exFAT volume and the low half of an
    // NTFS one.
    static bool NativeReadVolumeSerialByRoot(string rootPath, out uint volumeSerial) =>
        GetVolumeInformationW(rootPath, IntPtr.Zero, 0, out volumeSerial, out _, out _, IntPtr.Zero, 0);

    [WindowsOnlyLibraryImport]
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

    static SafeFileHandle NativeOpenFileById(SafeFileHandle volumeHint, long fileId, uint desiredAccess,
        uint flagsAndAttributes)
    {
        var descriptor = new FileIdDescriptor
        {
            DwSize = (uint)Marshal.SizeOf<FileIdDescriptor>(),
            Type = 0,
            FileId = fileId
        };

        return OpenFileById(volumeHint, ref descriptor, desiredAccess, ShareAll, IntPtr.Zero,
            flagsAndAttributes);
    }

    [WindowsOnlyLibraryImport]
    [LibraryImport("kernel32.dll", EntryPoint = "OpenFileById", SetLastError = true)]
    private static partial SafeFileHandle OpenFileById(
        SafeFileHandle volumeHint,
        ref FileIdDescriptor fileId,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint flagsAndAttributes);

    // Mirrors the Win32 FILE_ID_DESCRIPTOR layout: DWORD dwSize, FILE_ID_TYPE Type, then a
    // 16-byte union whose largest members are GUID/FILE_ID_128. FileId (LARGE_INTEGER, 8
    // bytes) is the only union member this codebase uses; the trailing field is unused but
    // still declared, public, so the struct's total size (24 bytes) matches what the kernel
    // expects for dwSize and so the union's unread bytes are not mistaken for dead code.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct FileIdDescriptor
    {
        public uint DwSize;
        public int Type;
        public long FileId;
        public long UnusedUnionTail;
    }

    static bool NativeMark(SafeFileHandle handle)
    {
        var lastAccess = -1L;
        return SetFileTime(handle, IntPtr.Zero, in lastAccess, IntPtr.Zero);
    }

    [WindowsOnlyLibraryImport]
    [LibraryImport("kernel32.dll", EntryPoint = "SetFileTime", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileTime(SafeFileHandle file, IntPtr creationTime, in long lastAccessTime,
        IntPtr lastWriteTime);

    [WindowsOnlyLibraryImport]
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

    [WindowsOnlyLibraryImport]
    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskSpaceInformationW",
        StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NativeGetDiskSpaceInformation(
        string rootPath,
        out DiskSpaceInformation diskSpaceInformation);

    [WindowsOnlyLibraryImport]
    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);

    [WindowsOnlyLibraryImport]
    [LibraryImport("kernel32.dll", EntryPoint = "FlushViewOfFile", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool FlushViewOfFile(byte* baseAddress, nuint numberOfBytesToFlush);

    /// <summary>
    ///     Called on a range that was never locked, removes its pages from the working set and reports
    ///     <c>ERROR_NOT_LOCKED</c> (158) with a FALSE return. That failure is the expected success signal of
    ///     <c>BlockFile.TryReleaseResidentPages</c>.
    /// </summary>
    [WindowsOnlyLibraryImport]
    [LibraryImport("kernel32.dll", EntryPoint = "VirtualUnlock", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool VirtualUnlock(byte* address, nuint size);

    [WindowsOnlyLibraryImport]
    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformationW(
        string rootPathName, IntPtr volumeNameBuffer, uint volumeNameSize,
        out uint volumeSerialNumber, out uint maximumComponentLength, out uint fileSystemFlags,
        IntPtr fileSystemNameBuffer, uint fileSystemNameSize);
}

