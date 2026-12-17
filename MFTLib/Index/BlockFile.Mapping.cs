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
            options.NamePoolCapacity);
        var (mappingOwner, view) = options.Store.CreateMapping(options.Path, length, options.DeleteOnClose);
        return BuildAndInitialize(options, length, mappingOwner, view);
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
