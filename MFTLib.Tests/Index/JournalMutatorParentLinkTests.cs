using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.JournalMutatorDeduplicationTestSupport;

namespace MFTLib.Tests.Index;

/// <summary>
///     A scan-written child row must follow its file to the parent the volume now names after the journal reports
///     the change, including when the old parent directory is then deleted and its record reused by a file
///     (issue 1008). Row 1 is the
///     old parent directory, row 2 the new parent directory, row 3 the child under row 1.
/// </summary>
[TestClass]
public sealed class JournalMutatorParentLinkTests : IAsyncDisposable
{
    const uint OldParentRow = 1;
    const uint NewParentRow = 2;
    const uint ChildRow = 3;
    const ushort OldParentSequence = 3;
    const ushort ReusedParentSequence = 4;
    const ushort NewParentSequence = 25;
    const ushort ChildSequence = 6;
    const string ChildName = "AppIcon.scale-125.png";

    static readonly DateTime Moment = new(2026, 11, 18, 0, 0, 0, DateTimeKind.Utc);
    static readonly DateTime ChangeMoment = new(2026, 11, 18, 6, 0, 0, DateTimeKind.Utc);

    MemoryBlockDirectory _directory = null!;
    BlockFile _block = null!;
    BlockWriter _writer = null!;
    RootBlock[] _snapshot = null!;

    [TestInitialize]
    public void Initialize()
    {
        _directory = new MemoryBlockDirectory("mftlib-parent-link");
        _block = TestBlocks.Create(Path.Combine(_directory.Path, "T-000000000BADF00D.mlix"), ProducerKind.Mft, 32, linkCapacity: 4);
        _writer = new BlockWriter(_block);
        _writer.TryWriteRow(0, "", Directory(parentRow: 0, sequence: 5));
        _writer.TryWriteRow(OldParentRow, "OldVersion", Directory(parentRow: 0, OldParentSequence));
        _writer.TryWriteRow(NewParentRow, "NewVersion", Directory(parentRow: 0, NewParentSequence));
        _writer.TryWriteRow(ChildRow, ChildName, new RowColumns(OldParentRow, RowFlags.InUse,
            Attributes: 32, Size: 100, Moment.Ticks, ChildSequence));
        _writer.Complete(Moment, null);
        _snapshot = [new RootBlock(new VolumeKey('T'), _block, rootDirectoryPath: TestRootDirectory.For('T'))];
    }

    public async ValueTask DisposeAsync()
    {
        await _snapshot.ReleaseNowAsync();
        _directory.Dispose();
    }

    [TestMethod]
    public void MoveThenOldParentDeletedAndReused_LeavesTheChildUnderItsNewParent()
    {
        Apply([
            Child(OldParentRow, UsnReason.RenameOldName),
            Child(NewParentRow, UsnReason.RenameNewName),
            Child(NewParentRow, UsnReason.RenameNewName | UsnReason.Close),
            .. OldParentDeletedAndReused()
        ]);

        AssertChildUnder(NewParentRow, ChildName);
    }

    [TestMethod]
    public void MoveWithEachRecordInItsOwnBatch_LeavesTheChildUnderItsNewParent()
    {
        Apply([Child(OldParentRow, UsnReason.RenameOldName)]);
        Apply([Child(NewParentRow, UsnReason.RenameNewName)]);
        Apply([Child(NewParentRow, UsnReason.RenameNewName | UsnReason.Close)]);
        foreach (var entry in OldParentDeletedAndReused())
        {
            Apply([entry]);
        }

        AssertChildUnder(NewParentRow, ChildName);
    }

    /// <summary>
    ///     A file with one name gains a second link in the new directory and then loses its link in the old one, as a
    ///     package update does when it hard-links unchanged files from the previous version's directory into the new
    ///     one and then deletes the previous directory. The child's file identity stays the same.
    /// </summary>
    [TestMethod]
    public void LinkAddedInNewParentThenOldLinkRemoved_LeavesTheChildUnderItsNewParent()
    {
        var changes = Apply([
            Child(NewParentRow, UsnReason.HardLinkChange | UsnReason.Close),
            Child(OldParentRow, UsnReason.HardLinkChange | UsnReason.Close),
            .. OldParentDeletedAndReused()
        ]);

        Assert.IsTrue(_writer.TryFindFileRow(ChildRow, NewParentRow, ChildName, out var surviving));
        Assert.AreEqual(ChildSequence, _block.FileSequenceAt(surviving));
        Assert.AreEqual(100L, _block.RowAt(surviving).Size);
        var childChanges = changes.Where(change => change.Name == ChildName).ToArray();
        Assert.AreSequenceEqual([FileChangeKind.Created, FileChangeKind.Deleted],
            childChanges.Select(change => change.Kind).ToArray());
        Assert.AreEqual(Path.Combine(TestRootDirectory.For('T'), "OldVersion", ChildName), childChanges[1].Path);
    }

    static RowColumns Directory(uint parentRow, ushort sequence) =>
        new(parentRow, RowFlags.InUse | RowFlags.Directory, Attributes: 16, Size: 0, Moment.Ticks, sequence);

    static UsnJournalEntry Child(uint parentRow, UsnReason reason) =>
        CreateEntry(ChildRow, parentRow, ChildName, reason, ChangeMoment, ChildSequence);

    /// <summary>The old parent directory is deleted, then a file reuses its record under the new parent.</summary>
    static UsnJournalEntry[] OldParentDeletedAndReused() =>
    [
        CreateEntry(OldParentRow, 0, "OldVersion", UsnReason.FileDelete | UsnReason.Close, ChangeMoment,
            OldParentSequence, FileAttributes.Directory),
        CreateEntry(OldParentRow, NewParentRow, "servicehub.config.json", UsnReason.FileCreate | UsnReason.Close,
            ChangeMoment, ReusedParentSequence)
    ];

    IReadOnlyList<FileChange> Apply(IReadOnlyList<UsnJournalEntry> entries) =>
        new JournalMutator(_writer).ApplyWhole(_snapshot[0], entries, journalIdentifier: 7, nextUsn: 2000);

    void AssertChildUnder(uint parentRow, string name, ushort sequence = ChildSequence)
    {
        ref readonly var child = ref _block.Rows[(int)ChildRow];
        ref readonly var parent = ref _block.Rows[(int)child.ParentRow];
        Assert.IsTrue(child.IsInUse && !child.IsDeleted, "the child is still a live file");
        Assert.AreEqual(sequence, _block.SequenceNumbers[(int)ChildRow]);
        Assert.AreEqual(parentRow, child.ParentRow,
            $"the child names row {child.ParentRow} as its parent, a live {(parent.IsDirectory ? "directory" : "file")}");
        Assert.AreEqual(name, NamePool.ReadRowName(_block, ChildRow).ToString());
    }
}
