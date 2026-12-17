using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.JournalMutatorDeduplicationTestSupport;

namespace MFTLib.Tests.Index;

/// <summary>
///     A change whose ancestry cannot be walked up to the root reports no path, only its name, so a consumer never
///     mistakes a name for a location. Row 0 is the root, row 1 and 2 are directories under it, row 3 is a file under
///     row 1, row 4 is a file whose parent slot no producer wrote, and row 6 is not yet written.
/// </summary>
[TestClass]
public sealed class JournalMutatorUnresolvedPathTests : IAsyncDisposable
{
    const uint DirectoryRow = 1;
    const uint OtherDirectoryRow = 2;
    const uint FileRow = 3;
    const uint OrphanRow = 4;
    const uint NeverWrittenRow = 9;
    const uint AbsentRow = 6;
    const uint CycleFirstRow = 7;
    const uint CycleSecondRow = 8;
    const uint CycledFileRow = 10;
    const uint SelfParentRow = 11;
    const uint SelfParentedFileRow = 12;
    const string FileName = "report.txt";
    const string OrphanName = "orphan.txt";

    static readonly DateTime Moment = new(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc);
    static readonly DateTime ChangeMoment = new(2026, 12, 16, 6, 0, 0, DateTimeKind.Utc);

    MemoryBlockDirectory _directory = null!;
    BlockFile _block = null!;
    BlockWriter _writer = null!;
    RootBlock[] _snapshot = null!;

    [TestInitialize]
    public void Initialize()
    {
        _directory = new MemoryBlockDirectory("mftlib-unresolved-path");
        _block = TestBlocks.Create(Path.Combine(_directory.Path, "T-000000000BADF00D.mlix"), ProducerKind.Mft, 32);
        _writer = new BlockWriter(_block);
        _writer.TryWriteRow(0, "", Directory(parentRow: 0));
        _writer.TryWriteRow(DirectoryRow, "Old", Directory(parentRow: 0));
        _writer.TryWriteRow(OtherDirectoryRow, "New", Directory(parentRow: 0));
        _writer.TryWriteRow(FileRow, FileName, File(DirectoryRow));
        _writer.TryWriteRow(OrphanRow, OrphanName, File(NeverWrittenRow));
        _writer.TryWriteRow(CycleFirstRow, "loopA", Directory(CycleSecondRow));
        _writer.TryWriteRow(CycleSecondRow, "loopB", Directory(CycleFirstRow));
        _writer.TryWriteRow(CycledFileRow, "cycled.txt", File(CycleFirstRow));
        _writer.TryWriteRow(SelfParentRow, "selfish", Directory(SelfParentRow));
        _writer.TryWriteRow(SelfParentedFileRow, "child.txt", File(SelfParentRow));
        _writer.Complete(Moment, null);
        _snapshot = [new RootBlock(new VolumeKey('T'), _block, rootDirectoryPath: TestRootDirectory.For('T'))];
    }

    public async ValueTask DisposeAsync()
    {
        await _snapshot.ReleaseNowAsync();
        _directory.Dispose();
    }

    [TestMethod]
    public void ModificationUnderAnUnresolvableParent_ReportsTheNameWithoutAPath()
    {
        var change = Apply(Entry(OrphanRow, NeverWrittenRow, OrphanName, UsnReason.DataExtend | UsnReason.Close)).Single();

        Assert.AreEqual(FileChangeKind.Modified, change.Kind);
        Assert.IsNull(change.Path);
        Assert.AreEqual(OrphanName, change.Name);
        Assert.IsNull(change.PreviousPath);
    }

    [TestMethod]
    public void ModificationUnderACyclicParentChain_ReportsTheNameWithoutAPath()
    {
        var change = Apply(Entry(CycledFileRow, CycleFirstRow, "cycled.txt", UsnReason.DataExtend | UsnReason.Close)).Single();

        Assert.IsNull(change.Path);
        Assert.AreEqual("cycled.txt", change.Name);
    }

    [TestMethod]
    public void RenameOutOfACyclicParentChain_ReportsThePathAndNoPreviousPath()
    {
        var change = Apply(
            Entry(CycledFileRow, CycleFirstRow, "cycled.txt", UsnReason.RenameOldName),
            Entry(CycledFileRow, OtherDirectoryRow, "freed.txt", UsnReason.RenameNewName | UsnReason.Close)).Single();

        Assert.AreEqual(Path.Combine(TestRootDirectory.For('T'), "New", "freed.txt"), change.Path);
        Assert.IsNull(change.PreviousPath);
    }

    [TestMethod]
    public void ModificationUnderANonRootRowThatIsItsOwnParent_ReportsTheNameWithoutAPath()
    {
        var change = Apply(Entry(SelfParentedFileRow, SelfParentRow, "child.txt", UsnReason.DataExtend | UsnReason.Close)).Single();

        Assert.IsNull(change.Path);
    }

    [TestMethod]
    public void CreateUnderAnUnresolvableParent_ReportsTheNameWithoutAPath()
    {
        var change = Apply(Entry(AbsentRow, NeverWrittenRow, "fresh.txt", UsnReason.FileCreate | UsnReason.Close)).Single();

        Assert.AreEqual(FileChangeKind.Created, change.Kind);
        Assert.IsNull(change.Path);
        Assert.AreEqual("fresh.txt", change.Name);
    }

    [TestMethod]
    public void ChangeOfADetachedRow_ReportsTheNameWithoutAPath()
    {
        var change = ApplyResolving([Entry(AbsentRow, DirectoryRow, "kept.txt", UsnReason.HardLinkChange | UsnReason.Close)],
            FileNameResolution.Unreadable(AbsentRow, 0)).Single();

        Assert.AreEqual(BlockLayout.DetachedParentRow, _block.Rows[(int)AbsentRow].ParentRow);
        Assert.AreEqual(FileChangeKind.Created, change.Kind);
        Assert.IsNull(change.Path);
        Assert.AreEqual("kept.txt", change.Name);
    }

    [TestMethod]
    public void RenameOutOfAnUnresolvableParent_ReportsThePathAndNoPreviousPath()
    {
        var changes = Apply(
            Entry(OrphanRow, NeverWrittenRow, OrphanName, UsnReason.RenameOldName),
            Entry(OrphanRow, OtherDirectoryRow, "moved.txt", UsnReason.RenameNewName | UsnReason.Close));

        var change = changes.Single();
        Assert.AreEqual(FileChangeKind.Renamed, change.Kind);
        Assert.AreEqual(Path.Combine(TestRootDirectory.For('T'), "New", "moved.txt"), change.Path);
        Assert.AreEqual("moved.txt", change.Name);
        Assert.IsNull(change.PreviousPath, "the old ancestry could not be rooted, so there is no previous path to report");
    }

    [TestMethod]
    public void RenameOfAResolvedFile_ReportsBothFullPathsAndTheName()
    {
        var change = Apply(
            Entry(FileRow, DirectoryRow, FileName, UsnReason.RenameOldName),
            Entry(FileRow, OtherDirectoryRow, "moved.txt", UsnReason.RenameNewName | UsnReason.Close)).Single();

        Assert.AreEqual(FileChangeKind.Renamed, change.Kind);
        Assert.AreEqual(Path.Combine(TestRootDirectory.For('T'), "New", "moved.txt"), change.Path);
        Assert.AreEqual("moved.txt", change.Name);
        Assert.AreEqual(Path.Combine(TestRootDirectory.For('T'), "Old", FileName), change.PreviousPath);
    }

    [TestMethod]
    public void DeleteOfAResolvedFile_ReportsItsFullPathAndName()
    {
        var change = Apply(Entry(FileRow, DirectoryRow, FileName, UsnReason.FileDelete | UsnReason.Close)).Single();

        Assert.AreEqual(FileChangeKind.Deleted, change.Kind);
        Assert.AreEqual(Path.Combine(TestRootDirectory.For('T'), "Old", FileName), change.Path);
        Assert.AreEqual(FileName, change.Name);
        Assert.IsNull(change.PreviousPath);
    }

    static RowColumns Directory(uint parentRow) =>
        new(parentRow, RowFlags.InUse | RowFlags.Directory, Attributes: 16, Size: 0, Moment.Ticks, 1);

    static RowColumns File(uint parentRow) =>
        new(parentRow, RowFlags.InUse, Attributes: 32, Size: 10, Moment.Ticks, 1);

    static UsnJournalEntry Entry(uint row, uint parentRow, string name, UsnReason reason) =>
        CreateEntry(row, parentRow, name, reason, ChangeMoment, sequenceNumber: 1);

    IReadOnlyList<FileChange> Apply(params UsnJournalEntry[] entries) => ApplyResolving(entries);

    IReadOnlyList<FileChange> ApplyResolving(UsnJournalEntry[] entries, params FileNameResolution[] fileNames) =>
        new JournalMutator(_writer, fileNames).ApplyWhole(_snapshot[0], entries, journalIdentifier: 7, nextUsn: 2000);
}
