using System.IO.MemoryMappedFiles;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Index;

static class FileMapping
{
    /// <summary>
    ///     Opens a backing file and builds an unnamed mapping and view. If mapping construction
    ///     fails, <see cref="MemoryMappedFile.CreateFromFile(FileStream, string, long, MemoryMappedFileAccess, HandleInheritability, bool)" />
    ///     does not dispose the stream, so close the stream or its mapping before rethrowing.
    /// </summary>
    internal static (MemoryMappedFile MappedFile, MemoryMappedViewAccessor View, SafeFileHandle File) Open(
        string path, FileMode fileMode, long mappingCapacity, long viewLength, FileOptions fileOptions) =>
        Map(OpenStream(path, fileMode, fileOptions), sectionName: null, mappingCapacity, viewLength);

    internal static (MemoryMappedFile MappedFile, MemoryMappedViewAccessor View) Extend(SafeFileHandle file, long length)
    {
        var (mappedFile, view, _) = Map(OpenExtendedStream(file, length), sectionName: null, mappingCapacity: length,
            viewLength: length);
        return (mappedFile, view);
    }

    static FileStream OpenExtendedStream(SafeFileHandle file, long length)
    {
        var stream = new FileStream(file, FileAccess.ReadWrite, 4096, isAsync: false);
        try
        {
            stream.SetLength(length);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static FileStream OpenStream(string path, FileMode fileMode, FileOptions fileOptions) =>
        new(path, fileMode, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096, options: fileOptions);

    /// <summary>
    ///     Maps <paramref name="fileStream" />, which the mapping owns on success and which this closes on failure,
    ///     under <paramref name="sectionName" /> when one is given. The returned file handle is the stream's own: it
    ///     closes with the mapping.
    /// </summary>
    internal static (MemoryMappedFile MappedFile, MemoryMappedViewAccessor View, SafeFileHandle File) Map(
        FileStream fileStream, string? sectionName, long mappingCapacity, long viewLength)
    {
        MemoryMappedFile? mappedFile = null;
        try
        {
            mappedFile = MemoryMappedFile.CreateFromFile(fileStream, sectionName, mappingCapacity,
                MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
            var view = mappedFile.CreateViewAccessor(0, viewLength, MemoryMappedFileAccess.ReadWrite);
            return (mappedFile, view, fileStream.SafeFileHandle);
        }
        catch
        {
            mappedFile?.Dispose();
            if (mappedFile is null)
            {
                fileStream.Dispose();
            }

            throw;
        }
    }
}
