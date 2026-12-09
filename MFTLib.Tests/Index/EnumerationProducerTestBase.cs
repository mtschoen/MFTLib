using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     The fixture tree and the block-producing helper shared by the enumeration producer cases. The tree is in memory
///     unless a class turns <see cref="IndexTreeTestBase.UsesMemoryTree" /> off to exercise the real file system.
/// </summary>
public abstract class EnumerationProducerTestBase : IndexTreeTestBase
{
    /// <summary>True for the cases that read a tree held in memory; a class whose point is the real file system turns it off.</summary>
    protected override bool UsesMemoryTree => true;

    private protected string _treeRoot = null!;

    [TestInitialize]
    public void Initialize()
    {
        _treeRoot = TreeRoot;
        CacheStore.PrepareDirectory(CacheDirectoryPath);
        AddDirectory(Path.Combine(_treeRoot, "Documents", "Projects"));
        AddDirectory(Path.Combine(_treeRoot, "Pictures"));
        AddFile(Path.Combine(_treeRoot, "Documents", "Projects", "report.pdf"), 100);
        AddFile(Path.Combine(_treeRoot, "Pictures", "holiday.jpg"), 50);
    }

    /// <summary>What the producer reads: the in-memory tree, or the file system.</summary>
    private protected IDirectorySource Source =>
        UsesMemoryTree ? MemoryTree : FileSystemDirectorySource.Instance;

    /// <summary>Adds a directory, and any missing ones above it, to the tree the producer reads.</summary>
    private protected void AddDirectory(string path)
    {
        if (UsesMemoryTree)
        {
            MemoryTree.AddDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path);
        }
    }

    /// <summary>Adds a file of <paramref name="length" /> bytes, and any missing directories above it, to the tree the producer reads.</summary>
    private protected void AddFile(string path, int length = 1)
    {
        if (UsesMemoryTree)
        {
            MemoryTree.AddFile(path, length);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, new string('x', length));
        }
    }

    private protected string TreePath(params string[] parts) => Path.Combine([_treeRoot, .. parts]);

    private protected async Task AssertProduced(DirectoryWalkOptions walk, string[] present, string[] absent, string? rootDirectory = null)
    {
        foreach (var maximumWorkers in new[] { 1, 2 })
        {
            var snapshot = Produce(out _, directoryWalk: walk, rootDirectory: rootDirectory, maximumWorkers: maximumWorkers);
            try
            {
                foreach (var path in present)
                {
                    Assert.IsTrue(EnumerationLookupTestAccess.FindByPath(snapshot, path).HasValue, $"{path} must be a row");
                }

                foreach (var path in absent)
                {
                    Assert.IsFalse(EnumerationLookupTestAccess.FindByPath(snapshot, path).HasValue, $"{path} must not be a row");
                }
            }
            finally
            {
                await snapshot.ReleaseNowAsync();
            }
        }
    }

    private protected int _blockId;

    private protected RootBlock[] Produce(out BlockFile block,
        DirectoryWalkOptions? directoryWalk = null, string? rootDirectory = null, int maximumWorkers = int.MaxValue)
    {
        var root = rootDirectory ?? _treeRoot;
        // aislop-ignore-next-line dotnet/IDISP001 -- ownership moves to the returned RootBlock snapshot, which callers release via ReleaseNowAsync
        var createdBlock = TestBlocks.Create(
            Path.Combine(CacheDirectoryPath, $"T-{Interlocked.Increment(ref _blockId):D8}.mlix"), store: CacheStore,
            slotCapacity: 4096, namePoolCapacity: 1048576, volumeSerial: 1);
        var created = (Block: createdBlock, Writer: new BlockWriter(createdBlock));
        block = created.Block;
        var producer = new EnumerationProducer(new EnumerationProducerOptions
        {
            RootDirectory = root,
            Root = new VolumeKey('T'),
            DirectoryWalk = DirectoryWalkOptions.Admit(directoryWalk ?? new DirectoryWalkOptions()),
            DirectorySource = Source
        });

        using var lease = EnumerationWalkLimit.EnterAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        producer.Produce(created.Writer, progress: null, lease, CancellationToken.None, maximumWorkers);
        created.Writer.Complete(new DateTime(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc), null, cancellationToken: TestContext.CancellationToken);
        return [new RootBlock(new VolumeKey('T'), block, rootDirectoryPath: root)];
    }

    public TestContext TestContext { get; set; } = null!;
}
