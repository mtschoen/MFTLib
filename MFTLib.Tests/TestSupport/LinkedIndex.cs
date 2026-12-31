using MFTLib.Index;
using MFTLib.Tests.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     A <see cref="FileIndex" /> open over a synthetic MFT block with a link region: root record 5, folders
///     <see cref="FolderA" /> and <see cref="FolderB" />. Files are added before <see cref="OpenAsync" />, and links
///     after it go through <see cref="Writer" />, which writes the block the index reads.
/// </summary>
sealed class LinkedIndex : IAsyncDisposable
{
    internal const uint Root = LinkBlocks.Root;
    internal const uint FolderA = LinkBlocks.FolderA;
    internal const uint FolderB = LinkBlocks.FolderB;

    readonly SyntheticBlockBuilder _builder;
    FileIndex? _index;

    internal LinkedIndex(uint slotCapacity = 4096, uint linkCapacity = 4096, char drive = 'T')
    {
        _builder = new SyntheticBlockBuilder(drive, slotCapacity: slotCapacity, namePoolCapacity: 1 << 20,
            producerKind: ProducerKind.Mft, linkCapacity: linkCapacity);
        _builder.MutateHeader((ref header) => header.RootRow = Root);
        var writer = Writer;
        var folder = new RowColumns(Root, RowFlags.InUse | RowFlags.Directory, 0, 0, LinkBlocks.Moment.Ticks, 1);
        LinkBlocks.Accept(writer.TryWriteRow(Root, ".", folder));
        LinkBlocks.Accept(writer.TryWriteRow(FolderA, "A", folder));
        LinkBlocks.Accept(writer.TryWriteRow(FolderB, "B", folder));
    }

    internal FileIndex Index => _index ?? throw new InvalidOperationException("Open the index first.");

    /// <summary>Writes the mapping the index reads once it is open, and the block under construction before.</summary>
    internal BlockWriter Writer => new(_index is null ? _builder.OpenForWriting() : _index.CurrentBlock!.Block);

    internal static RowColumns Columns(uint parent, long size = 42, ushort sequence = LinkBlocks.FileSequence) =>
        new(parent, RowFlags.InUse, (uint)FileAttributes.Archive, size, LinkBlocks.Moment.Ticks, sequence);

    internal string PathOf(params string[] names) => Path.Combine([_builder.DirectoryPath, .. names]);

    internal LinkedIndex File(uint record, string name, uint folder = FolderA, long size = 42,
        ushort sequence = LinkBlocks.FileSequence)
    {
        LinkBlocks.Accept(Writer.TryWriteRow(record, name, Columns(folder, size, sequence)));
        return this;
    }

    /// <summary>Adds a link that carries the columns of the file's record row, and returns its row.</summary>
    internal uint Link(uint record, string name, uint folder = FolderB)
    {
        var block = _index is null ? _builder.OpenForWriting() : _index.CurrentBlock!.Block;
        var row = block.RowAt(record);
        LinkBlocks.Accept(Writer.TryAddLinkRow(record, name,
            Columns(folder, row.Size, block.SequenceNumbers[(int)record]), out var link));
        return link;
    }

    internal void Remove(uint row) => LinkBlocks.Accept(Writer.MarkTombstone(row));

    internal async Task<LinkedIndex> OpenAsync()
    {
        var block = _builder.OpenForWriting();
        new BlockWriter(block).Complete(LinkBlocks.Moment, null, cancellationToken: CancellationToken.None);
        block.Flush(null);
        var options = _builder.Apply(new FileIndexOptions { CacheMode = CacheMode.ExistingOnly }).WithSyntheticRoot(
            SyntheticRoot.Create(new VolumeKey(_builder.Drive), _builder.DirectoryPath, _builder.VolumeSerial));
        _index = await FileIndex.OpenAsync(options, CancellationToken.None);
        Assert.AreEqual(RootState.Ready, _index.Status.State, _index.Status.Failure?.Message);
        return this;
    }

    internal FileEntry Entry(uint row) => FileEntry.Create(Index.CurrentBlock!, row);

    public async ValueTask DisposeAsync()
    {
        if (_index is not null)
        {
            await _index.DisposeAsync();
        }

        _builder.Dispose();
    }
}
