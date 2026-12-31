using System.IO.MemoryMappedFiles;
using MFTLib.Index;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     A <see cref="BlockStore" /> that forwards every call to <paramref name="inner" /> except a rename or deletion a
///     test chose to fail: the operating system refusing a file operation, simulated where the index meets the store.
///     Each rule sees the paths and returns the exception to throw, or null to let the call through.
/// </summary>
sealed class FaultingBlockStore(BlockStore inner) : BlockStore
{
    /// <summary>Decides whether a rename from the first path to the second fails, and with what.</summary>
    public Func<string, string, Exception?>? FailMove { get; set; }

    /// <summary>Decides whether deleting the path fails, and with what.</summary>
    public Func<string, Exception?>? FailDelete { get; set; }

    /// <summary>
    ///     Decides whether reading the path's length fails, and with what. It runs on the caller's thread before the
    ///     read, so a test can also hold the caller there.
    /// </summary>
    public Func<string, Exception?>? FailTryGetLength { get; set; }

    /// <summary>Decides whether mapping the existing block at the path fails, and with what.</summary>
    public Func<string, Exception?>? FailOpenMapping { get; set; }

    public Func<string, long, Exception?>? FailExtendMapping { get; set; }

    /// <summary>Observes a successfully opened mapping without taking its ownership.</summary>
    public Action<MemoryMappedViewAccessor>? MappingOpened { get; set; }

    /// <summary>Decides whether reading the start of the block at the path fails, and with what.</summary>
    public Func<string, Exception?>? FailTryReadStart { get; set; }

    /// <summary>Observes an attempt to take a canonical owner lock, even when the store refuses it.</summary>
    public Action<string>? OwnerLockAttempted { get; set; }

    internal override bool PersistsBlocks => inner.PersistsBlocks;

    /// <summary>Decides whether creating or securing the cache directory fails, and with what.</summary>
    public Func<string, Exception?>? FailPrepareDirectory { get; set; }

    internal override void PrepareDirectory(string directory)
    {
        if (FailPrepareDirectory?.Invoke(directory) is { } failure)
        {
            throw failure;
        }

        inner.PrepareDirectory(directory);
    }

    internal override bool DirectoryExists(string directory) => inner.DirectoryExists(directory);

    internal override bool Exists(string path) => inner.Exists(path);

    internal override void RequireExists(string path) => inner.RequireExists(path);

    internal override long? TryGetLength(string path) =>
        FailTryGetLength?.Invoke(path) is { } failure ? throw failure : inner.TryGetLength(path);

    internal override BlockMappingParts CreateMapping(string path, long length, bool deleteOnClose) =>
        inner.CreateMapping(path, length, deleteOnClose);

    internal override BlockMappingParts OpenMapping(string path, long length)
    {
        if (FailOpenMapping?.Invoke(path) is { } failure)
        {
            throw failure;
        }

        var mapping = inner.OpenMapping(path, length);
        try
        {
            MappingOpened?.Invoke(mapping.View);
            return mapping;
        }
        catch
        {
            mapping.View.Dispose();
            mapping.Owner.Dispose();
            throw;
        }
    }

    internal override BlockMappingParts ExtendMapping(BlockMappingParts current, string path, long length) =>
        FailExtendMapping?.Invoke(path, length) is { } failure
            ? throw failure
            : inner.ExtendMapping(current, path, length);

    internal override void Move(string source, string destination)
    {
        if (FailMove?.Invoke(source, destination) is { } failure)
        {
            throw failure;
        }

        inner.Move(source, destination);
    }

    internal override void Delete(string path)
    {
        if (FailDelete?.Invoke(path) is { } failure)
        {
            throw failure;
        }

        inner.Delete(path);
    }

    internal override IEnumerable<BlockStoreEntry> EnumerateEntries(string directory, string pattern) =>
        inner.EnumerateEntries(directory, pattern);

    internal override IDisposable? TryAcquireOwner(string canonicalBlockPath)
    {
        OwnerLockAttempted?.Invoke(canonicalBlockPath);
        return inner.TryAcquireOwner(canonicalBlockPath);
    }

    internal override bool TryReadStart(string path, Span<byte> page) =>
        FailTryReadStart?.Invoke(path) is { } failure ? throw failure : inner.TryReadStart(path, page);
}
