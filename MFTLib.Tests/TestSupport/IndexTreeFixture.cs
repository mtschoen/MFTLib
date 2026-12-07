using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     A real tree to walk and a cache directory, in memory unless the test's point is the real file
///     (<c>diskCache</c>). A memory cache's name must never reach the disk: disposal deletes a directory created
///     under it and throws, so a test that bypasses <see cref="Options" /> and writes through the file system is
///     caught and given a disk cache instead.
/// </summary>
sealed class IndexTreeFixture : IDisposable
{
    readonly TempDirectory _tree;
    readonly TempDirectory? _diskCache;
    readonly MemoryCacheDirectory? _memoryCache;

    public string TreeRoot => _tree.Path;

    public string CacheDirectory => _memoryCache?.Path ?? _diskCache!.Path;

    /// <summary>The store that holds <see cref="CacheDirectory" />: the memory cache's, or the file system.</summary>
    internal BlockStore CacheStore => _memoryCache?.Store ?? BlockStore.Files;

    /// <summary>The memory cache directory; throws for a fixture whose cache is on disk.</summary>
    public MemoryCacheDirectory MemoryCache =>
        _memoryCache ?? throw new InvalidOperationException("This fixture keeps its cache on disk.");

    public IndexTreeFixture(bool seedDocuments = true, bool diskCache = false)
    {
        _tree = new TempDirectory("mftlib-tree");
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
            if (seedDocuments)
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

    /// <summary>Options that open the drive letter as a synthetic volume rooted at <see cref="TreeRoot" />.</summary>
    public FileIndexOptions Options(char drive = 'T', ulong volumeSerial = 0x0BADF00D,
        ProducerSelection producer = ProducerSelection.WalkOnly, CacheMode? cacheMode = null) =>
        WithCache(SyntheticVolumeFacts.Apply(new FileIndexOptions
        {
            Root = new VolumeKey(drive),
            Producer = producer,
            CacheMode = cacheMode
        }, volumeSerial, volume: new VolumeKey(drive), volumeRootDirectory: TreeRoot));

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
            _tree.Dispose();
        }
    }
}
