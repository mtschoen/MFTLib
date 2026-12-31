using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Index;

/// <summary>
///     Where cache blocks and their owner locks live: every create, open, rename, delete, listing and lock of a block
///     goes through one store, consulted once per scan, publication, growth or cache command and never per row. A
///     block keeps the mapped pointer its store's mapping gave it, so reads cost the same whatever the store.
///     <see cref="FileBlockStore" /> is the file system and the only store production uses; <c>MemoryBlockStore</c>
///     keeps blocks in unnamed shared-memory sections for tests. Paths are the store's names: a memory store compares
///     them exactly as given, so callers build them the same way they would for files.
/// </summary>
abstract class BlockStore
{
    /// <summary>
    ///     True when a completed block is written out to durable storage. A memory store's blocks live only as long as
    ///     the store, so they are never flushed.
    /// </summary>
    internal abstract bool PersistsBlocks { get; }

    /// <summary>Creates the cache directory, or secures an existing one.</summary>
    internal abstract void PrepareDirectory(string directory);

    /// <summary>True when the directory exists.</summary>
    internal abstract bool DirectoryExists(string directory);

    /// <summary>True when a block or a lock exists at <paramref name="path" />.</summary>
    internal abstract bool Exists(string path);

    /// <summary>Throws <see cref="FileNotFoundException" /> unless something exists at <paramref name="path" />.</summary>
    internal abstract void RequireExists(string path);

    /// <summary>The length of what is stored at <paramref name="path" />, or null when nothing is.</summary>
    internal abstract long? TryGetLength(string path);

    /// <summary>
    ///     Creates a block of <paramref name="length" /> bytes at <paramref name="path" />, replacing whatever held that
    ///     name, and maps all of it. A <paramref name="deleteOnClose" /> block holds no name once created: it disappears
    ///     with its last mapping.
    /// </summary>
    internal abstract BlockMappingParts CreateMapping(string path, long length, bool deleteOnClose);

    /// <summary>
    ///     Creates a file-backed named section of <paramref name="length" /> bytes at <paramref name="path" /> and maps
    ///     all of it. The store cleans up a failed mapping only after opening the backing file.
    ///     Only the file store supports named sections; other stores throw <see cref="NotSupportedException" />.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal virtual (MemoryMappedFile Owner, MemoryMappedViewAccessor View, SafeFileHandle File) CreateNamedMapping(string path,
        long length, bool deleteOnClose,
        string sectionName, Action<string>? diagnostics) =>
        throw new NotSupportedException(
            "A broker section is a file-backed named section; only the file block store can hold one.");

    /// <summary>Maps the first <paramref name="length" /> bytes of the existing block at <paramref name="path" />.</summary>
    internal abstract BlockMappingParts OpenMapping(string path, long length);

    /// <summary>Extends a mapped block and returns a view of its full new length.</summary>
    internal virtual BlockMappingParts ExtendMapping(BlockMappingParts current, string path, long length)
    {
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            stream.SetLength(length);
        }

        return OpenMapping(path, length);
    }

    /// <summary>Renames a block; an existing destination is refused with <see cref="IOException" />.</summary>
    internal abstract void Move(string source, string destination);

    /// <summary>Removes the name; a missing name is not an error. Open mappings keep their contents.</summary>
    internal abstract void Delete(string path);

    /// <summary>
    ///     The entries directly in <paramref name="directory" /> whose names match <paramref name="pattern" /> (<c>*</c>
    ///     and <c>?</c> wildcards). Throws <see cref="DirectoryNotFoundException" /> for a missing directory.
    /// </summary>
    internal abstract IEnumerable<BlockStoreEntry> EnumerateEntries(string directory, string pattern);

    /// <summary>
    ///     Takes the owner lock of <paramref name="canonicalBlockPath" />'s cache slot, or returns null when another
    ///     owner holds it or the lock cannot be taken. The lock persists as a name and is never removed.
    /// </summary>
    internal abstract IDisposable? TryAcquireOwner(string canonicalBlockPath);

    /// <summary>Reads the start of the block at <paramref name="path" />; true only when all of <paramref name="page" /> was read.</summary>
    internal abstract bool TryReadStart(string path, Span<byte> page);

    /// <summary>
    ///     Deletes a block whose creation or validation failed. Best effort: the caller's own exception is the one worth
    ///     surfacing, and a header-less leftover is rejected by the next open anyway.
    /// </summary>
    internal void TryDeleteFailedCreate(string path, Action<string>? diagnostics = null,
        string reason = "block creation or header initialization failed")
    {
        try
        {
            Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }

        DiagnosticsReport.Send(diagnostics, $"Deleted block file '{path}': {reason}.");
    }
}

/// <summary>
///     A block's mapping owner (released when the block is disposed), its view over the whole block, the file under
///     it, which the owner closes (null for a store that keeps its blocks in memory), and whether an extended mapping
///     still depends on the previous mapping owner staying alive.
/// </summary>
readonly record struct BlockMappingParts(IDisposable Owner, MemoryMappedViewAccessor View, SafeFileHandle? File = null)
{
    internal bool RetainsPreviousOwner { get; init; }
}

/// <summary>One listed store entry: its full path, length and last write time.</summary>
readonly record struct BlockStoreEntry(string Path, long Length, DateTime LastWriteTimeUtc);
