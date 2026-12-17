using System.IO.MemoryMappedFiles;

namespace MFTLib.Index;

static class FileMapping
{
    /// <summary>
    ///     Opens a backing file and builds an unnamed mapping and view. If mapping construction
    ///     fails, <see cref="MemoryMappedFile.CreateFromFile(FileStream, string, long, MemoryMappedFileAccess, HandleInheritability, bool)" />
    ///     does not dispose the stream, so close the stream or its mapping before rethrowing.
    /// </summary>
    internal static (MemoryMappedFile MappedFile, MemoryMappedViewAccessor View) Open(
        string path, FileMode fileMode, long mappingCapacity, long viewLength, FileOptions fileOptions)
    {
        var fileStream = new FileStream(path, fileMode, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096, options: fileOptions);
        MemoryMappedFile? mappedFile = null;
        try
        {
            mappedFile = MemoryMappedFile.CreateFromFile(fileStream, mapName: null, mappingCapacity,
                MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
            var view = mappedFile.CreateViewAccessor(0, viewLength, MemoryMappedFileAccess.ReadWrite);
            return (mappedFile, view);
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
