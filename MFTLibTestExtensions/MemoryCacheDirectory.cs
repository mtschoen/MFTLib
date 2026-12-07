using MFTLib.Index;

namespace MFTLibTestExtensions;

/// <summary>
///     A cache directory whose blocks and owner locks live in memory instead of on disk, for tests that open
///     indexes without writing block files. <see cref="Apply" /> points an open at it; <see cref="SyntheticBlock" />
///     and <see cref="SyntheticCacheSlot" /> seed, edit and hold its slots; <see cref="InspectCached" /> and
///     <see cref="DeleteCached" /> are the cache commands over it. Everything the index relies on behaves as it does on
///     disk: a block warm-starts, an owner lock refuses a second index in this process as it would a second process,
///     a rescan publishes by rename, and deleting a mapped block leaves the open mapping readable. What only a real
///     file system can show stays on disk: cross-process ownership, access control, I/O failures and crash residue.
///     The public <see cref="CacheDirectory" /> commands, given <see cref="Path" />, see nothing here, so production
///     code that calls them still needs a real directory. Dispose after every index opened over it.
/// </summary>
public sealed class MemoryCacheDirectory : IDisposable
{
    readonly MemoryBlockStore _store;

    /// <summary>
    ///     Creates a memory cache directory under a unique name that never exists on disk. Like a cache directory on
    ///     disk, it comes into being when an index opens over it or a block or slot is first seeded in it.
    /// </summary>
    /// <param name="timeProvider">The clock that stamps each stored block's last write time; null uses the system clock.</param>
    public MemoryCacheDirectory(TimeProvider? timeProvider = null)
    {
        _store = new MemoryBlockStore(timeProvider ?? TimeProvider.System);
        Path = System.IO.Path.GetFullPath(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"mftlib-memory-cache-{Guid.NewGuid():N}"));
    }

    /// <summary>
    ///     The directory's name: the <see cref="FileIndexOptions.CacheDirectory" /> that <see cref="Apply" /> sets and
    ///     the parent of every block path <see cref="SyntheticBlock" /> returns for it. Nothing is created at this path.
    /// </summary>
    public string Path { get; }

    internal BlockStore Store => _store;

    /// <summary>
    ///     Returns <paramref name="options" /> that keep blocks here: <see cref="FileIndexOptions.CacheDirectory" /> is
    ///     <see cref="Path" />, and every block the open creates, the private and the <see cref="CacheMode.Disabled" />
    ///     scratch blocks included, is in memory.
    /// </summary>
    /// <param name="options">The options to open with.</param>
    /// <returns>A copy of <paramref name="options" /> over this cache directory.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options" /> is null.</exception>
    public FileIndexOptions Apply(FileIndexOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options with { CacheDirectory = Path, BlockStore = _store };
    }

    /// <summary>
    ///     <see cref="CacheDirectory.InspectCached(string, IEnumerable{RootKey}?, Action{CachedBlockRejection}?)" />
    ///     over the blocks held here.
    /// </summary>
    /// <param name="roots">Root keys to include, or null for all. The default key is rejected.</param>
    /// <param name="rejectedFile">Receives each rejected entry, as the file-system command reports it.</param>
    /// <returns>One status per cached block.</returns>
    public IReadOnlyList<CachedBlockStatus> InspectCached(IEnumerable<RootKey>? roots = null,
        Action<CachedBlockRejection>? rejectedFile = null) =>
        CacheDirectory.InspectCached(_store, Path, roots, rejectedFile);

    /// <summary>
    ///     <see cref="CacheDirectory.DeleteCached(string, IEnumerable{RootKey}?)" /> over the blocks held here. An
    ///     outcome is Deleted or InUse; Failed needs a file system that refuses.
    /// </summary>
    /// <param name="roots">Root keys to include, or null for all. The default key is rejected.</param>
    /// <returns>One result per selected cached block.</returns>
    public IReadOnlyList<CachedBlockDeletionResult> DeleteCached(IEnumerable<RootKey>? roots = null) =>
        CacheDirectory.DeleteCached(_store, Path, roots, null);

    /// <summary>Drops every block and lock. Indexes still open keep the blocks they mapped until they are disposed.</summary>
    public void Dispose() => _store.Dispose();
}
