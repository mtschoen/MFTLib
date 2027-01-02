using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A <see cref="FileEntry" /> is bound to the file incarnation it was minted for: the row's sequence
///     number, captured at construction. A journal create that reuses a deleted record's row slot installs
///     a new incarnation, and every handle to the old one stops aliasing the new file.
/// </summary>
[TestClass]
[DoNotParallelize]
public class FileEntryIncarnationTests
{
    [TestCleanup]
    public void Cleanup() => FileEntry.Dependencies.ResetToDefaults();

    const uint DirectoryRow = 6;
    const uint ChildRow = 7;
    const uint NewChildRow = 8;
    const ushort DirectorySequence = 10;
    const ushort ChildSequence = 20;
    const ushort ReplacementSequence = 11;

    static MutatorFixture SeededFixture()
    {
        var fixture = new MutatorFixture();
        fixture.Block.SequenceNumbers[(int)DirectoryRow] = DirectorySequence;
        fixture.Block.SequenceNumbers[(int)ChildRow] = ChildSequence;
        return fixture;
    }

    /// <summary>
    ///     The audited reproduction: delete the child, delete the directory, create a replacement directory in
    ///     the freed slot, and create a new child, all in one batch.
    /// </summary>
    static IReadOnlyList<FileChange> ApplyReuseBatch(MutatorFixture fixture) => fixture.Apply(
    [
        Record(ChildRow, UsnReason.FileDelete | UsnReason.Close, "notes.txt", DirectoryRow, ChildSequence),
        Record(DirectoryRow, UsnReason.FileDelete | UsnReason.Close, "documents", 5, DirectorySequence,
            FileAttributes.Directory),
        Record(DirectoryRow, UsnReason.FileCreate | UsnReason.Close, "replacement", 5, ReplacementSequence,
            FileAttributes.Directory),
        Record(NewChildRow, UsnReason.FileCreate | UsnReason.Close, "replacement-child.txt", DirectoryRow, 1)
    ]);

    static UsnJournalEntry Record(uint record, UsnReason reason, string name, ulong parent, ushort sequence,
        FileAttributes attributes = FileAttributes.Archive) =>
        JournalEntries.Create(record, 1000, name, reason, attributes, parent, sequence,
            new DateTime(2026, 10, 14, 6, 0, 0, DateTimeKind.Utc));

    [TestMethod]
    public async Task RetainedHandle_AfterSlotReuse_ReadsDeletedAndRefusesColumnReads()
    {
        await using var fixture = SeededFixture();
        var retained = FileEntry.Create(fixture.Snapshot[0], DirectoryRow);
        Assert.IsFalse(retained.IsDeleted);

        ApplyReuseBatch(fixture);

        Assert.IsTrue(retained.IsDeleted);
        var reads = new Dictionary<string, Func<object?>>
        {
            [nameof(FileEntry.Name)] = () => retained.Name,
            [nameof(FileEntry.Path)] = () => retained.Path,
            [nameof(FileEntry.Parent)] = () => retained.Parent,
            [nameof(FileEntry.Size)] = () => retained.Size,
            [nameof(FileEntry.IsSizeKnown)] = () => retained.IsSizeKnown,
            [nameof(FileEntry.LastObservedSize)] = () => retained.LastObservedSize,
            [nameof(FileEntry.LastWriteTime)] = () => retained.LastWriteTime,
            [nameof(FileEntry.IsLastWriteTimeKnown)] = () => retained.IsLastWriteTimeKnown,
            [nameof(FileEntry.Attributes)] = () => retained.Attributes,
            [nameof(FileEntry.IsDirectory)] = () => retained.IsDirectory
        };
        foreach (var (column, read) in reads)
        {
            var exception = Assert.ThrowsExactly<InvalidOperationException>(() => read(), column);
            Assert.Contains("reused after deletion", exception.Message, column);
        }

        Assert.AreEqual(DirectoryRow, (uint)retained.RecordKey.RecordNumber);
        Assert.AreEqual("replacement", FileEntry.Create(fixture.Snapshot[0], DirectoryRow).Name);
    }

#if QUERY_TEST_INSTRUMENTATION
    [TestMethod]
    [TestCategory("QueryInstrumentation")]
    public async Task RetainedHandle_DuringSlotReuse_IsRefusedBeforeAnyColumnChanges()
    {
        await using var fixture = SeededFixture();
        var block = fixture.Block;
        var writer = new BlockWriter(block);
        var retained = FileEntry.Create(fixture.Snapshot[0], ChildRow);
        Assert.AreEqual(DirectoryRow, (uint)retained.Parent!.Value.RecordKey.RecordNumber);
        Assert.AreEqual(WriteRefusal.None, writer.MarkTombstone(ChildRow));

        const uint replacementParent = 5;
        var observed = false;
        writer.Hooks._afterSequencePublished = () =>
        {
            observed = true;
            Assert.AreEqual(DirectoryRow, block.Rows[(int)ChildRow].ParentRow);
            Assert.ThrowsExactly<InvalidOperationException>(() => retained.Parent);
        };
        var columns = new RowColumns(replacementParent, RowFlags.InUse, 0, 20, 0, ReplacementSequence);

        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(ChildRow, "replacement.txt", columns));

        Assert.IsTrue(observed, "The test must read the retained handle during the write.");
    }
#endif

    [TestMethod]
    public async Task DeletedNotification_WhoseSlotWasReused_ReportsDeletedWithTheCapturedPath()
    {
        await using var fixture = SeededFixture();

        var changes = ApplyReuseBatch(fixture);

        var deleted = changes.Single(change => change.Kind == FileChangeKind.Deleted &&
                                               change.Entry.RecordKey.RecordNumber == DirectoryRow);
        Assert.IsTrue(deleted.Entry.IsDeleted);
        Assert.EndsWith("documents", deleted.Path);
        Assert.ThrowsExactly<InvalidOperationException>(() => deleted.Entry.Name);
    }

    [TestMethod]
    public async Task RecordKey_AfterSlotReuse_DiffersFromTheReplacementAndStaysBoundToTheHandle()
    {
        await using var fixture = SeededFixture();
        var retained = FileEntry.Create(fixture.Snapshot[0], DirectoryRow);
        var originalKey = retained.RecordKey;
        Assert.AreEqual(DirectorySequence, originalKey.SequenceNumber);
        Assert.AreEqual(originalKey, retained.RecordKey);

        ApplyReuseBatch(fixture);
        var replacementKey = FileEntry.Create(fixture.Snapshot[0], DirectoryRow).RecordKey;

        Assert.AreEqual(ReplacementSequence, replacementKey.SequenceNumber);
        Assert.AreNotEqual(originalKey, replacementKey);
        Assert.AreEqual(originalKey, retained.RecordKey);
    }

    [TestMethod]
    public void RecordKey_AfterHardLinkChange_KeepsTheSameFileIdentity()
    {
        using var journal = new LinkJournal();
        var file = new JournalFileReference(LinkJournal.FirstFile, ChildSequence);
        journal.Seed(file, LinkJournal.InA("notes.txt"));
        var originalKey = FileEntry.Create(journal.Indexed, LinkJournal.FirstFile).RecordKey;

        var changes = journal.ApplyNumbered(journal.Number(
            ObservedJournalSequences.AddHardLink(file, LinkJournal.InA("second-link.txt"))));
        var linkedKey = changes.Single().Entry.RecordKey;

        Assert.AreEqual(originalKey, linkedKey);
        Assert.AreEqual(ChildSequence, linkedKey.SequenceNumber);
        Assert.AreEqual(originalKey, FileEntry.Create(journal.Indexed, LinkJournal.FirstFile).RecordKey);
    }

    [TestMethod]
    public async Task Equality_NeverMatchesTheReplacementThatReusedTheSlot()
    {
        await using var fixture = SeededFixture();
        var retained = FileEntry.Create(fixture.Snapshot[0], DirectoryRow);
        var sameIncarnation = FileEntry.Create(fixture.Snapshot[0], DirectoryRow);
        Assert.IsTrue(retained.Equals(sameIncarnation));
        Assert.IsTrue(retained == sameIncarnation);
        Assert.AreEqual(retained.GetHashCode(), sameIncarnation.GetHashCode());

        ApplyReuseBatch(fixture);
        var replacement = FileEntry.Create(fixture.Snapshot[0], DirectoryRow);

        Assert.IsFalse(retained.Equals(replacement));
        Assert.IsFalse(retained.Equals((object)replacement));
        Assert.IsFalse(retained == replacement);
        Assert.IsTrue(retained != replacement);
        Assert.AreNotEqual(retained.GetHashCode(), replacement.GetHashCode());
        Assert.IsTrue(retained == sameIncarnation, "The superseded handle still equals its own incarnation's handle.");
    }

    [TestMethod]
    public async Task Equality_ComparesTheRootBlockNotTheSnapshot()
    {
        await using var fixture = SeededFixture();
        var first = FileEntry.Create(fixture.Snapshot[0], DirectoryRow);
        RootBlock[] secondSnapshot = [fixture.Snapshot[0]];
        try
        {
            var second = FileEntry.Create(secondSnapshot[0], DirectoryRow);

            Assert.AreEqual(first, second);
            Assert.AreEqual(first.GetHashCode(), second.GetHashCode());
            Assert.AreNotEqual(first, default);
            Assert.AreEqual(default, default(FileEntry));
        }
        finally
        {
            await secondSnapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task Open_OnASupersededHandle_ThrowsWithoutCallingOpenById()
    {
        await using var fixture = SeededFixture();
        var retained = FileEntry.Create(fixture.Snapshot[0], ChildRow);
        using var temporaryFile = new TempFile("mftlib-openbyid-seam", create: false);
        var temporaryPath = temporaryFile.Path;
        var calls = new List<(uint Record, ushort Sequence)>();
        FileEntry.Dependencies._openById = (_, record, sequence, _) =>
        {
            calls.Add((record, sequence));
            return ThrowawayHandle.Open(temporaryPath);
        };

        await using (retained.OpenStream(FileAccess.Read))
        {
        }

        Assert.AreEqual((ChildRow, ChildSequence), calls.Single());

        // A new file takes the file row's slot; a directory entry is refused before the by-id open.
        const ushort replacementSequence = ChildSequence + 1;
        fixture.Apply([
            Record(ChildRow, UsnReason.FileDelete | UsnReason.Close, "notes.txt", DirectoryRow, ChildSequence),
            Record(ChildRow, UsnReason.FileCreate | UsnReason.Close, "again.txt", DirectoryRow, replacementSequence)
        ]);
        calls.Clear();

        var exception = Assert.ThrowsExactly<FileNotFoundException>(() => retained.OpenStream(FileAccess.Read));
        Assert.AreEqual($"{retained}: The entry has been deleted.", exception.Message);
        Assert.IsEmpty(calls);

        var replacement = FileEntry.Create(fixture.Snapshot[0], ChildRow);
        await using (replacement.OpenStream(FileAccess.Read))
        {
        }

        Assert.AreEqual((ChildRow, replacementSequence), calls.Single());
    }

    [TestMethod]
    public async Task Children_OfASupersededDirectory_IsEmptyWhileTheReplacementListsItsOwn()
    {
        await using var fixture = SeededFixture();
        var retained = FileEntry.Create(fixture.Snapshot[0], DirectoryRow);
        Assert.HasCount(1, retained.Children(TestContext.CancellationToken));

        ApplyReuseBatch(fixture);

        Assert.IsEmpty(retained.Children(TestContext.CancellationToken));
        var replacement = FileEntry.Create(fixture.Snapshot[0], DirectoryRow);
        Assert.AreEqual("replacement-child.txt", replacement.Children(TestContext.CancellationToken).Single().Name);
    }

    [TestMethod]
    public async Task Rename_OfTheSameIncarnation_KeepsTheRetainedHandleLive()
    {
        await using var fixture = SeededFixture();
        var retained = FileEntry.Create(fixture.Snapshot[0], ChildRow);

        fixture.Apply([Record(ChildRow, UsnReason.RenameNewName | UsnReason.Close, "renamed.txt", DirectoryRow,
            ChildSequence)]);

        Assert.IsFalse(retained.IsDeleted);
        Assert.AreEqual("renamed.txt", retained.Name);
        Assert.AreEqual(FileEntry.Create(fixture.Snapshot[0], ChildRow), retained);
    }

    [TestMethod]
    public async Task DeleteOfTheSameIncarnation_ReadsAsATombstoneWithoutThrowing()
    {
        await using var fixture = SeededFixture();
        var retained = FileEntry.Create(fixture.Snapshot[0], ChildRow);

        fixture.Apply([Record(ChildRow, UsnReason.FileDelete | UsnReason.Close, "notes.txt", DirectoryRow,
            ChildSequence)]);

        Assert.IsTrue(retained.IsDeleted);
        Assert.AreEqual("notes.txt", retained.Name);
    }

    [TestMethod]
    public async Task ReplayedCreateOfALiveRow_IsARefreshThatKeepsRetainedHandlesAndTheRealSequence()
    {
        await using var fixture = SeededFixture();
        var retained = FileEntry.Create(fixture.Snapshot[0], ChildRow);
        using var temporaryFile = new TempFile("mftlib-openbyid-seam", create: false);
        var temporaryPath = temporaryFile.Path;
        var calls = new List<ushort>();
        FileEntry.Dependencies._openById = (_, _, sequence, _) =>
        {
            calls.Add(sequence);
            return ThrowawayHandle.Open(temporaryPath);
        };

        fixture.Apply([Record(ChildRow, UsnReason.FileCreate | UsnReason.Close, "notes.txt", DirectoryRow,
            ChildSequence)]);

        Assert.IsFalse(retained.IsDeleted);
        Assert.AreEqual("notes.txt", retained.Name);
        Assert.AreEqual(retained, FileEntry.Create(fixture.Snapshot[0], ChildRow));
        await using (FileEntry.Create(fixture.Snapshot[0], ChildRow).OpenStream(FileAccess.Read))
        {
        }

        Assert.AreSequenceEqual([ChildSequence], calls);
    }

    [TestMethod]
    public async Task RepeatedReuseWithRisingSequences_NeverAliasesAnEarlierHandle()
    {
        await using var fixture = SeededFixture();
        var original = FileEntry.Create(fixture.Snapshot[0], ChildRow);
        var handles = new List<FileEntry> { original };
        for (var reuse = 0; reuse < 3; reuse++)
        {
            var next = (ushort)(ChildSequence + reuse);
            fixture.Apply([
                Record(ChildRow, UsnReason.FileDelete | UsnReason.Close, "notes.txt", DirectoryRow, next),
                Record(ChildRow, UsnReason.FileCreate | UsnReason.Close, "again.txt", DirectoryRow, (ushort)(next + 1))
            ]);
            handles.Add(FileEntry.Create(fixture.Snapshot[0], ChildRow));
        }

        for (var index = 0; index < handles.Count - 1; index++)
        {
            Assert.IsTrue(handles[index].IsDeleted, $"handle {index} is superseded");
            Assert.AreNotEqual(handles[index], handles[^1], $"handle {index} never equals the live one");
            var superseded = handles[index];
            Assert.ThrowsExactly<InvalidOperationException>(() => superseded.Name);
        }

        Assert.IsFalse(handles[^1].IsDeleted);
        Assert.AreEqual("again.txt", handles[^1].Name);
        Assert.HasCount(handles.Count, handles.Distinct());
    }

    [TestMethod]
    [DataRow(true, DisplayName = "one batch")]
    [DataRow(false, DisplayName = "separate batches")]
    public async Task RetainedOrdinaryFile_AndItsDeletedNotification_AreSupersededByTheReplacement(bool oneBatch)
    {
        await using var fixture = SeededFixture();
        var retained = FileEntry.Create(fixture.Snapshot[0], ChildRow);
        var delete = Record(ChildRow, UsnReason.FileDelete | UsnReason.Close, "notes.txt", DirectoryRow,
            ChildSequence);
        var create = Record(ChildRow, UsnReason.FileCreate | UsnReason.Close, "replacement.txt", DirectoryRow,
            ChildSequence + 1);

        FileChange deleted;
        if (oneBatch)
        {
            deleted = fixture.Apply([delete, create]).Single(change => change.Kind == FileChangeKind.Deleted);
        }
        else
        {
            deleted = fixture.Apply([delete]).Single();
            Assert.IsTrue(deleted.Entry.IsDeleted);
            Assert.AreEqual("notes.txt", deleted.Entry.Name, "Before the reuse the notification is a readable tombstone.");
            fixture.Apply([create]);
        }

        var replacement = FileEntry.Create(fixture.Snapshot[0], ChildRow);
        foreach (var handle in new[] { retained, deleted.Entry })
        {
            Assert.IsTrue(handle.IsDeleted);
            Assert.AreNotEqual(replacement, handle);
            Assert.ThrowsExactly<InvalidOperationException>(() => handle.Size);
            Assert.IsEmpty(handle.Children(TestContext.CancellationToken));
        }

        Assert.EndsWith("notes.txt", deleted.Path);
        Assert.AreEqual("replacement.txt", replacement.Name);
    }

    [TestMethod]
    public async Task ReplayOfAnEarlierDeleteAndTheLaterCreate_LeavesTheScannedRowLiveAndOpenable()
    {
        await using var fixture = SeededFixture();
        fixture.Block.SequenceNumbers[(int)ChildRow] = 11;
        var retained = FileEntry.Create(fixture.Snapshot[0], ChildRow);
        using var temporaryFile = new TempFile("mftlib-openbyid-seam", create: false);
        var temporaryPath = temporaryFile.Path;
        var calls = new List<ushort>();
        FileEntry.Dependencies._openById = (_, _, sequence, _) =>
        {
            calls.Add(sequence);
            return ThrowawayHandle.Open(temporaryPath);
        };

        var changes = fixture.Apply([
            Record(ChildRow, UsnReason.FileDelete | UsnReason.Close, "notes.txt", DirectoryRow, 10),
            Record(ChildRow, UsnReason.FileCreate | UsnReason.Close, "notes.txt", DirectoryRow, 11)
        ]);

        Assert.IsFalse(retained.IsDeleted);
        Assert.DoesNotContain(change => change.Kind == FileChangeKind.Deleted, changes, "The earlier incarnation's delete is ignored.");
        Assert.AreEqual(retained, FileEntry.Create(fixture.Snapshot[0], ChildRow));
        await using (retained.OpenStream(FileAccess.Read))
        {
        }

        Assert.AreSequenceEqual(new ushort[] { 11 }, calls);
    }

    [TestMethod]
    public async Task FreedRecordImportedWithTheNextSequence_IsTheSameReferenceTheNextCreateArrivesWith()
    {
        await using var fixture = SeededFixture();
        fixture.Apply([Record(ChildRow, UsnReason.FileDelete | UsnReason.Close, "notes.txt", DirectoryRow, ChildSequence)]);
        fixture.Block.SequenceNumbers[(int)ChildRow] = ChildSequence + 1;

        fixture.Apply([Record(ChildRow, UsnReason.FileCreate | UsnReason.Close, "next.txt", DirectoryRow,
            ChildSequence + 1)]);

        var live = FileEntry.Create(fixture.Snapshot[0], ChildRow);
        Assert.AreEqual((ushort)(ChildSequence + 1), fixture.Block.SequenceNumbers[(int)ChildRow]);
        Assert.AreEqual("next.txt", live.Name);
    }

    [TestMethod]
    public async Task LiveRowReplacedWithAHigherSequence_SupersedesTheRetainedHandle()
    {
        await using var fixture = SeededFixture();
        var retained = FileEntry.Create(fixture.Snapshot[0], ChildRow);

        fixture.Apply([Record(ChildRow, UsnReason.FileCreate | UsnReason.Close, "other.txt", DirectoryRow,
            ChildSequence + 1)]);

        Assert.IsTrue(retained.IsDeleted);
        Assert.AreNotEqual(retained, FileEntry.Create(fixture.Snapshot[0], ChildRow));
    }

    [TestMethod]
    public async Task SequenceWrap_StoresTheRealSequenceForOpenById()
    {
        await using var fixture = SeededFixture();
        fixture.Block.SequenceNumbers[(int)ChildRow] = ushort.MaxValue;
        using var temporaryFile = new TempFile("mftlib-openbyid-seam", create: false);
        var temporaryPath = temporaryFile.Path;
        var calls = new List<ushort>();
        FileEntry.Dependencies._openById = (_, _, sequence, _) =>
        {
            calls.Add(sequence);
            return ThrowawayHandle.Open(temporaryPath);
        };
        var retained = FileEntry.Create(fixture.Snapshot[0], ChildRow);

        fixture.Apply([
            Record(ChildRow, UsnReason.FileDelete | UsnReason.Close, "notes.txt", DirectoryRow, ushort.MaxValue),
            Record(ChildRow, UsnReason.FileCreate | UsnReason.Close, "wrapped.txt", DirectoryRow, 1)
        ]);

        var replacement = FileEntry.Create(fixture.Snapshot[0], ChildRow);
        await using (replacement.OpenStream(FileAccess.Read))
        {
        }

        Assert.IsTrue(retained.IsDeleted);
        Assert.AreSequenceEqual(new ushort[] { 1 }, calls);
    }

    public TestContext TestContext { get; set; } = null!;
}
