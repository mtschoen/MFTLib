using System.IO.MemoryMappedFiles;

namespace MFTLib.Index;

sealed unsafe partial class BlockFile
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

    /// <summary>Adds the link regions to an incomplete block that has no link rows yet.</summary>
    internal void ExtendLinkCapacity(uint finalLinkCapacity)
    {
        using var access = TakeAccess();
        ref var header = ref Header;
        if (LinkCapacity != 0 || header.IsComplete || header.LinkRowCount != 0 || header.FreeLinkRow != 0 ||
            header.LinkChangeNote != 0 || header.OpenBootIdentity != 0 || header.LinkChangeInProgress != 0)
        {
            throw new InvalidOperationException("Only an incomplete block with no link rows or link change state can be extended.");
        }

        if (finalLinkCapacity == 0)
        {
            return;
        }

        if (finalLinkCapacity > LinkLayout.LargestCapacityBeside(SlotCapacity))
        {
            throw new InvalidOperationException($"Link capacity {finalLinkCapacity} does not fit beside {SlotCapacity} record slots.");
        }

        var length = BlockLayout.TotalBlockBytes(SlotCapacity, NameEntryCapacity, DeltaCapacity, NamePoolCapacity,
            finalLinkCapacity);
        var replacement = Store.ExtendMapping(new BlockMappingParts(_mappingOwner, _view, _file), Path, length);
        byte* pointer = null;
        try
        {
            replacement.View.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        }
        catch
        {
            replacement.View.Dispose();
            replacement.Owner.Dispose();
            throw;
        }

        if (_base is not null)
        {
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _base = null;
        }

        ReleaseView();
        var previousOwner = _mappingOwner;
        _mappingOwner = replacement.RetainsPreviousOwner
            ? new MappingOwners(previousOwner, replacement.Owner)
            : replacement.Owner;
        _view = replacement.View;
        Length = length;
        _base = pointer;
        LinkCapacity = finalLinkCapacity;
        LinkBucketCount = LinkLayout.ComputeBucketCount(finalLinkCapacity);
        _postingRowRegionOffset = BlockLayout.PostingRowRegionOffset(SlotCapacity, NameEntryCapacity, DeltaCapacity,
            NamePoolCapacity, finalLinkCapacity);
        _linkRowRegionOffset = BlockLayout.LinkRegionOffset(SlotCapacity, NameEntryCapacity, DeltaCapacity,
            NamePoolCapacity);
        _linkEntryRegionOffset = _linkRowRegionOffset + LinkLayout.RowRegionBytes(finalLinkCapacity);
        _linkBucketRegionOffset = _linkEntryRegionOffset + LinkLayout.EntryRegionBytes(finalLinkCapacity);
        header = ref Header;
        header.LinkCapacity = finalLinkCapacity;
        if (!replacement.RetainsPreviousOwner)
        {
            previousOwner.Dispose();
        }
    }

    sealed class MappingOwners(IDisposable first, IDisposable second) : IDisposable
    {
        public void Dispose()
        {
            second.Dispose();
            first.Dispose();
        }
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
