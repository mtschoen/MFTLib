using MFTLib.Index;

namespace MFTLibTestExtensions;

/// <summary>
///     Seeds, edits and reads cache blocks so a test needs no knowledge of the block format.
///     Each operation on a cache slot holds the slot's owner lock for its duration and throws
///     <see cref="InvalidOperationException" /> when an open index owns the slot: close the
///     index first.
/// </summary>
public static class SyntheticBlock
{
    /// <summary>The deepest path the index resolves. A parent chain longer than this makes path resolution throw <see cref="InvalidDataException" />, so a test of that limit builds a chain one row longer.</summary>
    public static int MaximumPathDepth => BlockLayout.MaximumPathDepth;

    /// <summary>The file an index looks for when it warm-starts a root, so a seeded block is adopted only at this path.</summary>
    /// <param name="cacheDirectory">The cache directory the index is opened over.</param>
    /// <param name="root">The block's root key: a volume or a directory.</param>
    /// <param name="volumeSerial">The volume serial number the index reports for the volume.</param>
    /// <returns>The full path of the root's block file.</returns>
    public static string CachedPath(string cacheDirectory, RootKey root, ulong volumeSerial)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheDirectory);
        return Path.Combine(cacheDirectory, BlockFile.BlockFileName(root, volumeSerial));
    }

    /// <summary>
    ///     Writes a complete block into the root's cache slot, closes it and returns its path.
    ///     Capacity is planned from the rows, with headroom for later edits.
    /// </summary>
    /// <param name="cacheDirectory">The cache directory, created when missing.</param>
    /// <param name="root">The block's root key: a volume or a directory.</param>
    /// <param name="volumeSerial">The volume serial number stamped into the header.</param>
    /// <param name="options">The header values.</param>
    /// <param name="rows">The rows to write, including the root row named by <see cref="SyntheticBlockOptions.RootRow" />.</param>
    /// <returns>The full path of the block file.</returns>
    public static string WriteCached(string cacheDirectory, RootKey root, ulong volumeSerial,
        SyntheticBlockOptions options, IEnumerable<SyntheticRow> rows)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(rows);
        var path = CachedPath(cacheDirectory, root, volumeSerial);
        Directory.CreateDirectory(cacheDirectory);
        return WriteCached(FileBlockStore.Instance, path, root, volumeSerial, options, rows);
    }

    /// <summary>
    ///     Writes a complete block into the root's slot of a memory cache directory, closes it and returns its path
    ///     there, as <see cref="WriteCached(string, RootKey, ulong, SyntheticBlockOptions, IEnumerable{SyntheticRow})" />
    ///     does on disk.
    /// </summary>
    /// <param name="cache">The memory cache directory.</param>
    /// <param name="root">The block's root key: a volume or a directory.</param>
    /// <param name="volumeSerial">The volume serial number stamped into the header.</param>
    /// <param name="options">The header values.</param>
    /// <param name="rows">The rows to write, including the root row named by <see cref="SyntheticBlockOptions.RootRow" />.</param>
    /// <returns>The block's path in <paramref name="cache" />, which exists only there.</returns>
    public static string WriteCached(MemoryCacheDirectory cache, RootKey root, ulong volumeSerial,
        SyntheticBlockOptions options, IEnumerable<SyntheticRow> rows)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(rows);
        var path = CachedPath(cache.Path, root, volumeSerial);
        cache.Store.PrepareDirectory(cache.Path);
        return WriteCached(cache.Store, path, root, volumeSerial, options, rows);
    }

    /// <summary>Opens an existing block, runs <paramref name="edit" />, rebuilds its posting base, flushes and closes it.</summary>
    /// <param name="blockPath">The block file, as returned by <see cref="WriteCached(string, RootKey, ulong, SyntheticBlockOptions, IEnumerable{SyntheticRow})" /> or <see cref="CachedPath" />.</param>
    /// <param name="volumeSerial">The volume serial number the block was written for.</param>
    /// <param name="edit">The edit; the editor is valid only until it returns.</param>
    /// <exception cref="InvalidOperationException">The block is missing, fails validation, or is owned by an open index.</exception>
    public static void Edit(string blockPath, ulong volumeSerial, Action<SyntheticBlockEditor> edit) =>
        Edit(FileBlockStore.Instance, blockPath, volumeSerial, edit);

    /// <summary>
    ///     Edits a block held in a memory cache directory, as
    ///     <see cref="Edit(string, ulong, Action{SyntheticBlockEditor})" /> edits one on disk.
    /// </summary>
    /// <param name="cache">The memory cache directory that holds the block.</param>
    /// <param name="blockPath">The block's path there, as <see cref="WriteCached(MemoryCacheDirectory, RootKey, ulong, SyntheticBlockOptions, IEnumerable{SyntheticRow})" /> returns it.</param>
    /// <param name="volumeSerial">The volume serial number the block was written for.</param>
    /// <param name="edit">The edit; the editor is valid only until it returns.</param>
    /// <exception cref="InvalidOperationException">The block is missing, fails validation, or is owned by an open index.</exception>
    public static void Edit(MemoryCacheDirectory cache, string blockPath, ulong volumeSerial,
        Action<SyntheticBlockEditor> edit)
    {
        ArgumentNullException.ThrowIfNull(cache);
        Edit(cache.Store, blockPath, volumeSerial, edit);
    }

    /// <summary>Reads every row in use, tombstones included and free slots left out, in row order.</summary>
    /// <param name="blockPath">The block file.</param>
    /// <param name="volumeSerial">The volume serial number the block was written for.</param>
    /// <returns>The rows as they are stored.</returns>
    /// <exception cref="InvalidOperationException">The block is missing, fails validation, or is owned by an open index.</exception>
    internal static IReadOnlyList<SyntheticRow> ReadRows(string blockPath, ulong volumeSerial) =>
        ReadRows(FileBlockStore.Instance, blockPath, volumeSerial);

    /// <summary>Reads the rows of a block held in a memory cache directory, as <see cref="ReadRows(string, ulong)" /> does on disk.</summary>
    internal static IReadOnlyList<SyntheticRow> ReadRows(MemoryCacheDirectory cache, string blockPath,
        ulong volumeSerial) => ReadRows(cache.Store, blockPath, volumeSerial);

    /// <summary>Reads the header of an existing block, through the same validation and slot lock as <see cref="ReadRows(string, ulong)" />.</summary>
    /// <param name="blockPath">The block file.</param>
    /// <param name="volumeSerial">The volume serial number the block was written for.</param>
    /// <returns>The producer, row count and cache tag the header stores.</returns>
    /// <exception cref="InvalidOperationException">The block is missing, fails validation, or is owned by an open index.</exception>
    internal static SyntheticRootHeader ReadHeader(string blockPath, ulong volumeSerial) =>
        ReadHeader(FileBlockStore.Instance, blockPath, volumeSerial);

    /// <summary>Reads the header of a block held in a memory cache directory, as <see cref="ReadHeader(string, ulong)" /> does on disk.</summary>
    internal static SyntheticRootHeader ReadHeader(MemoryCacheDirectory cache, string blockPath,
        ulong volumeSerial) => ReadHeader(cache.Store, blockPath, volumeSerial);

    static string WriteCached(BlockStore store, string path, RootKey root, ulong volumeSerial,
        SyntheticBlockOptions options, IEnumerable<SyntheticRow> rows)
    {
        using var owner = AcquireSlot(store, path);
        using var block = Build(new Placement(store, path, false), root, volumeSerial, options, rows);
        return path;
    }

    static void Edit(BlockStore store, string blockPath, ulong volumeSerial, Action<SyntheticBlockEditor> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        RequireExists(store, blockPath);
        using var owner = AcquireSlot(store, blockPath);
        using var block = OpenExisting(store, blockPath, volumeSerial);
        var editor = new SyntheticBlockEditor(block);
        try
        {
            edit(editor);
        }
        finally
        {
            editor.Close();
        }

        // An edit can rewrite names, so the posting base is rebuilt to cover the rows as they now stand.
        using (block.TakeAccess())
        {
            PostingBuilder.Build(block, null, CancellationToken.None);
        }

        block.Flush(null);
    }

    static List<SyntheticRow> ReadRows(BlockStore store, string blockPath, ulong volumeSerial)
    {
        RequireExists(store, blockPath);
        using var owner = AcquireSlot(store, blockPath);
        using var block = OpenExisting(store, blockPath, volumeSerial);
        var rows = new List<SyntheticRow>();
        for (var row = 0u; row < block.Header.RowCount; row++)
        {
            if (block.RowAt(row).IsInUse)
            {
                rows.Add(ReadRow(block, row));
            }
        }

        return rows;
    }

    static SyntheticRootHeader ReadHeader(BlockStore store, string blockPath, ulong volumeSerial)
    {
        RequireExists(store, blockPath);
        using var owner = AcquireSlot(store, blockPath);
        using var block = OpenExisting(store, blockPath, volumeSerial);
        return SyntheticRootHeader.From(block);
    }

    /// <summary>
    ///     Creates the block file at <paramref name="path" />, writes the rows and the header
    ///     values, and returns the open handle. Internal because the handle is not public surface:
    ///     the MFTLib tests transfer it to an index.
    /// </summary>
    internal static BlockFile Build(string path, RootKey root, ulong volumeSerial, bool deleteOnClose,
        SyntheticBlockOptions options, IEnumerable<SyntheticRow> rows, BlockStore store) =>
        Build(new Placement(store, path, deleteOnClose), root, volumeSerial, options, rows);

    /// <summary>Creates the block a producer request names, in the request's store, as <see cref="SyntheticMftProducer" /> does.</summary>
    internal static BlockFile Build(MftBlockProduceRequest request, SyntheticBlockOptions options,
        IEnumerable<SyntheticRow> rows) =>
        Build(new Placement(request.Store, request.BlockPath, request.DeleteOnClose), request.Volume,
            request.VolumeSerial, options, rows);

    /// <summary>Where a synthetic block is created: its store, its name there, and whether it deletes on close.</summary>
    readonly record struct Placement(BlockStore Store, string Path, bool DeleteOnClose);

    static BlockFile Build(Placement placement, RootKey root, ulong volumeSerial, SyntheticBlockOptions options,
        IEnumerable<SyntheticRow> rows)
    {
        var planned = rows as IReadOnlyList<SyntheticRow> ?? rows.ToList();
        var highestRow = planned.Count == 0 ? 0u : planned.Max(row => row.Row);
        var nameBytes = planned.Sum(row => (long)row.Name.Length * sizeof(char));
        var slotCapacity = BlockLayout.ComputeSlotCapacity(Math.Max(highestRow, options.RootRow) + 1);
        // Synthetic names are arbitrary, so the pool also covers the worst case of every name stored as UTF-16.
        var namePoolCapacity = Math.Max(BlockLayout.ComputeNamePoolCapacity(slotCapacity),
            checked((uint)BlockLayout.AlignUp(nameBytes, BlockLayout.PageSize)));
        var capacities = options.Capacities ?? new BlockCapacities(slotCapacity, slotCapacity, namePoolCapacity,
            BlockLayout.ComputeDeltaCapacity(slotCapacity));
        var block = BlockFile.Create(new BlockFileCreateOptions
        {
            Path = placement.Path,
            Root = root,
            VolumeSerial = volumeSerial,
            ProducerKind = options.ProducerKind,
            RootRow = options.RootRow,
            SlotCapacity = capacities.SlotCapacity,
            NameEntryCapacity = capacities.NameEntryCapacity,
            NamePoolCapacity = capacities.NamePoolCapacity,
            DeltaCapacity = capacities.DeltaCapacity,
            LinkCapacity = capacities.LinkCapacity,
            DeleteOnClose = placement.DeleteOnClose,
            Store = placement.Store,
            CacheTag = options.CacheTag,
            ScanShape = options.ResolveScanShape()
        });
        try
        {
            options.Created?.Invoke(block);
            var writer = new BlockWriter(block);
            foreach (var row in planned)
            {
                WriteRow(writer, row);
            }

            writer.SetJournalCursor(options.JournalCursor.ToProduction());
            writer.Complete(options.ScanTimestamp, null);
            return block;
        }
        catch
        {
            block.Dispose();
            throw;
        }
    }

    internal static void WriteRow(BlockWriter writer, SyntheticRow row)
    {
        var flags = row.IsFree ? RowFlags.None : RowFlags.InUse;
        if (row.IsDirectory)
        {
            flags |= RowFlags.Directory;
        }

        if (row.IsTombstone)
        {
            flags |= RowFlags.Tombstone;
        }

        if (row.Size is null)
        {
            flags |= RowFlags.SizeUnknown;
        }

        if (row.IsLastWriteTimeUnknown)
        {
            flags |= RowFlags.LastWriteTimeUnknown;
        }

        var columns = new RowColumns(row.ParentRow, flags, (uint)row.Attributes, row.Size ?? 0,
            row.IsLastWriteTimeUnknown ? 0 : row.LastWriteTime.Ticks, row.SequenceNumber);
        if (writer.TryWriteRow(row.Row, row.Name, columns) != WriteRefusal.None)
        {
            throw new InvalidOperationException(
                $"Row {row.Row} ({row.Name}) does not fit the block's capacity.");
        }
    }

    internal static SyntheticRow ReadRow(BlockFile block, uint row)
    {
        ref readonly var stored = ref block.RowAt(row);
        return new SyntheticRow(row, NamePool.ReadRowName(block, row).ToString(), stored.ParentRow)
        {
            IsDirectory = stored.IsDirectory,
            IsTombstone = stored.IsDeleted,
            Attributes = (FileAttributes)stored.Attributes,
            Size = stored.SizeKnown ? stored.Size : null,
            LastWriteTime = stored.ModifiedUtc,
            IsLastWriteTimeUnknown = !stored.LastWriteTimeKnown,
            SequenceNumber = block.FileSequenceAt(row)
        };
    }

    static IDisposable AcquireSlot(BlockStore store, string blockPath)
    {
        return store.TryAcquireOwner(blockPath) ?? throw new InvalidOperationException(
            $"The block {blockPath} is owned by an open index. Dispose the index before seeding, editing or reading it.");
    }

    static void RequireExists(BlockStore store, string blockPath)
    {
        if (!store.Exists(blockPath))
        {
            throw new InvalidOperationException($"The block {blockPath} does not exist.");
        }
    }

    static BlockFile OpenExisting(BlockStore store, string blockPath, ulong volumeSerial)
    {
        return BlockFile.Open(store, blockPath, volumeSerial, out var validation) ?? throw new InvalidOperationException(
            $"The block {blockPath} failed validation: {validation}.");
    }
}
