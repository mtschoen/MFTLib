using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VolumeAccuracy;

/// <summary>
///     The restat the accuracy check takes of each difference: what the file system says about one path now. On
///     Windows it opens the entry itself (not its directory listing) for attributes only, without following a reparse
///     point, and reads the kind, size and times from the handle; elsewhere, and when that open is refused,
///     it falls back to the managed file information. The answer is null only when the file system says the path does
///     not exist; a path that cannot be queried is <see cref="EntryProbeResult.Unreadable" />.
/// </summary>
internal static partial class EntryProbe
{
    const uint ReadAttributesAccess = 0x80;
    const uint ShareEverything = 0x7;
    const uint OpenExisting = 3;
    const uint BackupSemanticsAndOpenReparsePoint = 0x02000000 | 0x00200000;
    const int FileBasicInformationClass = 0;
    const int FileNotFoundError = 2;
    const int PathNotFoundError = 3;

    internal static EntryProbeResult? Probe(string path)
    {
        return OperatingSystem.IsWindows() ? ProbeHandle(path) : ProbeManaged(path);
    }

    internal static EntryProbeResult? ProbeManaged(string path)
    {
        var extended = ExtendedPath.Of(path);
        FileSystemInfo info = new FileInfo(extended);
        if (!info.Exists)
        {
            info = new DirectoryInfo(extended);
            if (!info.Exists)
            {
                return AbsentOrUnreadable(extended);
            }
        }

        var isDirectory = info is DirectoryInfo;
        var latest = info.LastWriteTimeUtc > info.CreationTimeUtc ? info.LastWriteTimeUtc : info.CreationTimeUtc;
        return new EntryProbeResult(isDirectory, isDirectory ? 0 : ((FileInfo)info).Length, info.LastWriteTimeUtc, latest);
    }

    // Exists is also false when the query is refused; only a not-found failure says the path is absent.
    static EntryProbeResult? AbsentOrUnreadable(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return EntryProbeResult.Unreadable;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            return EntryProbeResult.Unreadable;
        }
    }

    static EntryProbeResult? ProbeHandle(string path)
    {
        using var handle = CreateFile(ExtendedPath.Of(path), ReadAttributesAccess, ShareEverything, IntPtr.Zero,
            OpenExisting, BackupSemanticsAndOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return Marshal.GetLastPInvokeError() is FileNotFoundError or PathNotFoundError ? null : ProbeManaged(path);
        }

        if (!GetFileInformationByHandle(handle, out var information)
            || !GetFileInformationByHandleEx(handle, FileBasicInformationClass, out var basic, (uint)Marshal.SizeOf<FileBasicInformation>()))
        {
            return ProbeManaged(path);
        }

        var isDirectory = ((FileAttributes)information._attributes & FileAttributes.Directory) != 0;
        var size = isDirectory ? 0 : (long)(((ulong)information._sizeHigh << 32) | information._sizeLow);
        var latest = new[] { basic._creationTime, basic._lastWriteTime, basic._changeTime }.Max();
        return new EntryProbeResult(isDirectory, size, DateTime.FromFileTimeUtc(basic._lastWriteTime), DateTime.FromFileTimeUtc(latest));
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
