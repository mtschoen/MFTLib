using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;

namespace MFTLib.Index;

/// <summary>
///     Blocks as files: the cache directory is protected by <see cref="CacheDirectory.EnsureCreated" />, blocks are
///     mapped through <see cref="BlockFile.OpenMapping" />, and owner locks are <see cref="BlockOwnerLock" /> siblings.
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

    internal override void PrepareDirectory(string directory) => CacheDirectory.EnsureCreated(directory);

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
        var (mappedFile, view) = BlockFile.OpenMapping(path, FileMode.Create, length, length,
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

        return new BlockMappingParts(mappedFile, view);
    }

    [SupportedOSPlatform("windows")]
    internal override (MemoryMappedFile Owner, MemoryMappedViewAccessor View) CreateNamedMapping(string path,
        long length, bool deleteOnClose,
        string sectionName, Action<string>? diagnostics)
    {
        var fileStream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096,
            options: deleteOnClose ? FileOptions.DeleteOnClose : FileOptions.None);
        MemoryMappedFile? mappedFile = null;
        try
        {
            mappedFile = MemoryMappedFile.CreateFromFile(fileStream, sectionName, length,
                MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
            var view = mappedFile.CreateViewAccessor(0, length, MemoryMappedFileAccess.ReadWrite);
            return (mappedFile, view);
        }
        catch
        {
            (mappedFile as IDisposable ?? fileStream).Dispose();

            TryDeleteFailedCreate(path, diagnostics, "block creation or section initialization failed");
            throw;
        }
    }

    internal override BlockMappingParts OpenMapping(string path, long length)
    {
        var (mappedFile, view) = BlockFile.OpenMapping(path, FileMode.Open, mappingCapacity: 0, viewLength: length,
            fileOptions: FileOptions.None);
        return new BlockMappingParts(mappedFile, view);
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
