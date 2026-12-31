using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;

namespace MFTLib.Tests.Index;

delegate void HeaderMutation(ref BlockHeader header);

/// <summary>
///     Builds a small, complete block by writing rows and names directly through the mapped spans.
///     Deliberately independent of the production BlockWriter and walk producer so a failure
///     points at one component. The block lives in memory under a fresh temp directory's name (the
///     directory exists, the block file never does) unless <c>onDisk</c> is set, which a test whose
///     point is the real file passes: byte rewrites, truncation, renames or a stream opened on the path.
/// </summary>
sealed class SyntheticBlockBuilder : IDisposable
{
    readonly TempDirectory _directory = new("mftlib-index");
    readonly BlockFile _block;
    readonly MemoryBlockStore? _memoryStore;
    uint _nextRow;

    public SyntheticBlockBuilder(char driveLetter = 'T', ulong volumeSerial = 0x0BADF00D,
        uint slotCapacity = 256, uint namePoolCapacity = 4096, uint? nameEntryCapacity = null, bool onDisk = false,
        ProducerKind producerKind = ProducerKind.Walk, uint linkCapacity = 0)
    {
        try
        {
            if (!onDisk)
            {
                _memoryStore = new MemoryBlockStore(new FakeTimeProvider());
                _memoryStore.PrepareDirectory(DirectoryPath);
            }

            Drive = driveLetter;
            VolumeSerial = volumeSerial;
            BlockPath = Path.Combine(DirectoryPath, $"{driveLetter}-{volumeSerial:X16}.mlix");

            _block = BlockFile.Create(new BlockFileCreateOptions
            {
                Path = BlockPath,
                Root = new VolumeKey(driveLetter),
                VolumeSerial = volumeSerial,
                ProducerKind = producerKind,
                LinkCapacity = linkCapacity,
                SlotCapacity = slotCapacity,
                NameEntryCapacity = nameEntryCapacity ?? slotCapacity,
                NamePoolCapacity = namePoolCapacity,
                DeltaCapacity = BlockLayout.ComputeDeltaCapacity(slotCapacity),
                ScanShape = SyntheticScanShape.Default(producerKind),
                Store = Store
            });
        }
        catch
        {
            _memoryStore?.Dispose();
            _directory.Dispose();
            throw;
        }
    }

    public char Drive { get; }

    public ulong VolumeSerial { get; }

    public string DirectoryPath => _directory.Path;

    public string BlockPath { get; }

    /// <summary>The store that holds <see cref="BlockPath" />: this builder's memory store, or the file system.</summary>
    public BlockStore Store => _memoryStore ?? (BlockStore)FileBlockStore.Instance;

    /// <summary>
    ///     <paramref name="options" /> over this builder's cache directory, with the block store that holds the
    ///     block, so a production open reads it from memory when the builder keeps it there.
    /// </summary>
    public FileIndexOptions Apply(FileIndexOptions options) =>
        _memoryStore is null
            ? options with { CacheDirectory = DirectoryPath }
            : options with { CacheDirectory = DirectoryPath, BlockStore = _memoryStore };

    /// <summary>Adds the volume root at row 0. The root's parent is itself, per the format.</summary>
    public uint AddRoot(string name = "")
    {
        return AddRow(name, new RowColumns(ParentRow: 0, Flags: RowFlags.InUse | RowFlags.Directory,
            Attributes: 0, Size: 0, ModifiedTicks: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks,
            SequenceNumber: 0));
    }

    public uint AddRow(string name, in RowColumns columns)
    {
        return AddRowAt(_nextRow, name, in columns);
    }

    public uint AddRow(string name, uint parentRow, RowFlags flags, long size, DateTime modifiedUtc,
        ushort sequenceNumber)
    {
        return AddRow(name, new RowColumns(parentRow, flags, 0, size, modifiedUtc.Ticks, sequenceNumber));
    }

    public uint AddRowAt(uint rowIndex, string name, in RowColumns columns)
    {
        if (_nextRow <= rowIndex)
        {
            _nextRow = rowIndex + 1;
        }

        if (NamePool.TryGetOrAdd(_block, name, out var nameId) != WriteRefusal.None)
        {
            throw new InvalidOperationException("The synthetic name does not fit in the block.");
        }

        ref var row = ref _block.Rows[(int)rowIndex];
        row = new FileRow
        {
            ParentRow = columns.ParentRow,
            Attributes = columns.Attributes,
            Size = columns.Size,
            ModifiedTicks = columns.ModifiedTicks
        };

        // Goes through the descriptor-word helper for the same reason the production writer
        // does: the name identifier and the flags are one 64-bit value.
        FileRow.WriteDescriptorWord(ref row, nameId, columns.Flags);

        if (_block.RowCount <= rowIndex)
        {
            _block.PublishRowCount(rowIndex + 1);
        }

        return rowIndex;
    }

    /// <summary>Sets the sequence number column for a row, independent of its descriptor word.</summary>
    public void SetSequenceNumber(uint rowIndex, ushort sequenceNumber)
    {
        _block.SequenceNumbers[(int)rowIndex] = sequenceNumber;
        _block.Flush(null);
    }

    public void MutateNameDescriptor(uint rowIndex, uint nameId)
    {
        ref var row = ref _block.Rows[(int)rowIndex];
        var descriptor = FileRow.ReadDescriptorWord(in row);
        FileRow.WriteDescriptorWord(ref row, nameId, FileRow.DescriptorFlags(descriptor));
        _block.Flush(null);
    }

    /// <summary>A builder with room for a parent chain past <see cref="BlockLayout.MaximumPathDepth" /> of distinct names.</summary>
    public static SyntheticBlockBuilder ForDeepChains(char driveLetter) =>
        new(driveLetter, slotCapacity: BlockLayout.MaximumPathDepth + 64, namePoolCapacity: 1 << 18);

    public static SyntheticBlockBuilder MftShaped()
    {
        var moment = new DateTime(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc);
        var builder = new SyntheticBlockBuilder();
        builder.MutateHeader((ref header) =>
        {
            header.ProducerKind = ProducerKind.Mft;
            header.RootRow = 5;
            header.ScanShape = SyntheticScanShape.Default(ProducerKind.Mft);
        });

        builder.AddRowAt(0, "$MFT", new RowColumns(ParentRow: 0, Flags: RowFlags.InUse, Attributes: 0, Size: 0, ModifiedTicks: moment.Ticks, SequenceNumber: 0));
        builder.AddRowAt(5, ".", new RowColumns(ParentRow: 5, Flags: RowFlags.InUse | RowFlags.Directory, Attributes: 0, Size: 0, ModifiedTicks: moment.Ticks, SequenceNumber: 0));
        builder.AddRowAt(6, "documents", new RowColumns(ParentRow: 5, Flags: RowFlags.InUse | RowFlags.Directory, Attributes: 0, Size: 0, ModifiedTicks: moment.Ticks, SequenceNumber: 0));
        builder.AddRowAt(7, "notes.txt", new RowColumns(ParentRow: 6, Flags: RowFlags.InUse, Attributes: 0, Size: 99, ModifiedTicks: moment.Ticks, SequenceNumber: 0));

        builder.Complete(moment);
        return builder;
    }

    public void MutateHeader(HeaderMutation mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        mutation(ref _block.Header);
        _block.Flush(null);
    }

    public void Complete(DateTime scanTimestampUtc)
    {
        ref var header = ref _block.Header;
        var liveRowCount = 0u;
        var liveFileCount = 0u;
        for (var rowIndex = 0u; rowIndex < header.RowCount; rowIndex++)
        {
            var flags = FileRow.DescriptorFlags(
                FileRow.ReadDescriptorWord(in _block.Rows[(int)rowIndex]));
            if ((flags & RowFlags.InUse) != 0 && (flags & RowFlags.Tombstone) == 0)
            {
                liveRowCount++;
                if ((flags & RowFlags.Directory) == 0)
                {
                    liveFileCount++;
                }
            }
        }

        BlockHeader.WriteLiveCounts(ref header, liveRowCount, liveFileCount);
        PostingBuilder.Build(_block, null, CancellationToken.None);
        header.ScanTimestampTicks = scanTimestampUtc.Ticks;
        _block.PublishGeneration(1);
        header.Flags |= BlockFlags.Complete;
        _block.Flush(null);
    }

    public BlockFile? OpenForReading(out BlockValidationResult? validation)
    {
        return BlockFile.Open(Store, BlockPath, VolumeSerial, out validation);
    }

    public BlockFile OpenForWriting()
    {
        return _block;
    }

    public void Dispose()
    {
        try
        {
            _block.Dispose();
        }
        finally
        {
            _memoryStore?.Dispose();
            _directory.Dispose();
        }
    }
}
