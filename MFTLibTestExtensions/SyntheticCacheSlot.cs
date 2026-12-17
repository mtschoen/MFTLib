using MFTLib.Index;

namespace MFTLibTestExtensions;

/// <summary>
///     Holds one cache slot's production owner lock without opening, validating, changing or
///     deleting the block beside it, so a test can observe how an index or a cache command treats a
///     slot that another process owns, whatever the block holds, corrupt or absent included.
///     Disposing releases ownership and leaves the lock file in place, as production does.
///     <see cref="SyntheticBlock" /> takes the same lock only for the length of one seed, edit or read.
/// </summary>
public sealed class SyntheticCacheSlot : IDisposable
{
    readonly IDisposable _owner;

    SyntheticCacheSlot(IDisposable owner, string blockPath)
    {
        _owner = owner;
        BlockPath = blockPath;
    }

    /// <summary>The canonical block file of the held slot, as <see cref="SyntheticBlock.CachedPath" /> returns it. The file may not exist.</summary>
    public string BlockPath { get; }

    /// <summary>The sibling lock file of the block: created on first acquisition, present while the slot is held, and still present after release.</summary>
    public string LockPath => LockPathFor(BlockPath);

    /// <summary>The lock file the cache keeps beside a canonical block, for asserting that a cache command leaves it in place.</summary>
    /// <param name="blockPath">The canonical block path, as <see cref="SyntheticBlock.CachedPath" /> or an inspected block's file returns it.</param>
    /// <returns>The full path of the block's lock file.</returns>
    public static string LockPathFor(string blockPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(blockPath);
        return BlockOwnerLock.LockPathFor(blockPath);
    }

    /// <summary>Takes ownership of the root's cache slot until the returned slot is disposed.</summary>
    /// <param name="cacheDirectory">The cache directory, created when missing.</param>
    /// <param name="root">The block's root key: a volume or a directory.</param>
    /// <param name="volumeSerial">The volume serial number the index reports for the volume.</param>
    /// <returns>The held slot.</returns>
    /// <exception cref="ArgumentException"><paramref name="cacheDirectory" /> is null or empty.</exception>
    /// <exception cref="InvalidOperationException">An open index or another slot already owns it.</exception>
    public static SyntheticCacheSlot Acquire(string cacheDirectory, RootKey root, ulong volumeSerial)
    {
        var blockPath = SyntheticBlock.CachedPath(cacheDirectory, root, volumeSerial);
        Directory.CreateDirectory(cacheDirectory);
        return Acquire(FileBlockStore.Instance, blockPath);
    }

    /// <summary>
    ///     Takes ownership of the root's slot in a memory cache directory until the returned slot is disposed, so an
    ///     index opened over that directory finds the slot owned as it would on disk. The lock is a name there, not a file.
    /// </summary>
    /// <param name="cache">The memory cache directory.</param>
    /// <param name="root">The block's root key: a volume or a directory.</param>
    /// <param name="volumeSerial">The volume serial number the index reports for the volume.</param>
    /// <returns>The held slot.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="cache" /> is null.</exception>
    /// <exception cref="InvalidOperationException">An open index or another slot already owns it.</exception>
    public static SyntheticCacheSlot Acquire(MemoryCacheDirectory cache, RootKey root, ulong volumeSerial)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var blockPath = SyntheticBlock.CachedPath(cache.Path, root, volumeSerial);
        cache.Store.PrepareDirectory(cache.Path);
        return Acquire(cache.Store, blockPath);
    }

    static SyntheticCacheSlot Acquire(BlockStore store, string blockPath)
    {
        var owner = store.TryAcquireOwner(blockPath) ?? throw new InvalidOperationException(
            $"The cache slot of {blockPath} is already owned. Dispose the index or slot that holds it first.");
        return new SyntheticCacheSlot(owner, blockPath);
    }

    /// <summary>Releases ownership; the lock file stays. Calling it again does nothing.</summary>
    public void Dispose()
    {
        _owner.Dispose();
    }
}
