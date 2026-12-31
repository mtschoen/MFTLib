using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;

namespace MFTLib.Index;

/// <summary>
///     Client-created, file-backed named memory-mapped sections over block files. The non-elevated
///     client creates the named section and initializes its header, then the elevated broker opens
///     the section by name and writes rows directly into it, so the cold scan and the cache save
///     are one act. Section names are unqualified and session-local.
/// </summary>
static class NamedBlockSection
{
    /// <summary>Creates an initialized block and the lifetime of its published section name.</summary>
    /// <remarks>
    ///     The returned Lifetime is not an independent resource: it is the very
    ///     <see cref="MemoryMappedFile" /> instance already passed to
    ///     <see cref="BlockFile.BuildAndInitialize" /> and stored by the returned
    ///     <see cref="BlockFile" />, which is an owner-confirmed design rather than an oversight.
    ///     Disposing the Lifetime early only unpublishes the named section, preventing further
    ///     opens by name; it does not tear down the mapping, because the Block's own view
    ///     accessor holds its own reference and Windows keeps a memory-mapped section alive while
    ///     any view of it remains mapped. The Block also disposes this same
    ///     <see cref="MemoryMappedFile" /> in its own Dispose, which is safe because a second
    ///     dispose of an already-disposed safe handle is a no-op. Disposing the Lifetime also closes the block's file
    ///     handle, so a section another process filled is marked complete
    ///     (<see cref="BlockFile.CommitAndMarkComplete" />) before the Lifetime goes.
    /// </remarks>
    [SupportedOSPlatform("windows")]
    public static (BlockFile Block, IDisposable Lifetime) Create(BlockFileCreateOptions options, string sectionName)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(sectionName);

        var length = BlockLayout.TotalBlockBytes(options.SlotCapacity, options.NameEntryCapacity, options.DeltaCapacity,
            options.NamePoolCapacity, options.LinkCapacity);
        var (owner, view, file) = options.Store.CreateNamedMapping(options.Path, length, options.DeleteOnClose,
            sectionName, options.Diagnostics);
        return (BlockFile.BuildAndInitialize(options, length, new BlockMappingParts(owner, view, file)), owner);
    }

    /// <summary>
    ///     Opens a client-created section for writing. The whole section is mapped, so the view's
    ///     length is the section's own size rather than anything its header claims. One private copy
    ///     of the header is then validated against that length, and the block is built from the
    ///     copy alone: a process that rewrites the shared header afterwards cannot move the regions
    ///     the block writes into. The block has no handle to the file under the section, so completing it flushes the
    ///     view and leaves the complete flag to the section's creator (<see cref="BlockFile.FlushThenMarkComplete" />).
    /// </summary>
    /// <exception cref="InvalidDataException">The section's header does not describe a block that exactly fills it.</exception>
    [SupportedOSPlatform("windows")]
    public static BlockFile OpenExisting(string sectionName, bool deleteOnClose)
    {
        ArgumentException.ThrowIfNullOrEmpty(sectionName);

        var mappedFile = MemoryMappedFile.OpenExisting(sectionName, MemoryMappedFileRights.ReadWrite);
        MemoryMappedViewAccessor? view = null;
        try
        {
            view = mappedFile.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);
            var length = view.Capacity;
            view.Read(0, out BlockHeader layout);
            if (BlockHeader.ValidateSection(in layout, length) is { } validation)
            {
                throw RejectedSection(sectionName, validation);
            }

            var block = new BlockFile(mappedFile, view, length, layout) { DeletesOnClose = deleteOnClose };
            mappedFile = null;
            view = null;
            return block;
        }
        finally
        {
            view?.Dispose();
            mappedFile?.Dispose();
        }
    }

    static InvalidDataException RejectedSection(string sectionName, BlockValidationResult validation)
    {
        return new InvalidDataException($"Block section '{sectionName}' was rejected: {validation}.");
    }

    public static string BuildSectionName(VolumeKey volume)
    {
        return BlockSectionNaming.Prefix + volume + "-" + Guid.NewGuid().ToString("N");
    }
}
