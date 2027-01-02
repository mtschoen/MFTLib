using MFTLib;
using MFTLib.Index;

namespace MFTLibTestExtensions;

/// <summary>
///     Writes each scan through the production row writer into the section the client created, streams links when a
///     client resolves that section, and remembers the last section.
/// </summary>
sealed class RecordingBlockSectionWriter : IBlockSectionWriter, IDisposable
{
    readonly TimeProvider _timeProvider;
    readonly Func<string, BlockFile?>? _resolveSection;
    readonly MemoryBlockStore _store;

    public RecordingBlockSectionWriter(TimeProvider timeProvider, Func<string, BlockFile?>? resolveSection = null)
    {
        _timeProvider = timeProvider;
        _resolveSection = resolveSection;
        _store = new MemoryBlockStore(timeProvider);
        _store.PrepareDirectory(Path.GetTempPath());
        Block = BlockFile.Create(new BlockFileCreateOptions
        {
            Path = Path.Combine(Path.GetTempPath(), $"mft-block-section-{Guid.NewGuid():N}.bin"),
            Store = _store,
            Root = new VolumeKey('C'),
            VolumeSerial = 123,
            ProducerKind = ProducerKind.Mft,
            RootRow = 5,
            SlotCapacity = 256,
            LinkCapacity = 0,
            NameEntryCapacity = 256,
            NamePoolCapacity = 4096,
            DeltaCapacity = BlockLayout.ComputeDeltaCapacity(256),
            DeleteOnClose = true
        });
    }

    public BlockFile Block { get; }

    public string? LastSectionName { get; private set; }

    public BlockWriteResult Write(BlockSectionTarget target, UsnJournalCursor cursor, IMftSliceSource source,
        MftScanOptions scanOptions, BlockWriteReporting reporting, CancellationToken cancellationToken)
    {
        LastSectionName = target.SectionName;
        var block = _resolveSection?.Invoke(target.SectionName) ?? Block;
        if (_resolveSection is not null && reporting.LinkFrames is not null)
        {
            return MftBlockScan.WriteToBrokerBlock(block, cursor, source, scanOptions,
                reporting with { Operation = null }, cancellationToken);
        }

        return MftBlockScan.WriteToBlock(block, new BlockStamp(cursor, _timeProvider), source, scanOptions,
            reporting with { Operation = null }, cancellationToken);
    }

    public void Dispose()
    {
        Block.Dispose();
        _store.Dispose();
    }
}
