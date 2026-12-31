using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     Creates unseeded blocks; the caller owns the returned mapping. A path under a <see cref="MemoryBlockDirectory" />
///     is held in that directory's memory store, a block with no path in the shared anonymous one; any other path is a file.
/// </summary>
static class TestBlocks
{
    public static BlockFile Create(string? path = null,
        ProducerKind producer = ProducerKind.Walk,
        uint slotCapacity = 64, uint namePoolCapacity = 512, uint? nameEntryCapacity = null,
        ulong volumeSerial = 0x0BADF00D, uint rootRow = 0,
        bool? deleteOnClose = null, CacheTag cacheTag = default, ulong scanShape = 0, uint? deltaCapacity = null,
        BlockStore? store = null, uint linkCapacity = 0)
        => BlockFile.Create(Options(path, producer, slotCapacity, namePoolCapacity, nameEntryCapacity,
            volumeSerial, rootRow, deleteOnClose, cacheTag, scanShape, deltaCapacity, store, linkCapacity));

    public static BlockFileCreateOptions Options(string? path = null,
        ProducerKind producer = ProducerKind.Walk,
        uint slotCapacity = 64, uint namePoolCapacity = 512, uint? nameEntryCapacity = null,
        ulong volumeSerial = 0x0BADF00D, uint rootRow = 0,
        bool? deleteOnClose = null, CacheTag cacheTag = default, ulong scanShape = 0, uint? deltaCapacity = null,
        BlockStore? store = null, uint linkCapacity = 0)
        => new()
        {
            Path = path ?? Path.Combine(Path.GetTempPath(), $"mftlib-block-{Guid.NewGuid():N}.mlix"),
            Root = SeededBlocks.RootFor(path),
            VolumeSerial = volumeSerial,
            ProducerKind = producer,
            SlotCapacity = slotCapacity,
            NameEntryCapacity = nameEntryCapacity ?? slotCapacity,
            NamePoolCapacity = namePoolCapacity,
            DeltaCapacity = deltaCapacity ?? BlockLayout.ComputeDeltaCapacity(slotCapacity),
            LinkCapacity = linkCapacity,
            RootRow = rootRow,
            DeleteOnClose = deleteOnClose ?? (path is null),
            CacheTag = cacheTag,
            ScanShape = scanShape,
            Store = store ?? (path is null ? MemoryBlockDirectory.Anonymous : MemoryBlockDirectory.StoreFor(path) ?? FileBlockStore.Instance)
        };

    /// <summary>Where the cache stores the block for a root and volume serial.</summary>
    public static string CanonicalPath(string directory, RootKey root, ulong volumeSerial) =>
        Path.Combine(directory, BlockFile.BlockFileName(root, volumeSerial));

    public static string WriteCache(string directory, char letter,
        ulong volumeSerial = 0x0BADF00D,
        ProducerKind producer = ProducerKind.Walk,
        Action<BlockFile>? mutate = null, BlockStore? store = null)
    {
        var path = CanonicalPath(directory, new VolumeKey(letter), volumeSerial);
        using var block = Create(path, producer, slotCapacity: 8, namePoolCapacity: 4096,
            volumeSerial: volumeSerial, rootRow: producer == ProducerKind.Mft ? 5u : 0u, store: store);
        var writer = new BlockWriter(block);
        var columns = new RowColumns(0, RowFlags.InUse, 0, 0, 0, 0);
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(0, directory, columns));
        if (producer == ProducerKind.Mft)
        {
            Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(5, "not-the-drive-root", columns));
        }
        writer.Complete(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), null);
        mutate?.Invoke(block);
        block.Flush(null);
        return path;
    }

    public static string WriteInvalidCache(string directory, char letter, ulong volumeSerial = 1)
    {
        var path = CanonicalPath(directory, new VolumeKey(letter), volumeSerial);
        File.WriteAllText(path, "deliberately invalid block content");
        return path;
    }
}
