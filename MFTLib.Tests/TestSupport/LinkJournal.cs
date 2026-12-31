using System.Runtime.InteropServices;
using MFTLib.Index;
using MFTLib.Tests.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     A synthetic MFT block that holds every name, behind a mutator: root 5, folders <see cref="FolderA" />,
///     <see cref="FolderB" /> and <see cref="FolderC" />, <c>$Extend\$Deleted</c> at <see cref="Deleted" />, and files the
///     test seeds from <see cref="FirstFile" />. It numbers the records it applies, so a journal position means one record.
/// </summary>
sealed class LinkJournal : IDisposable
{
    internal const uint Root = 5;
    internal const uint FolderA = 6;
    internal const uint FolderB = 7;
    internal const uint FolderC = 8;
    internal const uint Extend = 11;
    internal const uint Deleted = 12;
    internal const uint FirstFile = 16;

    /// <summary>The live rows of a block with no file.</summary>
    internal const uint Folders = 6;

    internal const long Size = 42;
    internal const ulong JournalIdentifier = 7;
    const ulong VolumeSerial = 0x0BADF00D;
    const string FileName = "T-000000000BADF00D.mlix";

    internal static readonly DateTime Moment = new(2026, 12, 31, 9, 0, 0, DateTimeKind.Utc);
    internal static readonly JournalFileReference Linked = new(FirstFile, 3);

    readonly MemoryBlockDirectory _directory = new("mftlib-link-journal");
    RootBlock _root;
    string _path;
    long _nextUsn = 1000;

    internal LinkJournal(uint linkCapacity = 64, uint slotCapacity = 64, uint? deltaCapacity = null,
        uint namePoolCapacity = 1 << 16, bool holdsEveryName = true)
    {
        _path = PathOf(FileName);
        _root = RootOver(BlockFile.Create(TestBlocks.Options(_path, ProducerKind.Mft, slotCapacity,
            namePoolCapacity, nameEntryCapacity: 1024, rootRow: Root, deltaCapacity: deltaCapacity ?? 1024,
            linkCapacity: linkCapacity) with
        { HoldsEveryName = holdsEveryName }));
        var folder = new RowColumns(Root, RowFlags.InUse | RowFlags.Directory, 0, 0, Moment.Ticks, 1);
        LinkBlocks.Accept(Writer.TryWriteRow(Root, ".", folder));
        LinkBlocks.Accept(Writer.TryWriteRow(FolderA, "A", folder));
        LinkBlocks.Accept(Writer.TryWriteRow(FolderB, "B", folder));
        LinkBlocks.Accept(Writer.TryWriteRow(FolderC, "C", folder));
        LinkBlocks.Accept(Writer.TryWriteRow(Extend, "$Extend", folder));
        LinkBlocks.Accept(Writer.TryWriteRow(Deleted, "$Deleted", folder with { ParentRow = Extend }));
        Writer.Complete(Moment, null);
    }

    internal BlockFile Block => _root.Block;
    internal BlockWriter Writer => new(Block);
    internal RootBlock Indexed => _root;

    internal static JournalLink InA(string name) => new(FolderA, name);
    internal static JournalLink InB(string name) => new(FolderB, name);
    internal static JournalLink Pending(string name) => new(Deleted, name);

    internal static string PathOfLink(JournalLink link) => Path.Combine(TestRootDirectory.For('T'),
        link.ParentRecordNumber switch { FolderA => "A", FolderB => "B", FolderC => "C", _ => Path.Combine("$Extend", "$Deleted") },
        link.Name);

    /// <summary>Writes a file's names: the first at its record number, the others as link rows.</summary>
    internal void Seed(JournalFileReference file, params JournalLink[] names)
    {
        var record = (uint)file.RecordNumber;
        for (var index = 0; index < names.Length; index++)
        {
            var columns = new RowColumns((uint)names[index].ParentRecordNumber, RowFlags.InUse,
                (uint)FileAttributes.Archive, Size, Moment.Ticks, file.SequenceNumber);
            LinkBlocks.Accept(index == 0
                ? Writer.TryWriteRow(record, names[index].Name, columns)
                : Writer.TryAddLinkRow(record, names[index].Name, columns, out _));
        }
    }

    /// <summary>The records with consecutive USNs, following every record numbered before.</summary>
    internal UsnJournalEntry[] Number(params IEnumerable<UsnJournalEntry>[] records) =>
        [.. records.SelectMany(sequence => sequence).Select(record => JournalEntries.Create(record.RecordNumber,
            _nextUsn++, record.FileName, record.Reason, record.FileAttributes, record.ParentRecordNumber,
            record.SequenceNumber, record.TimestampUtc))];

    /// <summary>Numbers and applies records as one batch, and describes the events.</summary>
    internal string[] Apply(params IEnumerable<UsnJournalEntry>[] records) => Describe(ApplyNumbered(Number(records)));

    /// <summary>Applies already numbered records as one batch.</summary>
    internal IReadOnlyList<FileChange> ApplyNumbered(IReadOnlyList<UsnJournalEntry> records) =>
        new JournalMutator(Writer).ApplyWhole(_root, records, JournalIdentifier,
            records.Count == 0 ? _nextUsn : records[^1].Usn + 1);

    internal JournalApplyResult ApplyUntilRefusal(IReadOnlyList<UsnJournalEntry> records) =>
        new JournalMutator(Writer).ApplyUntilRefusal(_root, records, 0,
            new UsnJournalCursor(JournalIdentifier, records[^1].Usn + 1));

    internal static string[] Describe(IEnumerable<FileChange> changes) =>
    [
        .. changes.Select(change => $"{change.Kind} {Relative(change.Path)}" +
                                    (change.PreviousPath is null ? "" : $" from {Relative(change.PreviousPath)}"))
    ];

    static string Relative(string? path) => path is null
        ? "<no path>"
        : Path.GetRelativePath(TestRootDirectory.For('T'), path).Replace('\\', '/');

    /// <summary>The names the file's rows show, sorted; a delete-pending name shows the path it had, in brackets.</summary>
    internal string[] NamesOf(ulong record)
    {
        var rows = Writer.LinksOf((uint)record);
        if (Block.RowAt((uint)record) is { IsInUse: true } first && (first.Flags & RowFlags.Tombstone) == 0)
        {
            rows.Add((uint)record);
        }

        return [.. rows.Select(NameOfRow).Order(StringComparer.Ordinal)];
    }

    string NameOfRow(uint row)
    {
        var name = Block.NameOf(row);
        return Block.RowAt(row).IsDeleted
            ? $"[{Relative(name)}]"
            : Relative(PathOfLink(new JournalLink(Block.RowAt(row).ParentRow, name)));
    }

    internal (uint Rows, uint Files) LiveCounts => BlockHeader.ReadLiveCounts(in Block.Header);

    /// <summary>Closes the block and opens it again from its stored bytes, as a restarted process does.</summary>
    internal void Reopen()
    {
        _root.Mapped.ReleaseUnborrowed();
        _root = RootOver(BlockFile.Open(_directory.Store, _path, VolumeSerial, out var validation) ??
                         throw new AssertFailedException($"The block was rejected: {validation}."));
    }

    /// <summary>Replaces the block with a larger copy, as the watch does after a refusal.</summary>
    internal void Grow(WriteRefusal reason)
    {
        using var references = NameReferences.Count(Block);
        var plan = WatchGrowthPlan.Plan(WatchGrowthPlan.CapacitiesOf(Block), Block.RowCount, reason, 0, references.Usage);
        var grown = RootOver(TestBlocks.Create(producer: ProducerKind.Mft, slotCapacity: plan.Capacities.SlotCapacity,
            namePoolCapacity: plan.Capacities.NamePoolCapacity, nameEntryCapacity: plan.Capacities.NameEntryCapacity,
            rootRow: Root, linkCapacity: plan.Capacities.LinkCapacity, deltaCapacity: plan.Capacities.DeltaCapacity));
        BlockCopier.CopyCompacting(Block, grown.Block, references, CancellationToken.None);
        _root.Mapped.ReleaseUnborrowed();
        _root = grown;
    }

    /// <summary>The block's bytes now: what a process killed here leaves, since the mapping's pages outlive it.</summary>
    internal byte[] TakeImage()
    {
        var length = Block.Length;
        var bytes = new byte[length];
        var parts = _directory.Store.OpenMapping(_path, length);
        using (parts.Owner)
        using (parts.View)
        {
            parts.View.ReadArray(0, bytes, 0, bytes.Length);
        }

        return bytes;
    }

    /// <summary>
    ///     Replaces the block with the one an open finds in <paramref name="image" />, or returns why the open rejects it
    ///     and keeps the block. The image's open mark is cleared, so a machine that cannot name its boot opens it too:
    ///     these images are about the rows.
    /// </summary>
    internal BlockValidationResult? TryRestart(byte[] image)
    {
        var path = PathOf($"killed-{Guid.NewGuid():N}.mlix");
        var parts = _directory.Store.CreateMapping(path, image.Length, deleteOnClose: false);
        using (parts.Owner)
        using (parts.View)
        {
            parts.View.WriteArray(0, image, 0, image.Length);
            parts.View.Write(Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.OpenBootIdentity)).ToInt64(), 0ul);
        }

        if (BlockFile.Open(_directory.Store, path, VolumeSerial, out var validation) is not { } block)
        {
            _directory.Store.Delete(path);
            return validation;
        }

        _root.Mapped.ReleaseUnborrowed();
        _directory.Store.Delete(_path);
        _path = path;
        _root = RootOver(block);
        return null;
    }

    /// <summary>Applies records with a hook on every store, and returns the image after each one.</summary>
    internal List<byte[]> ApplyRecordingEveryStore(IReadOnlyList<UsnJournalEntry> records)
    {
        List<byte[]> images = [TakeImage()];
        var writer = Writer;
        writer.Hooks._stored = () => images.Add(TakeImage());
        new JournalMutator(writer).ApplyWhole(_root, records, JournalIdentifier, records[^1].Usn + 1);
        writer.Hooks._stored = null;
        return images;
    }

    internal void AssertSound() => LinkBlocks.AssertSound(Block);

    static RootBlock RootOver(BlockFile block) =>
        new(new VolumeKey('T'), block, rootDirectoryPath: TestRootDirectory.For('T'));

    string PathOf(string name) => Path.Combine(_directory.Path, name);

    public void Dispose()
    {
        _root.Mapped.ReleaseUnborrowed();
        _directory.Dispose();
    }
}
