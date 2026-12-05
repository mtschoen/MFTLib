using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;

namespace MFTLib.Index;

/// <summary>
///     One block file mapped into memory. The pointer is acquired once and held for the
///     object's lifetime, so a property read is a pointer offset and touches only the pages it
///     actually reads. Named sections are a Windows broker concern and are not used here,
///     which is what keeps this type usable on Linux.
///     Writes through <see cref="BlockWriter" /> hold a <see cref="BlockAccessScope" /> for each
///     operation, and <see cref="Dispose" /> waits for outstanding scopes before unmapping, so a
///     write racing disposal either finishes against mapped memory or, when disposal began first,
///     fails with <see cref="ObjectDisposedException" />. Raw property reads are not part of that
///     guarantee: their check-then-use pattern protects a single owner, and readers are expected
///     to hold a snapshot borrow instead.
/// </summary>
sealed unsafe partial class BlockFile : IDisposable
{
    readonly MemoryMappedFile _mappedFile;
    readonly MemoryMappedViewAccessor _view;

    /// <summary>
    ///     Guards <see cref="_activeAccessCount" />, <see cref="_disposeStarted" /> and
    ///     <see cref="_accessDrained" />. A writer admitted just before disposal begins is counted
    ///     and waited for; one that arrives just after is refused. See <see cref="TryTakeAccess" />
    ///     and <see cref="Dispose" />.
    /// </summary>
    readonly Lock _accessGate = new();
    int _activeAccessCount;
    bool _disposeStarted;

    /// <summary>
    ///     Created by a <see cref="Dispose" /> that finds writer accesses outstanding, and set when
    ///     the last of them is handed back. Null while nothing is waiting, so a block disposed with
    ///     no writer inside it allocates nothing.
    /// </summary>
    ManualResetEventSlim? _accessDrained;

    // Volatile so the disposal flag and the base pointer are read and written in program order
    // across threads: without it the guards below may observe _disposed as false while already
    // seeing a null _base, or a stale cached pointer. This orders the two against each other; it
    // does not make a raw property read safe to overlap a dispose. Readers go through snapshot
    // borrows (see FileIndex.DisposeAsync); writers are serialized through BlockAccessScope.
    volatile byte* _base;
    volatile bool _disposed;

    /// <summary>
    ///     Reverse links from parent rows to their deleted children, built lazily on the first
    ///     <see cref="BlockWriter.InvalidateDeletedDescendants" /> and owned by the block so every
    ///     writer over it shares one copy: a watch creates a fresh <see cref="BlockWriter" /> per
    ///     journal batch, and per-writer links would be rebuilt for every batch. Null until built;
    ///     once built, every writer mutation keeps the links current.
    /// </summary>
    internal DeletedChildLinks? _deletedChildren;

    /// <summary>
    ///     Builds a block over a mapping whose header copy <paramref name="layout" /> was already
    ///     validated against <paramref name="length" />. Only that copy's capacities and cursors are
    ///     kept; the offsets are derived from the capacities, and the mapped header is never read.
    /// </summary>
    BlockFile(string path, long length, MemoryMappedFile mappedFile,
        MemoryMappedViewAccessor view, BlockHeader layout, RootKey root)
    {
        if (BlockLayout.TotalBlockBytes(layout.SlotCapacity, layout.NameEntryCapacity, layout.DeltaCapacity,
                layout.NamePoolCapacity) > length ||
            layout.SlotCapacity >= int.MaxValue || layout.NameEntryCapacity > BlockLayout.MaximumNameEntryCapacity ||
            layout.DeltaCapacity is 0 or >= int.MaxValue ||
            layout.NameEntryCount > layout.NameEntryCapacity ||
            layout.PostingBaseNameCount > layout.NameEntryCount || layout.PostingBaseRowCount > layout.RowCount ||
            layout.DeltaEntryCount > layout.DeltaCapacity ||
            layout.BucketCount != BlockLayout.ComputeBucketCount(layout.NameEntryCapacity) ||
            layout.RowCount > layout.SlotCapacity || layout.NamePoolUsed > layout.NamePoolCapacity)
        {
            throw new ArgumentException("The block layout does not fit the mapped view.", nameof(layout));
        }

        Path = path;
        Root = root;
        Length = length;
        _mappedFile = mappedFile;
        _view = view;
        SlotCapacity = layout.SlotCapacity;
        NamePoolCapacity = layout.NamePoolCapacity;
        NameEntryCapacity = layout.NameEntryCapacity;
        BucketCount = layout.BucketCount;
        DeltaCapacity = layout.DeltaCapacity;
        _nameEntryCount = layout.NameEntryCount;
        _postingBaseNameCount = layout.PostingBaseNameCount;
        _postingBaseRowCount = layout.PostingBaseRowCount;
        _deltaEntryCount = layout.DeltaEntryCount;
        _postingsBuilt = layout.IsComplete;
        _sequenceRegionOffset = BlockLayout.SequenceRegionOffset(layout.SlotCapacity);
        _nameEntryRegionOffset = BlockLayout.NameEntryRegionOffset(layout.SlotCapacity);
        _bucketRegionOffset = BlockLayout.BucketRegionOffset(layout.SlotCapacity, layout.NameEntryCapacity);
        _postingOffsetRegionOffset = BlockLayout.PostingOffsetRegionOffset(layout.SlotCapacity, layout.NameEntryCapacity);
        _postingRowRegionOffset = BlockLayout.PostingRowRegionOffset(layout.SlotCapacity, layout.NameEntryCapacity);
        _deltaHeadRegionOffset = BlockLayout.DeltaHeadRegionOffset(layout.SlotCapacity, layout.NameEntryCapacity);
        _deltaEntryRegionOffset = BlockLayout.DeltaEntryRegionOffset(layout.SlotCapacity, layout.NameEntryCapacity);
        _namePoolOffset = BlockLayout.NamePoolOffset(layout.SlotCapacity, layout.NameEntryCapacity, layout.DeltaCapacity);
        _rowCount = layout.RowCount;
        _namePoolUsed = layout.NamePoolUsed;
        _generation = layout.Generation;
        Hooks = new BlockHooks(this);
        byte* pointer = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        _base = pointer;
    }

    /// <summary>Bounds each native flush call so progress is reported while a large block is written out.</summary>
    internal const long FlushRangeBytes = 64L * 1024 * 1024;

    /// <summary>
    ///     Gets the path of the backing file. Its mapped contents remain available until this block
    ///     is disposed.
    /// </summary>
    public string Path { get; private set; }

    /// <summary>
    ///     Gets the fixed mapped-file length in bytes, including the header, rows, sequence
    ///     numbers, name entries, hash buckets, posting regions and name byte pool.
    /// </summary>
    public long Length { get; }

    /// <summary>
    ///     Takes one writer access, or reports that disposal has begun and the view is on its way
    ///     out. Taken under the access gate rather than through an interlocked increment so an
    ///     access can never be admitted after the disposal flag is read but before the count moves.
    /// </summary>
    internal bool TryTakeAccess()
    {
        lock (_accessGate)
        {
            if (_disposeStarted)
            {
                return false;
            }

            _activeAccessCount++;
            return true;
        }
    }

    /// <summary>Hands one writer access back, waking a dispose waiting for the last of them.</summary>
    internal void ReturnAccess()
    {
        lock (_accessGate)
        {
            _activeAccessCount--;
            if (_activeAccessCount == 0)
            {
                _accessDrained?.Set();
            }
        }
    }

    /// <summary>
    ///     Takes a writer's claim on the view for one <see cref="BlockWriter" /> operation.
    ///     Throws once disposal has begun: the view is being torn down, so a new writer is turned
    ///     away with a catchable exception rather than joined to a region that is about to be
    ///     unmapped.
    /// </summary>
    internal BlockAccessScope TakeAccess()
    {
        return new BlockAccessScope(this);
    }

    /// <summary>
    ///     Exposes the mapped header while a caller holds an access scope; callers must not retain
    ///     the returned reference after that scope ends.
    /// </summary>
    public ref BlockHeader Header
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return ref Unsafe.AsRef<BlockHeader>(_base);
        }
    }

    /// <summary>The whole row region, <see cref="SlotCapacity" /> rows long, not only the used rows.</summary>
    public Span<FileRow> Rows
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new Span<FileRow>(_base + BlockLayout.RowRegionOffset, (int)SlotCapacity);
        }
    }

    /// <summary>
    ///     True for a block this process created delete-on-close: no open outlives it and every mapping of the file
    ///     shares the page cache, so its completion needs no flush to disk.
    /// </summary>
    internal bool DeletesOnClose { get; set; }

    /// <summary>
    ///     Exposes the sequence number for every row slot, indexed by the same ordinal as
    ///     <see cref="Rows" />.
    /// </summary>
    public Span<ushort> SequenceNumbers
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new Span<ushort>(_base + _sequenceRegionOffset, (int)SlotCapacity);
        }
    }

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
        var (mappedFile, view) = OpenMapping(options.Path, FileMode.Create, length, length,
            options.DeleteOnClose ? FileOptions.DeleteOnClose : FileOptions.None);
        var block = BuildAndInitialize(options, length, mappedFile, view);
        if (options.DeleteOnClose && !OperatingSystem.IsWindows())
        {
            UnlinkWhileOpen(block, options.Path);
        }

        return block;
    }

    /// <summary>
    ///     Removes the directory entry of a delete-on-close block that is already created and mapped.
    ///     Outside Windows the runtime emulates <see cref="FileOptions.DeleteOnClose" /> by unlinking
    ///     when the handle is released, which a killed process never reaches; unlinking now leaves the
    ///     open descriptor and mapping valid and nothing for a kill to strand. The later emulated
    ///     unlink of the missing path is ignored by the runtime.
    /// </summary>
    static void UnlinkWhileOpen(BlockFile block, string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            block.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     Takes ownership of a freshly built mapping and turns it into an initialized block. If
    ///     construction throws, everything this attempt created is torn down before the exception
    ///     propagates: the view and the mapping are disposed, and the file is deleted, because
    ///     <see cref="FileMode.Create" /> has already truncated whatever was at that path and what
    ///     remains is a block with no valid header that the next <see cref="Open" /> could only
    ///     reject. Deleting matters most in cache mode, where nothing else would ever remove it:
    ///     it would sit at the canonical path and cost every later open a needless rejection.
    ///     Initializing the header only stores option values through the pointer the constructor
    ///     acquired, so it has no failure of its own to unwind.
    ///     Internal rather than private so a regression test can provoke the failure directly and
    ///     verify that neither a handle nor a file survives it.
    /// </summary>
    internal static BlockFile BuildAndInitialize(BlockFileCreateOptions options, long length,
        MemoryMappedFile mappedFile, MemoryMappedViewAccessor view)
    {
        BlockFile block;
        var header = InitialHeader(options);
        try
        {
            block = new BlockFile(options.Path, length, mappedFile, view, header, options.Root.Validated());
        }
        catch
        {
            // The constructor never returned, so nothing else owns these two yet.
            view.Dispose();
            mappedFile.Dispose();
            TryDeleteFailedCreate(options.Path, options.Diagnostics);
            throw;
        }

        block.Header = header;
        block.DeletesOnClose = options.DeleteOnClose;
        block.WriteRootKey(options.Root);
        return block;
    }

    /// <summary>
    ///     Builds a block over an already-built mapping and view without touching the header,
    ///     used by an opener (such as an elevated broker) that writes rows into a section created
    ///     by another process. <paramref name="layout" /> is the copy of the section's header that
    ///     <see cref="BlockHeader.ValidateSection" /> accepted.
    /// </summary>
    internal BlockFile(MemoryMappedFile mappedFile, MemoryMappedViewAccessor view, long length,
        BlockHeader layout)
        : this(string.Empty, length, mappedFile, view, layout, root: default)
    {
    }

    /// <summary>
    ///     Maps an existing block and validates it. A rejected block returns null with the reason
    ///     in <paramref name="validation" />, and the caller discards the file and rescans. A
    ///     missing or unreadable file reports <see cref="BlockValidationResult.WrongMagic" />
    ///     rather than throwing: "no usable block here" is one outcome with one response. Only the
    ///     slot owner, or a caller that confirmed the file is quiescent, may call this: opening a block
    ///     another index is writing is undefined and racy (see <see cref="CacheDirectory.InspectCached" />).
    /// </summary>
    public static BlockFile? Open(string path, ulong expectedVolumeSerial, out BlockValidationResult? validation)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        long length;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < BlockLayout.HeaderRegionBytes)
            {
                validation = BlockValidationResult.WrongMagic;
                return null;
            }

            length = info.Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A path the file system cannot describe (PathTooLongException is an IOException), or
            // a file the process may not describe, is "no usable block here" exactly like a
            // missing one: the caller discards it and cold-scans. See this method's summary.
            validation = BlockValidationResult.WrongMagic;
            return null;
        }

        return OpenMapped(path, expectedVolumeSerial, length, out validation);
    }

    /// <summary>
    ///     Closes the view after every writer already inside the block has left it. Admission of
    ///     new writer scopes closes first; then this waits, outside the access gate because a
    ///     writer hands its access back through that gate, for the outstanding ones, bounded by
    ///     one writer operation or journal batch (including its event path reads);
    ///     only then is the pointer released and the view unmapped, and a dump block's reader
    ///     released (a read that leased it keeps the dump open until it ends). A call after disposal has
    ///     begun returns without waiting, matching the long-standing contract that disposal is
    ///     idempotent and owned by a single disposer.
    /// </summary>
    public void Dispose()
    {
        ManualResetEventSlim? drained;
        lock (_accessGate)
        {
            if (_disposeStarted)
            {
                return;
            }

            _disposeStarted = true;
            if (_activeAccessCount > 0)
            {
                _accessDrained ??= new ManualResetEventSlim();
            }

            drained = _accessDrained;
        }

        Hooks._disposeStarted?.Invoke(drained is not null);

        // Invariant: blocks synchronously on the ManualResetEventSlim until in-flight writers drain, not on a Task.
        drained?.Wait();

        _disposed = true;
        if (_base is not null)
        {
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _base = null;
        }

        ReleaseView();
        _mappedFile.Dispose();
        drained?.Dispose();
        DumpContentReader?.Dispose();

        // File deletion follows the operating system contract. When created with
        // FileOptions.DeleteOnClose, the last handle closure removes the backing file.
    }

    static BlockFile? OpenMapped(string path, ulong expectedVolumeSerial, long length,
        out BlockValidationResult? validation)
    {
        BlockFile? block = null;
        MemoryMappedFile? mappedFile = null;
        MemoryMappedViewAccessor? view = null;
        try
        {
            (mappedFile, view) = OpenMapping(path, FileMode.Open, mappingCapacity: 0, viewLength: length,
                fileOptions: FileOptions.None);
            view.Read(0, out BlockHeader header);
            validation = BlockHeader.Validate(in header, expectedVolumeSerial, length);
            RootKey storedRoot = default;
            if (validation is null && !TryReadRootKey(view, out storedRoot))
            {
                validation = BlockValidationResult.InconsistentRegions;
            }

            if (validation is null)
            {
                block = new BlockFile(path, length, mappedFile, view, header, storedRoot);
                view = null;
                mappedFile = null;
            }

            if (validation is null)
            {
                return block;
            }

            block?.Dispose();
            return null;
        }
        catch (IOException)
        {
            block?.Dispose();
            validation = BlockValidationResult.WrongMagic;
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            // The FileStream inside OpenMapping throws this for a block file the process may not
            // open for read and write: a permission-denied cache file, or one another user owns.
            // Same outcome as a corrupt block, so the caller discards it and cold-scans.
            block?.Dispose();
            validation = BlockValidationResult.WrongMagic;
            return null;
        }
        finally
        {
            // Set only while no block owns the mapping: a rejected header, or a failed read of it.
            view?.Dispose();
            mappedFile?.Dispose();
        }
    }

    static BlockHeader InitialHeader(BlockFileCreateOptions options)
    {
        var header = default(BlockHeader);
        header.Magic = BlockLayout.Magic;
        header.FormatVersion = BlockLayout.FormatVersion;
        header.ProducerKind = options.ProducerKind;
        header.Flags = BlockFlags.None;
        header.VolumeSerial = options.VolumeSerial;
        header.RootRow = options.RootRow;
        header.SlotCapacity = options.SlotCapacity;
        header.NamePoolCapacity = options.NamePoolCapacity;
        header.NameEntryCapacity = options.NameEntryCapacity;
        header.DeltaCapacity = options.DeltaCapacity;
        header.BucketCount = BlockLayout.ComputeBucketCount(options.NameEntryCapacity);
        header.CacheTagFourCc = options.CacheTag.PackedFourCc;
        header.CacheTagVersion = options.CacheTag.Version;
        header.ScanShape = options.ScanShape;
        return header;
    }
}
