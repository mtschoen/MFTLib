using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>The fixture tree and the block-producing helper shared by the enumeration producer cases.</summary>
public abstract class EnumerationProducerTestBase : IndexTreeTestBase
{
    private protected string _treeRoot = null!;

    [TestInitialize]
    public void Initialize()
    {
        _treeRoot = TreeRoot;
        CacheStore.PrepareDirectory(CacheDirectoryPath);
        Directory.CreateDirectory(Path.Combine(_treeRoot, "Documents", "Projects"));
        Directory.CreateDirectory(Path.Combine(_treeRoot, "Pictures"));
        File.WriteAllText(Path.Combine(_treeRoot, "Documents", "Projects", "report.pdf"), new string('x', 100));
        File.WriteAllText(Path.Combine(_treeRoot, "Pictures", "holiday.jpg"), new string('y', 50));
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
            DirectoryWalk = DirectoryWalkOptions.Admit(directoryWalk ?? new DirectoryWalkOptions())
        });

        using var lease = EnumerationWalkLimit.EnterAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        producer.Produce(created.Writer, progress: null, lease, CancellationToken.None, maximumWorkers);
        created.Writer.Complete(new DateTime(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc), null);
        return [new RootBlock(new VolumeKey('T'), block, rootDirectoryPath: root)];
    }

    public TestContext TestContext { get; set; } = null!;
}
