using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Pins the contract <see cref="FileIndexDeletePendingLiveTests.MatchesTargetChange" /> relies on: a
///     <c>Changed</c> handler takes event facts from <see cref="FileChange.Path" /> and
///     <see cref="FileChange.PreviousPath" />, never from <see cref="FileChange.Entry" /> columns, because an
///     unrelated record that was deleted and whose row slot a newer file reused makes every column getter throw.
/// </summary>
[TestClass]
[DoNotParallelize]
public class FileChangeEventFactsTests
{
    const uint DirectoryRow = 6;
    const uint ChildRow = 7;
    const uint TargetRow = 8;
    const ushort DirectorySequence = 10;
    const ushort ChildSequence = 20;
    const string TargetName = "target.txt";

    static MutatorFixture SeededFixture()
    {
        var fixture = new MutatorFixture();
        fixture.Block.SequenceNumbers[(int)DirectoryRow] = DirectorySequence;
        fixture.Block.SequenceNumbers[(int)ChildRow] = ChildSequence;
        return fixture;
    }

    static UsnJournalEntry Record(uint record, UsnReason reason, string name, ushort sequence) =>
        UsnJournalEntry.Create(new UsnJournalEntryOptions
        {
            RecordNumber = record,
            ParentRecordNumber = DirectoryRow,
            FileName = name,
            Reason = reason,
            FileAttributes = FileAttributes.Archive,
            SequenceNumber = sequence,
            Usn = 1000,
            TimestampUtc = new DateTime(2026, 10, 14, 6, 0, 0, DateTimeKind.Utc)
        });

    /// <summary>
    ///     Delivers an unrelated delete, the reuse of its slot, and the target create, then returns every change
    ///     after all batches applied, the way a subscriber that runs after the pump moved on sees them.
    /// </summary>
    static List<FileChange> ApplyUnrelatedReuseAndTarget(MutatorFixture fixture, bool oneBatch)
    {
        var delete = Record(ChildRow, UsnReason.FileDelete | UsnReason.Close, "notes.txt", ChildSequence);
        var reuse = Record(ChildRow, UsnReason.FileCreate | UsnReason.Close, "reused.txt", ChildSequence + 1);
        var target = Record(TargetRow, UsnReason.FileCreate | UsnReason.Close, TargetName, 1);
        var changes = new List<FileChange>();
        if (oneBatch)
        {
            changes.AddRange(fixture.Apply([delete, reuse, target]));
        }
        else
        {
            changes.AddRange(fixture.Apply([delete]));
            changes.AddRange(fixture.Apply([reuse, target]));
        }

        return changes;
    }

    [TestMethod]
    [DataRow(true, DisplayName = "one batch")]
    [DataRow(false, DisplayName = "separate batches")]
    public async Task PathFilteredHandler_AfterAnUnrelatedSlotReuse_DoesNotThrowAndObservesTheTarget(bool oneBatch)
    {
        await using var fixture = SeededFixture();
        var targetPath = Path.Combine(TestRootDirectory.For('T'), "documents", TargetName);
        var changes = ApplyUnrelatedReuseAndTarget(fixture, oneBatch);
        var observed = new List<FileChange>();

        foreach (var change in changes)
        {
            if (FileIndexDeletePendingLiveTests.MatchesTargetChange(change, targetPath, TargetName))
            {
                observed.Add(change);
            }
        }

        var targetChange = observed.Single();
        Assert.AreEqual(FileChangeKind.Created, targetChange.Kind);
        Assert.AreEqual(targetPath, targetChange.Path);
        Assert.IsTrue(FileIndexDeletePendingLiveTests.MatchesTargetChange(
            targetChange,
            Path.Combine(TestRootDirectory.For('T'), "other", TargetName),
            TargetName));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "one batch")]
    [DataRow(false, DisplayName = "separate batches")]
    public async Task EntryNameFilteredHandler_AfterAnUnrelatedSlotReuse_ThrowsOnTheSupersededChange(bool oneBatch)
    {
        await using var fixture = SeededFixture();
        var changes = ApplyUnrelatedReuseAndTarget(fixture, oneBatch);
        var unrelatedDelete = changes.Single(change => change.Kind == FileChangeKind.Deleted);

        Assert.EndsWith("notes.txt", unrelatedDelete.Path);
        Assert.IsTrue(unrelatedDelete.Entry.IsDeleted);
        Assert.ThrowsExactly<InvalidOperationException>(() => unrelatedDelete.Entry.Name);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
        {
            foreach (var change in changes)
            {
                _ = string.Equals(change.Entry.Name, TargetName, StringComparison.OrdinalIgnoreCase);
            }
        });
    }
}
