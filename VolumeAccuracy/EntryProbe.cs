using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VolumeAccuracy;

/// <summary>
///     The restat the accuracy check takes of each difference: what the file system says about one path now. On
///     Windows it opens the entry itself (not its directory listing) for attributes only, without following a reparse
///     point, and reads the size, link count and file index from the handle; elsewhere, and when that open is refused,
///     it falls back to the managed file information, which reports one link and no record number.
/// </summary>
internal static partial class EntryProbe
{
    const uint ReadAttributesAccess = 0x80;
    const uint ShareEverything = 0x7;
    const uint OpenExisting = 3;
    const uint BackupSemanticsAndOpenReparsePoint = 0x02000000 | 0x00200000;
    const int FileBasicInformationClass = 0;
    const ulong RecordNumberMask = 0x0000_FFFF_FFFF_FFFF;

    internal static EntryProbeResult? Probe(string path)
    {
        return OperatingSystem.IsWindows() ? ProbeHandle(path) ?? ProbeManaged(path) : ProbeManaged(path);
    }

    internal static EntryProbeResult? ProbeManaged(string path)
    {
        FileSystemInfo info = new FileInfo(path);
        if (!info.Exists)
        {
            info = new DirectoryInfo(path);
            if (!info.Exists)
            {
                return null;
            }
        }

        var isDirectory = info is DirectoryInfo;
        var latest = info.LastWriteTimeUtc > info.CreationTimeUtc ? info.LastWriteTimeUtc : info.CreationTimeUtc;
        return new EntryProbeResult(isDirectory, isDirectory ? 0 : ((FileInfo)info).Length, info.LastWriteTimeUtc, latest, 1, null);
    }

    static EntryProbeResult? ProbeHandle(string path)
    {
        using var handle = CreateFile(@"\\?\" + Path.GetFullPath(path), ReadAttributesAccess, ShareEverything, IntPtr.Zero,
            OpenExisting, BackupSemanticsAndOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid
            || !GetFileInformationByHandle(handle, out var information)
            || !GetFileInformationByHandleEx(handle, FileBasicInformationClass, out var basic, (uint)Marshal.SizeOf<FileBasicInformation>()))
        {
            return null;
        }

        var isDirectory = ((FileAttributes)information._attributes & FileAttributes.Directory) != 0;
        var size = isDirectory ? 0 : (long)(((ulong)information._sizeHigh << 32) | information._sizeLow);
        var fileIndex = ((ulong)information._indexHigh << 32) | information._indexLow;
        var latest = new[] { basic._creationTime, basic._lastWriteTime, basic._changeTime }.Max();
        return new EntryProbeResult(isDirectory, size, DateTime.FromFileTimeUtc(basic._lastWriteTime), DateTime.FromFileTimeUtc(latest),
            information._linkCount, fileIndex & RecordNumberMask);
    }

    // BY_HANDLE_FILE_INFORMATION: each FILETIME is two 32-bit halves, so the layout stays 4-byte packed.
    [StructLayout(LayoutKind.Sequential)]
    struct HandleFileInformation
    {
        internal uint _attributes;
        internal uint _creationTimeLow;
        internal uint _creationTimeHigh;
        internal uint _lastAccessTimeLow;
        internal uint _lastAccessTimeHigh;
        internal uint _lastWriteTimeLow;
        internal uint _lastWriteTimeHigh;
        internal uint _volumeSerialNumber;
        internal uint _sizeHigh;
        internal uint _sizeLow;
        internal uint _linkCount;
        internal uint _indexHigh;
        internal uint _indexLow;
    }

    // FILE_BASIC_INFO: the four times as FILETIME values, then the attributes.
    [StructLayout(LayoutKind.Sequential)]
    struct FileBasicInformation
    {
        internal long _creationTime;
        internal long _lastAccessTime;
        internal long _lastWriteTime;
        internal long _changeTime;
        internal uint _attributes;
    }

    [WindowsOnlyLibraryImport]
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [WindowsOnlyLibraryImport]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, out HandleFileInformation information);

    [WindowsOnlyLibraryImport]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out FileBasicInformation information,
        uint bufferSize);
}
