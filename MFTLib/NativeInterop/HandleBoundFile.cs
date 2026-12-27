using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.NativeInterop;

/// <summary>
///     File operations bound to an open handle rather than to a pathname: the volume serial number, the final path
///     the file system reports for it, whether its deletion is pending, whether it is a symbolic link, and a directory open that follows links.
/// </summary>
static partial class HandleBoundFile
{
    const uint FileNameNormalized = 0x0;
    const uint VolumeNameDos = 0x0;

    const int FileStandardInfoClass = 1; // FILE_INFO_BY_HANDLE_CLASS.FileStandardInfo
    const int FileAttributeTagInfoClass = 9; // FILE_INFO_BY_HANDLE_CLASS.FileAttributeTagInfo
    const uint SymbolicLinkReparseTag = 0xA000000C; // IO_REPARSE_TAG_SYMLINK
    const int FileIdInfoClass = 18; // FILE_INFO_BY_HANDLE_CLASS.FileIdInfo

    /// <summary>
    ///     The 64-bit volume serial number <c>FILE_ID_INFO</c> reports for the volume holding the open file. On NTFS it
    ///     is the serial <c>FSCTL_GET_NTFS_VOLUME_DATA</c> reports, read without elevation. False when the file system
    ///     refuses the query.
    /// </summary>
    internal static unsafe bool TryReadVolumeSerial(SafeFileHandle handle, out ulong volumeSerial)
    {
        FileIdInformation information;
        var succeeded = GetFileInformationByHandleEx(handle, FileIdInfoClass, &information,
            (uint)sizeof(FileIdInformation));
        volumeSerial = succeeded ? information.VolumeSerialNumber : 0;
        return succeeded;
    }

    /// <summary>
    ///     Whether the open file is deleted and waits for its last handle to close. False when the file system refuses
    ///     the query, so an open is never refused for that.
    /// </summary>
    internal static unsafe bool IsDeletePending(SafeFileHandle handle)
    {
        FileStandardInformation information;
        return GetFileInformationByHandleEx(handle, FileStandardInfoClass, &information,
            (uint)sizeof(FileStandardInformation)) && information.DeletePending != 0;
    }

    /// <summary>
    ///     Whether the handle is on a symbolic link itself, by its reparse tag. False for every other reparse tag, for a
    ///     file that is not a reparse point, and when the file system refuses the query.
    /// </summary>
    internal static unsafe bool IsSymbolicLink(SafeFileHandle handle)
    {
        FileAttributeTagInformation information;
        return GetFileInformationByHandleEx(handle, FileAttributeTagInfoClass, &information,
                   (uint)sizeof(FileAttributeTagInformation)) &&
               (information.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0 &&
               information.ReparseTag == SymbolicLinkReparseTag;
    }

    /// <summary>The root of the volume <paramref name="path" /> is on, which is a folder for a mount point.</summary>
    [SupportedOSPlatform("windows")]
    internal static unsafe string VolumePathOf(string path)
    {
        const int capacity = 1024;
        var buffer = stackalloc char[capacity];
        if (!GetVolumePathNameW(path, buffer, capacity))
        {
            throw new IOException($"Could not read the volume of '{path}'.", Marshal.GetHRForLastWin32Error());
        }

        return new string(buffer);
    }

    /// <summary>
    ///     <paramref name="path" /> with every 8.3 name replaced by the long name it stands for, or null when Windows
    ///     cannot read them, as for a path that does not exist.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static unsafe string? LongPathOf(string path)
    {
        var buffer = new char[path.Length + 256];
        while (true)
        {
            uint length;
            fixed (char* start = &buffer[0])
            {
                length = GetLongPathNameW(path, start, (uint)buffer.Length);
            }

            if (length <= buffer.Length)
            {
                return length == 0 ? null : new string(buffer, 0, (int)length);
            }

            buffer = new char[length];
        }
    }

    /// <summary>
    ///     The normalized final path of the open file, with every junction and symbolic link resolved, in its
    ///     <c>\\?\</c> form.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static unsafe string FinalPathOf(SafeFileHandle handle)
    {
        var capacity = 512u;
        while (true)
        {
            var buffer = new char[capacity];
            uint length;
            fixed (char* start = buffer)
            {
                length = GetFinalPathNameByHandleW(handle, start, capacity, FileNameNormalized | VolumeNameDos);
            }

            if (length == 0)
            {
                throw new IOException("Could not read the final path of the file.", Marshal.GetHRForLastWin32Error());
            }

            if (length < capacity)
            {
                return new string(buffer, 0, (int)length);
            }

            capacity = length + 1;
        }
    }

    /// <summary>
    ///     A handle on the directory <paramref name="path" /> that follows junctions and symbolic links in every
    ///     component, including the last, so its final path is the real folder.
    ///     This bypasses <see cref="Kernel32.Hooks" /> because final-path resolution needs a real directory handle.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static SafeFileHandle OpenDirectoryFollowingLinks(string path) =>
        Checked(CreateFileW(path, Kernel32.FileReadAttributes, Kernel32.ShareAll, IntPtr.Zero, Kernel32.OpenExisting,
            Kernel32.FileFlagBackupSemantics, IntPtr.Zero), $"Could not open '{path}'.");

    static SafeFileHandle Checked(SafeFileHandle handle, string message)
    {
        if (!handle.IsInvalid)
        {
            return handle;
        }

        var error = Marshal.GetHRForLastWin32Error();
        handle.Dispose();
        throw new IOException(message, error);
    }

    // Mirrors FILE_STANDARD_INFO.
    [StructLayout(LayoutKind.Sequential)]
    struct FileStandardInformation
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    // Mirrors FILE_ATTRIBUTE_TAG_INFO.
    [StructLayout(LayoutKind.Sequential)]
    struct FileAttributeTagInformation
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    // Mirrors FILE_ID_INFO: a ULONGLONG volume serial number, then the 16-byte FILE_ID_128, read as two halves.
    [StructLayout(LayoutKind.Sequential)]
    struct FileIdInformation
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [WindowsOnlyLibraryImport]
    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetFileInformationByHandleEx(
        SafeFileHandle file, int informationClass, void* information, uint bufferSize);

    [WindowsOnlyLibraryImport]
    [LibraryImport("kernel32.dll", EntryPoint = "GetLongPathNameW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint GetLongPathNameW(string shortPath, char* longPath, uint capacity);

    [WindowsOnlyLibraryImport]
    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetVolumePathNameW(string fileName, char* volumePath, uint volumePathSize);

    [WindowsOnlyLibraryImport]
    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(
        SafeFileHandle file, char* filePath, uint filePathLength, uint flags);

    [WindowsOnlyLibraryImport]
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition,
        uint flagsAndAttributes, IntPtr templateFile);
}
