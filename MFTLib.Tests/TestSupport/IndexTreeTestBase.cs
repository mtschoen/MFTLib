using MFTLib.Index;
using MFTLib.Tests.Index;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.TestSupport;

/// <summary>Owns one tree and deferred cache directory for each test instance.</summary>
[TestClass]
public abstract class IndexTreeTestBase : IDisposable
{
    private IndexTreeFixture? _fixture;

    private protected IndexTreeFixture Fixture => _fixture!;

    protected string TreeRoot => Fixture.TreeRoot;
    private protected MemoryDirectoryTree MemoryTree => Fixture.Tree;

    /// <summary>Another in-memory tree beside <see cref="MemoryTree" />, for a second root; see <see cref="IndexTreeFixture.AddMemoryTree" />.</summary>
    private protected MemoryDirectoryTree AddMemoryTree() => Fixture.AddMemoryTree();
    protected string CacheDirectoryPath => Fixture.CacheDirectory;
    protected MemoryCacheDirectory MemoryCache => Fixture.MemoryCache;
    private protected BlockStore CacheStore => Fixture.CacheStore;
    /// <summary>The paths of the cache directory's entries matching <paramref name="pattern" />, or none when it does not exist.</summary>
    private protected string[] CacheFiles(string pattern = "*") =>
        CacheStore.DirectoryExists(CacheDirectoryPath)
            ? [.. CacheStore.EnumerateEntries(CacheDirectoryPath, pattern).Select(entry => entry.Path)]
            : [];

    /// <summary>Stores bytes with no block header at <paramref name="path" /> in the cache directory.</summary>
    private protected void WriteInvalidBlock(string path)
    {
        CacheStore.PrepareDirectory(CacheDirectoryPath);
        var (owner, view, _) = CacheStore.CreateMapping(path, BlockLayout.PageSize, deleteOnClose: false);
        view.Dispose();
        owner.Dispose();
    }

    /// <summary>Every byte stored at <paramref name="path" /> in the cache directory, read while it may still be mapped.</summary>
    private protected byte[] ReadCachedBytes(string path)
    {
        var length = CacheStore.TryGetLength(path) ?? throw new FileNotFoundException(path);
        var (owner, view, _) = CacheStore.OpenMapping(path, length);
        using (owner)
        using (view)
        {
            var bytes = new byte[length];
            view.ReadArray(0, bytes, 0, bytes.Length);
            return bytes;
        }
    }

    protected ulong UniqueVolumeSerial { get; private set; }
    protected virtual bool SeedDocuments => true;

    /// <summary>True for a class whose point is the real block file: its cache directory is on disk, not in memory.</summary>
    protected virtual bool UsesDiskCache => false;

    /// <summary>True for a class that walks a tree held in memory: <see cref="TreeRoot" /> names no directory on the disk, and the tree is edited through <see cref="MemoryTree" />.</summary>
    protected virtual bool UsesMemoryTree => false;

    [TestInitialize]
    public void InitializeIndexTree()
    {
        UniqueVolumeSerial = TestVolumeSerial.GetNext();
        _fixture = new IndexTreeFixture(SeedDocuments, UsesDiskCache, UsesMemoryTree);
    }

    public virtual void Dispose()
    {
        _fixture?.Dispose();
        GC.SuppressFinalize(this);
    }
}
