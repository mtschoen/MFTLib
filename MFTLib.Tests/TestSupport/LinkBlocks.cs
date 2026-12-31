using MFTLib.Index;
using MFTLib.Tests.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     Synthetic MFT blocks for link tests: root record 5, folders <see cref="FolderA" /> and <see cref="FolderB" />, and
///     files from <see cref="FirstFile" />, each named <c>file-N</c> in <see cref="FolderA" /> with sequence number 3.
/// </summary>
static class LinkBlocks
{
    internal const uint Root = 5;
    internal const uint FolderA = 6;
    internal const uint FolderB = 7;
    internal const uint FirstFile = 8;
    internal const ushort FileSequence = 3;
    internal static readonly DateTime Moment = new(2026, 12, 31, 9, 0, 0, DateTimeKind.Utc);

    internal static readonly RowColumns FileColumns =
        new(FolderA, RowFlags.InUse, (uint)FileAttributes.Archive, 42, Moment.Ticks, FileSequence);

    internal static BlockFile Create(uint files = 4, uint linkCapacity = 64, uint slotCapacity = 4096,
        uint namePoolCapacity = 1 << 20, bool complete = true, string? path = null, uint? deltaCapacity = null,
        uint? nameEntryCapacity = null)
    {
        var block = TestBlocks.Create(path, ProducerKind.Mft, slotCapacity, namePoolCapacity, rootRow: Root,
            linkCapacity: linkCapacity, deltaCapacity: deltaCapacity, nameEntryCapacity: nameEntryCapacity);
        var writer = new BlockWriter(block);
        var folder = new RowColumns(Root, RowFlags.InUse | RowFlags.Directory, 0, 0, Moment.Ticks, 1);
        Accept(writer.TryWriteRow(Root, ".", folder));
        Accept(writer.TryWriteRow(FolderA, "A", folder));
        Accept(writer.TryWriteRow(FolderB, "B", folder));
        for (var file = 0u; file < files; file++)
        {
            Accept(writer.TryWriteRow(FirstFile + file, $"file-{FirstFile + file}", FileColumns));
        }

        if (complete)
        {
            writer.Complete(Moment, null);
        }

        return block;
    }

    /// <summary>Adds a link in a folder and returns its row.</summary>
    internal static uint AddLink(this BlockWriter writer, uint record, string name, uint folder = FolderB)
    {
        Accept(writer.TryAddLinkRow(record, name,
            FileColumns with { ParentRow = folder, SequenceNumber = writer.Block.FileSequenceAt(record) }, out var row));
        return row;
    }

    internal static List<uint> LinksOf(this BlockWriter writer, uint record)
    {
        var rows = new List<uint>();
        writer.CollectLinkRows(record, rows);
        return rows;
    }

    internal static bool IsFlagged(this BlockFile block, uint record) =>
        (block.RowAt(record).Flags & RowFlags.HasOtherLinks) != 0;

    internal static string NameOf(this BlockFile block, uint row) => NamePool.ReadRowName(block, row).ToString();

    /// <summary>A <see cref="Create" /> block behind a root, so handles and queries read it; owns both.</summary>
    internal sealed class LinkedRoot(uint files = 4, uint linkCapacity = 64) : IAsyncDisposable
    {
        internal RootBlock Indexed { get; } = new(new VolumeKey('T'), Create(files, linkCapacity), rootDirectoryPath: TestRootDirectory.For('T'));
        /// <summary>The path of a name in <see cref="FolderB" />, spelled for this operating system.</summary>
        internal static string PathInB(string name) => Path.Combine(TestRootDirectory.For('T'), "B", name);

        internal BlockFile Block => Indexed.Block;
        internal BlockWriter Writer => new(Indexed.Block);
        internal PinnedRootBlock Pinned => PinnedRootBlock.Current(Indexed);

        public ValueTask DisposeAsync() => new(Indexed.ReleaseNowAsync());
    }

    internal static void AssertSound(BlockFile block)
    {
        Assert.IsNull(LinkRegionIntegrity.Check(block));
        Assert.IsNull(NamePoolIntegrity.Check(block));
        if (block.PostingsBuilt)
        {
            Assert.IsNull(PostingIntegrity.Check(block));
        }
    }

    internal static void Accept(WriteRefusal refusal) => Assert.AreEqual(WriteRefusal.None, refusal);
}
