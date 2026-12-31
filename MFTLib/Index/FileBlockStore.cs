using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Index;

/// <summary>
///     Blocks as files: <see cref="CacheDirectoryProtection" /> secures the directory, and owner locks are
///     <see cref="BlockOwnerLock" /> siblings.
/// </summary>
sealed class FileBlockStore : BlockStore
{
    internal static readonly FileBlockStore Instance = new(OperatingSystem.IsWindows() ? _ => { } : File.Delete);

    readonly Action<string> _unlinkMapped;

    internal FileBlockStore(Action<string> unlinkMapped)
    {
        _unlinkMapped = unlinkMapped;
    }

    internal override bool PersistsBlocks => true;

    internal override void PrepareDirectory(string directory) => CacheDirectoryProtection.EnsureCreated(directory);

    internal override bool DirectoryExists(string directory) => new DirectoryInfo(directory).Exists;

    internal override bool Exists(string path) => File.Exists(path);

    /// <summary>A throwing probe: a missing or inaccessible path throws rather than reading as absent.</summary>
    internal override void RequireExists(string path) => _ = File.GetAttributes(path);

    internal override long? TryGetLength(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? info.Length : null;
    }

    /// <summary>
    ///     Creates the file with <see cref="FileMode.Create" />. A delete-on-close file uses
    ///     <see cref="FileOptions.DeleteOnClose" /> on Windows and is unlinked as soon as it is mapped elsewhere.
    /// </summary>
    internal override BlockMappingParts CreateMapping(string path, long length, bool deleteOnClose)
    {
        var (mappedFile, view, file) = FileMapping.Open(path, FileMode.Create, length, length,
            deleteOnClose ? FileOptions.DeleteOnClose : FileOptions.None);
        if (deleteOnClose)
        {
            try
            {
                _unlinkMapped(path);
            }
            catch
            {
                view.Dispose();
                mappedFile.Dispose();
                throw;
            }
        }

        return new BlockMappingParts(mappedFile, view, file);
    }

    [SupportedOSPlatform("windows")]
    internal override (MemoryMappedFile Owner, MemoryMappedViewAccessor View, SafeFileHandle File) CreateNamedMapping(string path,
        long length, bool deleteOnClose,
        string sectionName, Action<string>? diagnostics)
    {
        var fileStream = FileMapping.OpenStream(path, FileMode.Create,
            deleteOnClose ? FileOptions.DeleteOnClose : FileOptions.None);
        try
        {
            return FileMapping.Map(fileStream, sectionName, length, length);
        }
        catch
        {
            TryDeleteFailedCreate(path, diagnostics, "block creation or section initialization failed");
            throw;
        }
    }

    internal override BlockMappingParts OpenMapping(string path, long length)
    {
        var (mappedFile, view, file) = FileMapping.Open(path, FileMode.Open, mappingCapacity: 0, viewLength: length,
            fileOptions: FileOptions.None);
        return new BlockMappingParts(mappedFile, view, file);
    }

    internal override BlockMappingParts ExtendMapping(BlockMappingParts current, string path, long length)
    {
        var file = current.File ?? throw new NotSupportedException("A section opened by name has no file handle to extend.");
        var (mappedFile, view) = FileMapping.Extend(file, length);
        return new BlockMappingParts(mappedFile, view) { RetainsPreviousOwner = true };
    }

    internal override void Move(string source, string destination) => File.Move(source, destination);

    internal override void Delete(string path) => File.Delete(path);

    internal override IEnumerable<BlockStoreEntry> EnumerateEntries(string directory, string pattern) =>
        new DirectoryInfo(directory).EnumerateFiles(pattern)
            .Select(file => new BlockStoreEntry(file.FullName, file.Length, file.LastWriteTimeUtc));

    internal override IDisposable? TryAcquireOwner(string canonicalBlockPath) =>
        BlockOwnerLock.TryAcquire(canonicalBlockPath);

    internal override bool TryReadStart(string path, Span<byte> page)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
        return stream.ReadAtLeast(page, page.Length, throwOnEndOfStream: false) == page.Length;
    }
}
