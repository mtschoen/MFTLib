using System.IO.MemoryMappedFiles;

namespace MFTLib.Index;

sealed partial class BlockFile
{
    /// <summary>
    ///     Creates and maps a new empty block whose layout is sized from <paramref name="options" />.
    /// </summary>
    /// <param name="options">Capacity, identity, and path settings for the new block.</param>
    /// <returns>A writable mapped block owned by the caller.</returns>
    public static BlockFile Create(BlockFileCreateOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var length = BlockLayout.TotalBlockBytes(options.SlotCapacity, options.NameEntryCapacity, options.DeltaCapacity,
            options.NamePoolCapacity, options.LinkCapacity);
        return BuildAndInitialize(options, length,
            options.Store.CreateMapping(options.Path, length, options.DeleteOnClose));
    }

    static BlockHeader InitialHeader(BlockFileCreateOptions options)
    {
        var header = default(BlockHeader);
        header.Magic = BlockLayout.Magic;
        header.FormatVersion = BlockLayout.FormatVersion;
        header.ProducerKind = options.ProducerKind;
        header.Flags = options.HoldsEveryName ? BlockFlags.HoldsEveryName : BlockFlags.None;
        header.VolumeSerial = options.VolumeSerial;
        header.RootRow = options.RootRow;
        header.SlotCapacity = options.SlotCapacity;
        header.NamePoolCapacity = options.NamePoolCapacity;
        header.NameEntryCapacity = options.NameEntryCapacity;
        header.DeltaCapacity = options.DeltaCapacity;
        header.LinkCapacity = options.LinkCapacity;
        header.BucketCount = BlockLayout.ComputeBucketCount(options.NameEntryCapacity);
        header.CacheTagFourCc = options.CacheTag.PackedFourCc;
        header.CacheTagVersion = options.CacheTag.Version;
        header.ScanShape = options.ScanShape;
        return header;
    }

    /// <summary>
    ///     Unmaps the view. Disposing a writable <see cref="MemoryMappedViewAccessor" /> first calls
    ///     <c>FlushViewOfFile</c> over the whole view, a synchronous write of every dirty page. A
    ///     delete-on-close block is never read back from disk (every mapping of its file shares the
    ///     page cache), so its view handle is disposed alone: that only unmaps, and the lazy writer
    ///     owns the dirty pages. A block in a store that persists nothing is unmapped the same way. Every other block
    ///     keeps the accessor's flushing disposal.
    /// </summary>
    void ReleaseView()
    {
        Hooks._viewReleased?.Invoke(FlushesOnCompletion);
        if (!FlushesOnCompletion)
        {
            _view.SafeMemoryMappedViewHandle.Dispose();
            return;
        }

        _view.Dispose();
    }
}
