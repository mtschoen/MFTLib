using System.Collections.Concurrent;
using MFTLib.Index;
using Microsoft.Extensions.Time.Testing;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     A directory name whose blocks live in a <see cref="MemoryBlockStore" />, for a test class that builds blocks
///     with <see cref="TestBlocks" /> and does not test the file store. It replaces a <see cref="TempDirectory" />:
///     <see cref="TestBlocks.Create" /> and <see cref="TestBlocks.Options" /> find the store from the path's directory,
///     so a block created under <see cref="Path" /> never reaches the disk. Reopen a block with
///     <see cref="Store" />, not <c>BlockFile.Open(path, ...)</c>. The name is never created: disposal deletes a
///     directory a test made there and throws, so a test that wrote through the file system fails.
/// </summary>
sealed class MemoryBlockDirectory : IDisposable
{
    static readonly ConcurrentDictionary<string, MemoryBlockStore> Stores = new(StringComparer.Ordinal);

    /// <summary>
    ///     The store behind a block created without a path, which deletes itself on close and so never holds a name:
    ///     it lives in memory and is shared, since nothing it creates outlives its mapping.
    /// </summary>
    internal static readonly BlockStore Anonymous = CreateAnonymous();

    readonly MemoryBlockStore _store = new(new FakeTimeProvider());

    public MemoryBlockDirectory(string prefix = "mftlib-memory-blocks")
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        _store.PrepareDirectory(Path);
        Stores[Path] = _store;
    }

    public string Path { get; }

    static MemoryBlockStore CreateAnonymous()
    {
        var store = new MemoryBlockStore(new FakeTimeProvider());
        store.PrepareDirectory(System.IO.Path.GetTempPath());
        return store;
    }

    /// <summary>The store that holds every block under <see cref="Path" />.</summary>
    public BlockStore Store => _store;

    /// <summary>The store that holds <paramref name="path" />'s block: its memory directory's, or null for a file path.</summary>
    internal static BlockStore? StoreFor(string? path)
    {
        if (path is null)
        {
            return null;
        }

        for (var directory = System.IO.Path.GetDirectoryName(path); directory is not null;
             directory = System.IO.Path.GetDirectoryName(directory))
        {
            if (Stores.TryGetValue(directory, out var store))
            {
                store.PrepareDirectory(System.IO.Path.GetDirectoryName(path)!);
                return store;
            }
        }

        return null;
    }

    public void Dispose()
    {
        Stores.TryRemove(Path, out _);
        _store.Dispose();
        if (!Directory.Exists(Path))
        {
            return;
        }

        Directory.Delete(Path, recursive: true);
        throw new InvalidOperationException(
            $"The memory block directory's name {Path} was created on disk: the test bypassed the memory store. " +
            "Create blocks through TestBlocks, or give the test a TempDirectory when the real file is its point.");
    }
}
