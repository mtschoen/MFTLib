using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     The header's live file count equals a count of rows that are in use, not deleted and not directories after
///     every writer transition, scan, journal change and copy, without any pass over the rows.
/// </summary>
[TestClass]
public sealed class LiveFileCountTests
{
    static readonly RowColumns LiveFile = new(0, RowFlags.InUse, 0, 10, 0, 0);
    static readonly RowColumns LiveDirectory = new(0, RowFlags.InUse | RowFlags.Directory, 16, 0, 0, 0);
    static readonly RowColumns DeletedFile = new(0, RowFlags.InUse | RowFlags.Tombstone, 0, 10, 0, 0);
    static readonly RowColumns UnusedFile = new(0, RowFlags.None, 0, 10, 0, 0);

    /// <summary>Counts live non-directory rows by visiting every row, the result the header must hold without a pass.</summary>
    internal static uint CountLiveFiles(BlockFile block)
    {
        var count = 0u;
        for (var row = 0; row < block.Header.RowCount; row++)
        {
            var flags = block.Rows[row].Flags;
            if ((flags & RowFlags.InUse) != 0 && (flags & FileRow.DeletedFlags) == 0 &&
                (flags & RowFlags.Directory) == 0)
            {
                count++;
            }
        }

        return count;
    }

    static void AssertCountMatchesRows(BlockFile block, uint expected)
    {
        Assert.AreEqual(expected, CountLiveFiles(block), "the brute-force count");
        Assert.AreEqual(expected, block.Header.LiveFileCount, "the header count");
    }

    [TestMethod]
    public void TryWriteRow_TracksEveryTransitionIncludingADirectoryFlagChangeInPlace()
    {
        using var builder = new SyntheticBlockBuilder();
        var block = builder.OpenForWriting();
        var writer = new BlockWriter(block);

        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(0, "root", in LiveDirectory));
        AssertCountMatchesRows(block, 0);
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(1, "a.txt", in LiveFile));
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(4, "b.txt", in LiveFile));
        AssertCountMatchesRows(block, 2);

        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(1, "a-again.txt", in LiveFile));
        AssertCountMatchesRows(block, 2);

        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(1, "now-a-directory", in LiveDirectory));
        AssertCountMatchesRows(block, 1);

        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(1, "a-file-again.txt", in LiveFile));
        AssertCountMatchesRows(block, 2);

        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(4, "deleted.txt", in DeletedFile));
        AssertCountMatchesRows(block, 1);

        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(5, "unused.txt", in UnusedFile));
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(6, "freed.txt", in DeletedFile));
        AssertCountMatchesRows(block, 1);

        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(6, "reused.txt", in LiveFile));
        AssertCountMatchesRows(block, 2);
        Assert.AreEqual(3u, block.Header.LiveRowCount);
    }

    [TestMethod]
    public void RowFlagChanges_DropFilesOnceAndNeverDirectories()
    {
        using var builder = new SyntheticBlockBuilder();
        var block = builder.OpenForWriting();
        var writer = new BlockWriter(block);
        writer.TryWriteRow(0, "root", in LiveDirectory);
        writer.TryWriteRow(1, "directory", in LiveDirectory);
        writer.TryWriteRow(2, "tombstoned.txt", in LiveFile);
        writer.TryWriteRow(3, "pending.txt", in LiveFile);
        writer.TryWriteRow(4, "kept.txt", in LiveFile);
        AssertCountMatchesRows(block, 3);

        Assert.AreEqual(WriteRefusal.None, writer.MarkSubtreeSkipped(1));
        Assert.AreEqual(WriteRefusal.None, writer.MarkTombstone(1));
        AssertCountMatchesRows(block, 3);

        Assert.AreEqual(WriteRefusal.None, writer.MarkTombstone(2));
        Assert.AreEqual(WriteRefusal.None, writer.MarkTombstone(2));
        AssertCountMatchesRows(block, 2);

        Assert.AreEqual(WriteRefusal.None, writer.MarkDeletePending(3, @"T:\directory\pending.txt"));
        AssertCountMatchesRows(block, 1);
        Assert.AreEqual(WriteRefusal.None, writer.MarkTombstone(3));
        AssertCountMatchesRows(block, 1);

        Assert.IsTrue(writer.UpdateRowMetadata(4, 32, RowFreshness.ContentInvalidated));
        Assert.AreEqual(WriteRefusal.None, writer.TryRenameRow(4, "renamed.txt", parentRow: 0));
        Assert.AreEqual(WriteRefusal.None, writer.DetachRow(4));
        AssertCountMatchesRows(block, 1);
        Assert.AreEqual(2u, block.Header.LiveRowCount);
    }

    [TestMethod]
    public void MftScan_CountsLiveFilesAndExcludesDirectoriesAndFreedRecords()
    {
        using var block = TestBlocks.Create(producer: ProducerKind.Mft, slotCapacity: 32, namePoolCapacity: 512,
            rootRow: 5);
        MftRecord[] records =
        [
            new(5, 5, new MftRecordFields(3, FileAttributes.Directory), "."),
            new(6, 5, new MftRecordFields(3, FileAttributes.Directory), "documents"),
            new(7, 6, new MftRecordFields(1, FileAttributes.Archive, 10), "notes.txt"),
            new(8, 6, new MftRecordFields(1, FileAttributes.Archive, 20), "budget.xlsx"),
            new(9, 5, new MftRecordFields(1, FileAttributes.Archive, 30), "readme.md"),
            new(10, 6, new MftRecordFields(0, FileAttributes.Archive, 40), "freed.txt"),
            new(11, 5, new MftRecordFields(2, FileAttributes.Directory), "freed-directory")
        ];

        RowWriting.WriteBatches(new BlockWriter(block), [records], new MftScanOptions { IncludeFreed = true },
            CancellationToken.None);

        AssertCountMatchesRows(block, 3);
        Assert.AreEqual(5u, block.Header.LiveRowCount);
    }

    [TestMethod]
    public async Task JournalCreatesDeletesAndRenames_KeepTheCountExact()
    {
        await using var fixture = new MutatorFixture();
        var block = fixture.Block;
        // The MFT-shaped block holds two live files ($MFT and notes.txt) and two directories.
        AssertCountMatchesRows(block, 2);

        fixture.Apply([Entry(40, UsnReason.FileCreate, "projects", parent: 5, sequence: 1, FileAttributes.Directory)]);
        AssertCountMatchesRows(block, 2);

        fixture.Apply([
            Entry(41, UsnReason.FileCreate, "a.txt", parent: 40, sequence: 1),
            Entry(42, UsnReason.FileCreate, "b.txt", parent: 40, sequence: 1),
            Entry(43, UsnReason.FileCreate, "empty", parent: 5, sequence: 1, FileAttributes.Directory)
        ]);
        AssertCountMatchesRows(block, 4);

        fixture.Apply([Entry(41, UsnReason.RenameNewName, "c.txt", parent: 6, sequence: 1)]);
        AssertCountMatchesRows(block, 4);

        fixture.Apply([Entry(42, UsnReason.FileDelete, "b.txt", parent: 40, sequence: 1)]);
        AssertCountMatchesRows(block, 3);

        fixture.Apply([Entry(43, UsnReason.FileDelete, "empty", parent: 5, sequence: 1, FileAttributes.Directory)]);
        AssertCountMatchesRows(block, 3);

        fixture.Apply([Entry(43, UsnReason.FileCreate, "file-in-a-directory-slot.txt", parent: 5, sequence: 2)]);
        AssertCountMatchesRows(block, 4);

        fixture.Apply([Entry(42, UsnReason.FileCreate, "directory-in-a-file-slot", parent: 40, sequence: 2,
            FileAttributes.Directory)]);
        AssertCountMatchesRows(block, 4);
    }

    [TestMethod]
    public async Task Status_OverlappingJournalWrites_SamplesConsistentLiveCountPairs()
    {
        using var harness = new WatchHarness('T');
        var index = harness.Index;
        var initial = index.Status.Block!;
        Assert.AreEqual(4u, initial.LiveRowCount);
        Assert.AreEqual(2u, initial.LiveFileCount);
        var directoryCount = initial.LiveRowCount - initial.LiveFileCount;

        await index.StartWatchingAsync(CancellationToken.None);
        var watch = harness.Source.Watches.Single();
        var firstBatch = harness.TrackGate();
        index.Hooks.ApplyJournalEntriesInsideWriteGate = () =>
        {
            if (!firstBatch.Entered.IsCompleted)
            {
                firstBatch.MarkEntered();
                firstBatch.WaitForRelease();
            }
        };

        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishedTask = finished.Task;
        var reader = Task.Run(() => SampleStatusUntilFinished(index, firstBatch, finishedTask, directoryCount));

        try
        {
            const int filesPerBatch = 64;
            var nextUsn = WatchHarness.NextUsn;
            ushort sequence = 1;
            for (var round = 0; round < 40; round++)
            {
                var creates = Enumerable.Range(0, filesPerBatch)
                    .Select(offset => Entry((uint)(40 + offset), UsnReason.FileCreate | UsnReason.Close,
                        $"f{offset}.txt", parent: 5, sequence))
                    .ToArray();
                nextUsn += filesPerBatch;
                await watch.Publish(new JournalBatch(creates, WatchHarness.JournalIdentifier, nextUsn, []))
                    .WaitAsync(HangGuard);

                var deletes = Enumerable.Range(0, filesPerBatch)
                    .Select(offset => Entry((uint)(40 + offset), UsnReason.FileDelete | UsnReason.Close,
                        $"f{offset}.txt", parent: 5, sequence))
                    .ToArray();
                nextUsn += filesPerBatch;
                await watch.Publish(new JournalBatch(deletes, WatchHarness.JournalIdentifier, nextUsn, []))
                    .WaitAsync(HangGuard);
                sequence++;
            }
        }
        finally
        {
            firstBatch.Release();
            finished.TrySetResult();
        }

        await reader.WaitAsync(HangGuard);
        var settled = index.Status.Block!;
        Assert.AreEqual(4u, settled.LiveRowCount);
        Assert.AreEqual(2u, settled.LiveFileCount);
    }

    static void SampleStatusUntilFinished(FileIndex index, TestGate firstBatch, Task finished, uint directoryCount)
    {
        firstBatch.Entered.Wait(HangGuard);
        firstBatch.Release();
        while (!finished.IsCompleted)
        {
            var block = index.Status.Block!;
            if (block.LiveFileCount > block.LiveRowCount ||
                block.LiveRowCount - block.LiveFileCount != directoryCount)
            {
                Assert.Fail(
                    $"Status observed {block.LiveRowCount} live rows and {block.LiveFileCount} live files " +
                    $"with {directoryCount} live directories.");
            }
        }
    }

    [TestMethod]
    public void CompletedBlock_KeepsTheCountAcrossCloseAndReopen()
    {
        using var builder = new SyntheticBlockBuilder();
        var block = builder.OpenForWriting();
        var writer = new BlockWriter(block);
        writer.TryWriteRow(0, "root", in LiveDirectory);
        writer.TryWriteRow(1, "a.txt", in LiveFile);
        writer.TryWriteRow(2, "b.txt", in LiveFile);
        writer.TryWriteRow(3, "directory", in LiveDirectory);
        writer.TryWriteRow(4, "deleted.txt", in DeletedFile);
        writer.Complete(new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc), null);

        using var reopened = builder.OpenForReading(out var validation);

        Assert.IsNull(validation);
        Assert.IsNotNull(reopened);
        AssertCountMatchesRows(reopened, 2);
    }

    [TestMethod]
    public void Copy_CarriesTheCountIntoAGrownBlock()
    {
        using var source = TestBlocks.Create(slotCapacity: 16, namePoolCapacity: 512);
        var writer = new BlockWriter(source);
        writer.TryWriteRow(0, "root", in LiveDirectory);
        writer.TryWriteRow(1, "a.txt", in LiveFile);
        writer.TryWriteRow(2, "directory", in LiveDirectory);
        writer.TryWriteRow(3, "b.txt", in LiveFile);
        writer.MarkTombstone(3);
        writer.TryWriteRow(4, "c.txt", in LiveFile);
        using var target = TestBlocks.Create(slotCapacity: 64, namePoolCapacity: 2048);

        BlockCopier.Copy(source, target, buildPostings: true, complete: true);

        AssertCountMatchesRows(target, 2);
    }

    static UsnJournalEntry Entry(uint record, UsnReason reason, string name, ulong parent, ushort sequence,
        FileAttributes attributes = FileAttributes.Archive) =>
        UsnJournalEntry.Create(new UsnJournalEntryOptions
        {
            RecordNumber = record,
            ParentRecordNumber = parent,
            FileName = name,
            Reason = reason,
            FileAttributes = attributes,
            SequenceNumber = sequence,
            Usn = 1000,
            TimestampUtc = new DateTime(2026, 12, 2, 6, 0, 0, DateTimeKind.Utc)
        });
}
