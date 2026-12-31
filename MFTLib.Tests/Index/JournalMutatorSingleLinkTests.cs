using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     What the journal does today to a file with one link, fed the record sequences NTFS was observed to write
///     (<see cref="ObservedJournalSequences" />): one row at the file's record number follows it, and no other row
///     appears. Issue 1823 changes the multi-link rules and must leave all of this as it is. Held-handle delete is
///     pinned by the delete-pending tests of <see cref="JournalMutatorTests" />, and record reuse through handles by
///     <see cref="FileEntryIncarnationTests" />.
/// </summary>
[TestClass]
public sealed class JournalMutatorSingleLinkTests : IDisposable
{
    const uint RootRecord = 5;
    const uint DocumentsRecord = 6;
    const uint NotesRecord = 7;
    const uint ArchiveRecord = 8;
    const uint CreatedRecord = 9;
    const long NotesSize = 99;

    static readonly DateTime Moment = new(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc);
    static readonly JournalFileReference Notes = new(NotesRecord, 4);
    static readonly JournalLink NotesLink = new(DocumentsRecord, "notes.txt");

    readonly MemoryBlockDirectory _directory = new("mftlib-single-link");

    public TestContext TestContext { get; set; } = null!;

    public void Dispose() => _directory.Dispose();

    string BlockPath => Path.Combine(_directory.Path, "T-000000000BADF00D.mlix");

    static string Under(params string[] parts) => Path.Combine([TestRootDirectory.For('T'), .. parts]);

    [TestMethod]
    [DataRow(100, DisplayName = "one batch")]
    [DataRow(1, DisplayName = "one record per batch")]
    [DataRow(2, DisplayName = "batches split inside a rename pair")]
    public async Task CreateRenameMoveDeleteAndReuse_FollowTheFileInItsRecordsRow(int recordsPerBatch)
    {
        var (block, rootBlock) = CreateTree();
        RootBlock[] snapshot = [rootBlock];
        try
        {
            var created = new JournalFileReference(CreatedRecord, 2);
            var first = new JournalLink(DocumentsRecord, "report.txt");
            var renamed = first with { Name = "final.txt" };
            var moved = renamed with { ParentRecordNumber = ArchiveRecord };
            var reused = new JournalFileReference(CreatedRecord, 3);
            var rowCountBefore = block.Header.RowCount;
            var liveRowsBefore = block.Header.LiveRowCount;

            var changes = Apply(rootBlock, recordsPerBatch,
            [
                .. ObservedJournalSequences.Create(created, first),
                .. ObservedJournalSequences.Rename(created, first, renamed),
                .. ObservedJournalSequences.Move(created, renamed, ArchiveRecord),
                .. ObservedJournalSequences.RemoveLastLink(created, moved),
                .. ObservedJournalSequences.Create(reused, new JournalLink(DocumentsRecord, "next.txt"))
            ]);

            Assert.AreSequenceEqual(
                new (FileChangeKind, string?, string?)[]
                {
                    (FileChangeKind.Created, Under("documents", "report.txt"), null),
                    (FileChangeKind.Renamed, Under("documents", "final.txt"), Under("documents", "report.txt")),
                    (FileChangeKind.Renamed, Under("archive", "final.txt"), Under("documents", "final.txt")),
                    (FileChangeKind.Deleted, Under("archive", "final.txt"), null),
                    (FileChangeKind.Created, Under("documents", "next.txt"), null)
                },
                changes.Select(change => (change.Kind, change.Path, change.PreviousPath)).ToArray());
            AssertRow(block, CreatedRecord, new JournalLink(DocumentsRecord, "next.txt"), 3,
                RowFlags.InUse | RowFlags.SizeUnknown | RowFlags.LastWriteTimeUnknown);
            Assert.AreEqual(Math.Max(rowCountBefore, CreatedRecord + 1), block.Header.RowCount);
            Assert.AreEqual(liveRowsBefore + 1, block.Header.LiveRowCount);
            Assert.AreSequenceEqual(["next.txt", "notes.txt"], FileNames(rootBlock, includeDeleted: true));
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    [DataRow(DocumentsRecord, "renamed.txt", 3, DisplayName = "rename, one batch")]
    [DataRow(DocumentsRecord, "renamed.txt", 1, DisplayName = "rename, one record per batch")]
    [DataRow(ArchiveRecord, "notes.txt", 3, DisplayName = "move, one batch")]
    [DataRow(ArchiveRecord, "notes.txt", 1, DisplayName = "move, one record per batch")]
    [DataRow(DocumentsRecord, "Notes.TXT", 3, DisplayName = "case-only rename, one batch")]
    [DataRow(DocumentsRecord, "Notes.TXT", 1, DisplayName = "case-only rename, one record per batch")]
    public async Task RenamingAScannedFile_MovesItsOneRowAndKeepsItsObservations(uint parent, string name,
        int recordsPerBatch)
    {
        var (block, rootBlock) = CreateTree();
        RootBlock[] snapshot = [rootBlock];
        try
        {
            var to = new JournalLink(parent, name);
            var rowCountBefore = block.Header.RowCount;
            var liveRowsBefore = block.Header.LiveRowCount;

            var change = Apply(rootBlock, recordsPerBatch,
                ObservedJournalSequences.Rename(Notes, NotesLink, to)).Single();

            Assert.AreEqual(FileChangeKind.Renamed, change.Kind);
            Assert.AreEqual(Under(parent == ArchiveRecord ? "archive" : "documents", name), change.Path);
            Assert.AreEqual(Under("documents", "notes.txt"), change.PreviousPath);
            AssertRow(block, NotesRecord, to, Notes.SequenceNumber, RowFlags.InUse);
            Assert.AreEqual(NotesSize, block.Rows[(int)NotesRecord].Size);
            Assert.AreEqual(Moment.Ticks, block.Rows[(int)NotesRecord].ModifiedTicks);
            Assert.AreEqual(rowCountBefore, block.Header.RowCount);
            Assert.AreEqual(liveRowsBefore, block.Header.LiveRowCount);
            Assert.AreSequenceEqual([name], FileNames(rootBlock, includeDeleted: true));
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task RenamePairSplitByARestart_StillEndsAsOneRenamedRow()
    {
        var to = new JournalLink(ArchiveRecord, "moved.txt");
        var records = ObservedJournalSequences.Rename(Notes, NotesLink, to);
        var (_, firstRootBlock) = CreateTree();
        RootBlock[] firstSnapshot = [firstRootBlock];
        try
        {
            Assert.IsEmpty(Apply(firstRootBlock, 1, records[..1]));
            firstRootBlock.Block.Flush(null);
        }
        finally
        {
            await firstSnapshot.ReleaseNowAsync();
        }

        var (block, rootBlock) = Reopen();
        RootBlock[] snapshot = [rootBlock];
        try
        {
            var change = Apply(rootBlock, 2, records[1..]).Single();

            Assert.AreEqual(FileChangeKind.Renamed, change.Kind);
            Assert.AreEqual(Under("archive", "moved.txt"), change.Path);
            Assert.AreEqual(Under("documents", "notes.txt"), change.PreviousPath);
            AssertRow(block, NotesRecord, to, Notes.SequenceNumber, RowFlags.InUse);
            Assert.AreSequenceEqual(["moved.txt"], FileNames(rootBlock, includeDeleted: true));
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    /// <summary>A crash can replay records the block already applied; the rows end where the first pass left them.</summary>
    [TestMethod]
    public async Task ReplayingRenamesAfterARestart_LeavesTheSameOneRow()
    {
        var renamed = NotesLink with { Name = "renamed.txt" };
        var moved = renamed with { ParentRecordNumber = ArchiveRecord };
        UsnJournalEntry[] records =
        [
            .. ObservedJournalSequences.Rename(Notes, NotesLink, renamed),
            .. ObservedJournalSequences.Move(Notes, renamed, ArchiveRecord)
        ];
        var (firstBlock, firstRootBlock) = CreateTree();
        uint rowCount;
        uint liveRows;
        RootBlock[] firstSnapshot = [firstRootBlock];
        try
        {
            Apply(firstRootBlock, records.Length, records);
            rowCount = firstBlock.Header.RowCount;
            liveRows = firstBlock.Header.LiveRowCount;
            firstBlock.Flush(null);
        }
        finally
        {
            await firstSnapshot.ReleaseNowAsync();
        }

        var (block, rootBlock) = Reopen();
        RootBlock[] snapshot = [rootBlock];
        try
        {
            Apply(rootBlock, records.Length, records);

            AssertRow(block, NotesRecord, moved, Notes.SequenceNumber, RowFlags.InUse);
            Assert.AreEqual(NotesSize, block.Rows[(int)NotesRecord].Size);
            Assert.AreEqual(rowCount, block.Header.RowCount);
            Assert.AreEqual(liveRows, block.Header.LiveRowCount);
            Assert.AreSequenceEqual(["renamed.txt"], FileNames(rootBlock, includeDeleted: true));
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    (BlockFile Block, RootBlock RootBlock) CreateTree()
    {
        var block = TestBlocks.Create(BlockPath, ProducerKind.Mft, slotCapacity: 32, namePoolCapacity: 4096,
            rootRow: RootRecord, deleteOnClose: false);
        var writer = new BlockWriter(block);
        WriteDirectory(writer, RootRecord, ".", RootRecord);
        WriteDirectory(writer, DocumentsRecord, "documents", RootRecord);
        WriteDirectory(writer, ArchiveRecord, "archive", RootRecord);
        writer.TryWriteRow(NotesRecord, NotesLink.Name, new RowColumns(DocumentsRecord, RowFlags.InUse,
            Attributes: 32, NotesSize, Moment.Ticks, Notes.SequenceNumber));
        writer.Complete(Moment, null, cancellationToken: TestContext.CancellationToken);
        return (block, RootBlockOver(block));
    }

    (BlockFile Block, RootBlock RootBlock) Reopen()
    {
        var block = BlockFile.Open(_directory.Store, BlockPath, 0x0BADF00D, out var validation);
        Assert.IsNull(validation);
        Assert.IsNotNull(block);
        return (block, RootBlockOver(block));
    }

    static RootBlock RootBlockOver(BlockFile block) =>
        new(new VolumeKey('T'), block, rootDirectoryPath: TestRootDirectory.For('T'));

    static void WriteDirectory(BlockWriter writer, uint row, string name, uint parentRow) =>
        writer.TryWriteRow(row, name, new RowColumns(parentRow, RowFlags.InUse | RowFlags.Directory,
            Attributes: 16, Size: 0, Moment.Ticks, SequenceNumber: 1));

    static List<FileChange> Apply(RootBlock rootBlock, int recordsPerBatch, UsnJournalEntry[] records)
    {
        var mutator = new JournalMutator(new BlockWriter(rootBlock.Block));
        var changes = new List<FileChange>();
        var nextUsn = 2000;
        foreach (var batch in records.Chunk(recordsPerBatch))
        {
            changes.AddRange(mutator.ApplyWhole(rootBlock, batch, journalIdentifier: 7, nextUsn++));
        }

        return changes;
    }

    static void AssertRow(BlockFile block, uint row, JournalLink link, ushort sequence, RowFlags flags)
    {
        Assert.AreEqual(flags, block.Rows[(int)row].Flags);
        Assert.AreEqual((uint)link.ParentRecordNumber, block.Rows[(int)row].ParentRow);
        Assert.AreEqual(link.Name, NamePool.ReadRowName(block, row).ToString());
        Assert.AreEqual(sequence, block.SequenceNumbers[(int)row]);
    }

    string[] FileNames(RootBlock rootBlock, bool includeDeleted) =>
    [
        .. SearchEngine.Search(PinnedRootBlock.Current(rootBlock),
                new SearchQuery(null) { IsDirectory = false, IncludeDeleted = includeDeleted }, null,
                TestContext.CancellationToken)
            .Select(entry => entry.Name)
            .Order(StringComparer.Ordinal)
    ];
}
