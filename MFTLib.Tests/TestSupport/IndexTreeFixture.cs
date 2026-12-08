using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     A tree to walk and a cache directory. The cache is in memory unless the test's point is the real file
///     (<c>diskCache</c>); the tree is real unless <c>memoryTree</c> is set. A memory cache's or memory tree's name
///     must never reach the disk: disposal deletes a directory created under it and throws, so a test that
///     bypasses <see cref="Options" /> and writes through the file system is caught and given a real one instead.
/// </summary>
sealed class IndexTreeFixture : IDisposable
{
    readonly TempDirectory? _tree;
    readonly MemoryDirectoryTree? _memoryTree;
    readonly List<MemoryDirectoryTree> _extraTrees = [];
    readonly TempDirectory? _diskCache;
    readonly MemoryCacheDirectory? _memoryCache;

    public string TreeRoot => _memoryTree?.RootPath ?? _tree!.Path;

    /// <summary>The in-memory tree the walk reads; throws for a fixture whose tree is on disk.</summary>
    internal MemoryDirectoryTree Tree =>
        _memoryTree ?? throw new InvalidOperationException("This fixture walks a real tree on disk.");

    public string CacheDirectory => _memoryCache?.Path ?? _diskCache!.Path;

    /// <summary>The store that holds <see cref="CacheDirectory" />: the memory cache's, or the file system.</summary>
    internal BlockStore CacheStore => _memoryCache?.Store ?? BlockStore.Files;

    /// <summary>The memory cache directory; throws for a fixture whose cache is on disk.</summary>
    public MemoryCacheDirectory MemoryCache =>
        _memoryCache ?? throw new InvalidOperationException("This fixture keeps its cache on disk.");

    public IndexTreeFixture(bool seedDocuments = true, bool diskCache = false, bool memoryTree = false)
    {
        if (memoryTree)
        {
            // Named like a temp directory, never created: nothing may reach the disk under it.
            _memoryTree = new MemoryDirectoryTree(Path.Join(Path.GetTempPath(), $"mftlib-memory-tree-{Guid.NewGuid():N}"));
        }
        else
        {
            _tree = new TempDirectory("mftlib-tree");
        }

        if (diskCache)
        {
            _diskCache = new TempDirectory("mftlib-cache", create: false);
        }
        else
        {
            _memoryCache = new MemoryCacheDirectory(new FakeTimeProvider());
        }

        try
        {
            if (seedDocuments && _memoryTree is { } seededTree)
            {
                seededTree.AddFile(Path.Combine(TreeRoot, "Documents", "readme.md"), length: 5);
            }
            else if (seedDocuments)
            {
                var documents = Path.Combine(TreeRoot, "Documents");
                Directory.CreateDirectory(documents);
                File.WriteAllText(Path.Combine(documents, "readme.md"), "hello");
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    ///     Another in-memory tree, for a test that opens a second root beside <see cref="TreeRoot" />; point that root's options
    ///     at it with <c>DirectorySource</c>. Like the first tree it names no directory on the disk.
    /// </summary>
    internal MemoryDirectoryTree AddMemoryTree()
    {
        var tree = new MemoryDirectoryTree(Path.Join(Path.GetTempPath(), $"mftlib-memory-tree-{Guid.NewGuid():N}"));
        _extraTrees.Add(tree);
        return tree;
    }

    /// <summary>Options that open the drive letter as a synthetic volume rooted at <see cref="TreeRoot" />.</summary>
    public FileIndexOptions Options(char drive = 'T', ulong volumeSerial = 0x0BADF00D,
        ProducerSelection producer = ProducerSelection.WalkOnly, CacheMode? cacheMode = null) =>
        WithTree(WithCache(SyntheticVolumeFacts.Apply(new FileIndexOptions
        {
            Root = new VolumeKey(drive),
            Producer = producer,
            CacheMode = cacheMode
        }, volumeSerial, volume: new VolumeKey(drive), volumeRootDirectory: TreeRoot)));

    /// <summary>Points <paramref name="options" /> at this fixture's in-memory tree, for the walk and the root's presence; a real tree needs nothing.</summary>
    internal FileIndexOptions WithTree(FileIndexOptions options) =>
        _memoryTree is { } tree
            ? options with { DirectorySource = tree }
            : options;

    /// <summary>Points <paramref name="options" /> at this fixture's cache directory, in memory or on disk.</summary>
    public FileIndexOptions WithCache(FileIndexOptions options) =>
        _memoryCache is { } memory ? memory.Apply(options) : options with { CacheDirectory = _diskCache!.Path };

    public void Dispose()
    {
        try
        {
            _diskCache?.Dispose();
            if (_memoryCache is { } memory)
            {
                memory.Dispose();
                MemoryCacheGuard.RequireNothingOnDisk(memory);
            }
        }
        finally
        {
            _tree?.Dispose();
        }

        RequireNothingOnDisk();
    }

    /// <summary>Fails a test that wrote through the file system under the memory tree's name, which no walk reads.</summary>
    void RequireNothingOnDisk()
    {
        foreach (var name in _extraTrees.Select(tree => tree.RootPath).Concat(_memoryTree is null ? [] : [TreeRoot]))
        {
            if (Directory.Exists(name))
            {
                Directory.Delete(name, recursive: true);
                throw new InvalidOperationException(
                    $"A test wrote to the real file system under the memory tree's name '{name}'; give it a real tree.");
            }
        }
    }
}
