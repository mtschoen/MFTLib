using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Closes the identity gap between link queries and journal link mutations (issue 1823): a delivered link change
///     retains its file's <see cref="FileEntry.RecordKey" /> and <see cref="FileEntry.Root" /> after its link slot is
///     reused, across link-region growth and across rescans until index disposal, and every link row of a file carries
///     the same sequence number as the file's record row across both scan and journal paths.
/// </summary>
[TestClass]
public sealed class LinkChangeIdentityTests
{
    const uint RootRecord = 5;
    const uint FolderA = 6;
    const uint FolderB = 7;
    const uint FileF = 8;
    const uint FileG = 9;
    const ushort SequenceF = 3;
    const ushort SequenceG = 7;
    const ulong JournalIdentifier = 7;
    const long InitialNextUsn = 1000;

    static readonly VolumeKey Volume = new('T');
    static readonly DateTime ScanMoment = new(2026, 12, 31, 8, 0, 0, DateTimeKind.Utc);
    static readonly DateTime EventMoment = new(2026, 12, 31, 9, 0, 0, DateTimeKind.Utc);

    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    static IndexRecordKey KeyOf(RootKey root, uint recordNumber, ushort sequenceNumber) => new()
    {
        Root = root,
        RecordNumber = recordNumber,
        SequenceNumber = sequenceNumber,
        ProducerKind = ProducerKind.Mft
    };

    static UsnJournalEntry JournalRecord(uint recordNumber, long usn, uint parentRecordNumber, string fileName,
        UsnReason reason, ushort sequenceNumber) =>
        JournalEntries.Create(recordNumber, usn, fileName, reason, FileAttributes.Archive, parentRecordNumber,
            sequenceNumber, EventMoment);

    static SyntheticJournalRecord SyntheticRecord(uint recordNumber, long usn, uint parentRecordNumber,
        string fileName, SyntheticJournalReason reason, ushort sequenceNumber) => new()
        {
            RecordNumber = recordNumber,
            Usn = usn,
            ParentRecordNumber = parentRecordNumber,
            FileName = fileName,
            Reason = reason,
            SequenceNumber = sequenceNumber,
            FileAttributes = FileAttributes.Archive,
            Timestamp = EventMoment
        };

    [TestMethod]
    [DataRow(false, DisplayName = "reused by another file")]
    [DataRow(true, DisplayName = "reused by another link of the same file")]
    public async Task DeletedLinkChange_WhoseSlotIsReusedInTheSameBatch_KeepsItsFilesRecordKey(bool sameFile)
    {
        Assert.AreEqual(16, Unsafe.SizeOf<FileEntry>());
        await using var scenario = await LinkedWatchScenario.OpenAsync(linkCapacity: 1, includeDirectoryViewOnB: true,
            cancellationToken: Token);
        var index = scenario.VolumeIndex;
        var directoryView = scenario.DirectoryViewOnB!;
        var preDeleteVolumeEntry = index.Find(scenario.PathIn("B", "f-link.txt"), Token) ??
                                   throw new AssertFailedException("Expected initial link in volume view.");
        var preDeleteDirectoryEntry = directoryView.Find(scenario.PathIn("B", "f-link.txt"), Token) ??
                                      throw new AssertFailedException("Expected initial link in directory view.");

        var volumeExpectedKey = KeyOf(index.Status.Root, FileF, SequenceF);
        var directoryExpectedKey = KeyOf(directoryView.Status.Root, FileF, SequenceF);
        var addedFile = sameFile ? FileF : FileG;
        var addedSequence = sameFile ? SequenceF : SequenceG;
        var firstBatchAddedVolumeKey = KeyOf(index.Status.Root, addedFile, addedSequence);

        var volumeDelivered = new List<(FileChange Change, IndexRecordKey Key, RootKey Root, bool IsDeleted)>();
        index.Changed += change =>
            volumeDelivered.Add((change, change.Entry.RecordKey, change.Entry.Root, change.Entry.IsDeleted));

        var directoryDelivered = new List<(FileChange Change, IndexRecordKey Key, RootKey Root, bool IsDeleted)>();
        directoryView.Changed += change =>
            directoryDelivered.Add((change, change.Entry.RecordKey, change.Entry.Root, change.Entry.IsDeleted));

        var applied = await index.ApplyJournalEntriesAsync(Volume,
        [
            JournalRecord(FileF, 1001, FolderB, "f-link.txt", UsnReason.HardLinkChange | UsnReason.Close, SequenceF),
            JournalRecord(addedFile, 1002, FolderB, "reused.txt", UsnReason.HardLinkChange | UsnReason.Close, addedSequence)
        ], new UsnJournalCursor(JournalIdentifier, 1003));

        Assert.HasCount(2, applied);
        Assert.HasCount(2, volumeDelivered);
        Assert.HasCount(2, directoryDelivered);
        Assert.AreEqual((FileChangeKind.Deleted, volumeExpectedKey, index.Status.Root, true),
            (volumeDelivered[0].Change.Kind, volumeDelivered[0].Key, volumeDelivered[0].Root, volumeDelivered[0].IsDeleted));
        Assert.AreEqual((FileChangeKind.Created, firstBatchAddedVolumeKey, index.Status.Root, false),
            (volumeDelivered[1].Change.Kind, volumeDelivered[1].Key, volumeDelivered[1].Root, volumeDelivered[1].IsDeleted));
        Assert.AreEqual((FileChangeKind.Deleted, directoryExpectedKey, directoryView.Status.Root, true),
            (directoryDelivered[0].Change.Kind, directoryDelivered[0].Key, directoryDelivered[0].Root,
                directoryDelivered[0].IsDeleted));

        var deliveredVolumeDeleted = volumeDelivered[0].Change;
        var deliveredVolumeCreated = volumeDelivered[1].Change;
        var deliveredDirectoryDeleted = directoryDelivered[0].Change;
        AssertSupersededChangeEntry(index, deliveredVolumeDeleted, preDeleteVolumeEntry, deliveredVolumeCreated.Entry,
            volumeExpectedKey, scenario.PathIn("B", "f-link.txt"), "f-link.txt");
        Assert.AreEqual(preDeleteDirectoryEntry, deliveredDirectoryDeleted.Entry);
        Assert.AreEqual(directoryExpectedKey, deliveredDirectoryDeleted.Entry.RecordKey);

        // Reuse the same slot a second time in a subsequent batch; the retained change must still keep F's key.
        await index.ApplyJournalEntriesAsync(Volume,
        [
            JournalRecord(addedFile, 1003, FolderB, "reused.txt", UsnReason.HardLinkChange | UsnReason.Close, addedSequence),
            JournalRecord(FileG, 1004, FolderB, "reused-again.txt", UsnReason.HardLinkChange | UsnReason.Close, SequenceG)
        ], new UsnJournalCursor(JournalIdentifier, 1005));

        Assert.HasCount(4, volumeDelivered);
        Assert.AreEqual(firstBatchAddedVolumeKey, volumeDelivered[2].Key);
        Assert.AreEqual(KeyOf(index.Status.Root, FileG, SequenceG), volumeDelivered[3].Key);

        AssertSupersededChangeEntry(index, deliveredVolumeDeleted, preDeleteVolumeEntry, deliveredVolumeCreated.Entry,
            volumeExpectedKey, scenario.PathIn("B", "f-link.txt"), "f-link.txt");
        Assert.AreEqual(directoryExpectedKey, deliveredDirectoryDeleted.Entry.RecordKey);
    }

    [TestMethod]
    public async Task DeletedLinkChange_WhoseSlotIsReused_KeepsItsKeyAcrossLinkGrowthAndRescanUntilDisposal()
    {
        await using var scenario = await LinkedWatchScenario.OpenAsync(linkCapacity: 1, includeDirectoryViewOnB: false,
            cancellationToken: Token);
        var index = scenario.VolumeIndex;
        var expectedKey = KeyOf(index.Status.Root, FileF, SequenceF);

        FileChange? deletedDuringDelivery = null;
        index.Changed += change =>
        {
            if (change.Kind == FileChangeKind.Deleted)
            {
                Assert.AreEqual(expectedKey, change.Entry.RecordKey);
                Assert.AreEqual(index.Status.Root, change.Entry.Root);
                deletedDuringDelivery = change;
            }
        };

        // Capacity is 1: remove X of F, add Y of G (reusing slot 0), and add Z of G (forcing link-region watch growth).
        await index.ApplyJournalEntriesAsync(Volume,
        [
            JournalRecord(FileF, 1001, FolderB, "f-link.txt", UsnReason.HardLinkChange | UsnReason.Close, SequenceF),
            JournalRecord(FileG, 1002, FolderB, "g-link-1.txt", UsnReason.HardLinkChange | UsnReason.Close, SequenceG),
            JournalRecord(FileG, 1003, FolderB, "g-link-2.txt", UsnReason.HardLinkChange | UsnReason.Close, SequenceG)
        ], new UsnJournalCursor(JournalIdentifier, 1004));

        Assert.IsNotNull(deletedDuringDelivery);
        Assert.IsGreaterThan(1u, index.CurrentBlock!.Block.LinkCapacity, "The third link must grow the link region.");
        Assert.AreEqual(expectedKey, deletedDuringDelivery.Entry.RecordKey);
        Assert.AreEqual(index.Status.Root, deletedDuringDelivery.Entry.Root);
        Assert.IsTrue(deletedDuringDelivery.Entry.IsDeleted);

        var rescan = await index.RescanAsync(Token);
        Assert.AreEqual(RootOperationOutcome.Succeeded, rescan.Outcome, rescan.Exception?.Message);
        Assert.AreEqual(expectedKey, deletedDuringDelivery.Entry.RecordKey);
        Assert.AreEqual(index.Status.Root, deletedDuringDelivery.Entry.Root);
        Assert.IsTrue(deletedDuringDelivery.Entry.IsDeleted);

        await index.DisposeAsync();

        Assert.IsTrue(deletedDuringDelivery.Entry.IsDisposed);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = deletedDuringDelivery.Entry.RecordKey);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = deletedDuringDelivery.Entry.Root);
    }

    [TestMethod]
    public async Task EveryLinkOfAFile_HasAnEqualRecordKey_AcrossScanSinkJournalFirstNameDeletionAndRecordReuse()
    {
        const uint unsequencedFile = 10;
        using var directory = new MemoryBlockDirectory("mftlib-link-sequence");
        var treeRoot = Path.Combine(directory.Path, "root");
        var tree = new MemoryDirectoryTree(treeRoot);
        tree.AddDirectory(Path.Combine(treeRoot, "A"));
        tree.AddDirectory(Path.Combine(treeRoot, "B"));
        var blockPath = TestBlocks.CanonicalPath(directory.Path, Volume, 0x0BADF00D);
        using (var block = BlockFile.Create(TestBlocks.Options(blockPath, ProducerKind.Mft, slotCapacity: 32,
                   namePoolCapacity: 1 << 16, nameEntryCapacity: 256, rootRow: RootRecord, deltaCapacity: 256,
                   linkCapacity: 8) with
        {
            HoldsEveryName = true,
            ScanShape = SyntheticScanShape.Default(ProducerKind.Mft)
        }))
        using (var sliceSource = new SyntheticEveryNameSliceSource(
                   records:
                   [
                       DirectoryRecord(RootRecord, RootRecord, ".", sequenceNumber: 1),
                       DirectoryRecord(FolderA, RootRecord, "A", sequenceNumber: 1),
                       DirectoryRecord(FolderB, RootRecord, "B", sequenceNumber: 1),
                       FileRecord(FileF, FolderA, "f-first.txt", sequenceNumber: SequenceF, size: 120),
                       FileRecord(unsequencedFile, FolderA, "u-first.txt", sequenceNumber: 0, size: 50)
                   ],
                   links:
                   [
                       PackedLink(FileF, SequenceF, FolderB, "f-scan-1.txt"),
                       PackedLink(FileF, SequenceF, FolderB, "f-scan-2.txt"),
                       PackedLink(FileF, SequenceF + 9, FolderB, "f-stale.txt")
                   ]))
        {
            var writer = new BlockWriter(block);
            var writeResult = MftBlockRowWriter.Write(writer, sliceSource,
                new MftScanOptions { LinkRowSink = new BlockWriterLinkSink() }, null, Token);
            Assert.AreEqual(0L, writeResult.SkippedRecordCount);
            writer.SetJournalCursor(new UsnJournalCursor(JournalIdentifier, InitialNextUsn));
            writer.Complete(ScanMoment, null, cancellationToken: Token);
            block.Flush(null);
        }

        var options = SyntheticVolumeFacts.Apply(new FileIndexOptions
        {
            Root = Volume,
            Producer = ProducerSelection.MftOnly,
            CacheDirectory = directory.Path,
            CacheMode = CacheMode.ExistingOnly,
            BlockStore = directory.Store,
            DirectorySource = tree,
            ScanRegistry = new VolumeScanRegistry()
        }, 0x0BADF00D, volume: Volume, volumeRootDirectory: tree.RootPath);

        await using var index = await FileIndex.OpenAsync(options, Token);
        Assert.AreEqual(RootState.Ready, index.Status.State, index.Status.Failure?.Message);

        var expectedFKey = KeyOf(index.Status.Root, FileF, SequenceF);
        AssertAllLinksHaveKey(index, ["f-first.txt", "f-scan-1.txt", "f-scan-2.txt"], expectedFKey);
        Assert.IsNull(index.Find(Path.Combine(tree.RootPath, "B", "f-stale.txt"), Token));

        // Unsequenced record row (stored sequence 0): adding a link via a journal record carrying a nonzero sequence
        // must keep the file's stored sequence (0) so every link of the file has an equal RecordKey.
        var expectedUnsequencedKey = KeyOf(index.Status.Root, unsequencedFile, sequenceNumber: 0);
        await index.ApplyJournalEntriesAsync(Volume,
        [
            JournalRecord(unsequencedFile, 1001, FolderB, "u-journal.txt",
                UsnReason.HardLinkChange | UsnReason.Close, sequenceNumber: 5)
        ], new UsnJournalCursor(JournalIdentifier, 1002));
        AssertAllLinksHaveKey(index, ["u-first.txt", "u-journal.txt"], expectedUnsequencedKey);

        // Reusing an unsequenced record slot with a sequenced create removes the old unsequenced link rows first.
        await index.ApplyJournalEntriesAsync(Volume,
        [
            JournalRecord(unsequencedFile, 1002, FolderA, "u-reused.txt",
                UsnReason.FileCreate | UsnReason.Close, sequenceNumber: 6)
        ], new UsnJournalCursor(JournalIdentifier, 1003));
        Assert.IsNull(index.Find(Path.Combine(tree.RootPath, "B", "u-journal.txt"), Token));
        AssertAllLinksHaveKey(index, ["u-reused.txt"], KeyOf(index.Status.Root, unsequencedFile, sequenceNumber: 6));

        // Delete F's first name (record slot 8) while link rows survive, then add another link via the journal.
        await index.ApplyJournalEntriesAsync(Volume,
        [
            JournalRecord(FileF, 1003, FolderA, "f-first.txt", UsnReason.HardLinkChange | UsnReason.Close, SequenceF),
            JournalRecord(FileF, 1004, FolderA, "f-after-first-deleted.txt",
                UsnReason.HardLinkChange | UsnReason.Close, SequenceF)
        ], new UsnJournalCursor(JournalIdentifier, 1005));
        Assert.IsNull(index.Find(Path.Combine(tree.RootPath, "A", "f-first.txt"), Token));
        AssertAllLinksHaveKey(index, ["f-scan-1.txt", "f-scan-2.txt", "f-after-first-deleted.txt"], expectedFKey);

        // Create a new file on reused record slot 8 (sequence 4) and add a link to it in the same batch (reusing one of
        // the old file's just-freed link slots). Old link rows must disappear with F's old RecordKey; new rows carry 4.
        const ushort reusedSequence = SequenceF + 1;
        var expectedReusedKey = KeyOf(index.Status.Root, FileF, reusedSequence);
        var reuseChanges = await index.ApplyJournalEntriesAsync(Volume,
        [
            JournalRecord(FileF, 1005, FolderA, "reused.txt", UsnReason.FileCreate | UsnReason.Close, reusedSequence),
            JournalRecord(FileF, 1006, FolderB, "reused-link.txt",
                UsnReason.HardLinkChange | UsnReason.Close, reusedSequence)
        ], new UsnJournalCursor(JournalIdentifier, 1007));

        Assert.IsNull(index.Find(Path.Combine(tree.RootPath, "B", "f-scan-1.txt"), Token));
        Assert.IsNull(index.Find(Path.Combine(tree.RootPath, "B", "f-scan-2.txt"), Token));
        Assert.IsNull(index.Find(Path.Combine(tree.RootPath, "A", "f-after-first-deleted.txt"), Token));
        AssertAllLinksHaveKey(index, ["reused.txt", "reused-link.txt"], expectedReusedKey);

        var deletedOldLinks = reuseChanges.Where(change => change.Kind == FileChangeKind.Deleted).ToArray();
        Assert.HasCount(3, deletedOldLinks);
        foreach (var deleted in deletedOldLinks)
        {
            Assert.AreEqual(expectedFKey, deleted.Entry.RecordKey);
        }

        var createdNewLinks = reuseChanges.Where(change => change.Kind == FileChangeKind.Created).ToArray();
        Assert.HasCount(2, createdNewLinks);
        foreach (var created in createdNewLinks)
        {
            Assert.AreEqual(expectedReusedKey, created.Entry.RecordKey);
        }
    }

    [TestMethod]
    public void RemoveThenAddAcrossTwoFiles_KilledAtEachStore_ReplaysToTheModelWithNoLostOrDoublyUsedSlot()
    {
        var first = new JournalFileReference(LinkJournal.FirstFile, SequenceF);
        var second = new JournalFileReference(LinkJournal.FirstFile + 1, SequenceG);
        using var journal = new LinkJournal(slotCapacity: 32, linkCapacity: 1, deltaCapacity: 64, namePoolCapacity: 4096);
        journal.Seed(first, LinkJournal.InA("f-main"), LinkJournal.InB("f-removed"));
        journal.Seed(second, LinkJournal.InA("g-main"));
        Assert.AreEqual(1u, journal.Block.LinkRowCount);
        Assert.AreEqual(0u, journal.Block.FreeLinkRow);

        var records = journal.Number(
            ObservedJournalSequences.RemoveHardLink(first, LinkJournal.InB("f-removed")),
            ObservedJournalSequences.AddHardLink(second, LinkJournal.InB("g-added")));

        var (images, changes) = RecordEveryStoreWithChanges(journal, records);

        Assert.HasCount(2, changes);
        Assert.AreEqual(KeyOf(journal.Indexed.Root, (uint)first.RecordNumber, first.SequenceNumber),
            changes[0].Entry.RecordKey);
        Assert.AreEqual(KeyOf(journal.Indexed.Root, (uint)second.RecordNumber, second.SequenceNumber),
            changes[1].Entry.RecordKey);

        var expectedFirst = journal.NamesOf(first.RecordNumber);
        var expectedSecond = journal.NamesOf(second.RecordNumber);
        var expectedCounts = journal.LiveCounts;
        Assert.AreEqual(1u, journal.Block.LinkRowCount);
        Assert.AreEqual(0u, journal.Block.FreeLinkRow);

        var restarted = 0;
        for (var store = 0; store < images.Count; store++)
        {
            var context = $"killed at store {store} of {images.Count - 1}";
            if (journal.TryRestart(images[store]) is { } rejection)
            {
                Assert.AreEqual(BlockValidationResult.InconsistentRegions, rejection, context);
                continue;
            }

            restarted++;
            var position = journal.Block.Header.UsnNextUsn;
            var replayed = journal.ApplyNumbered([.. records.Where(record => record.Usn >= position)]);
            foreach (var change in replayed)
            {
                var expectedRecord = change.Name == "f-removed" ? (uint)first.RecordNumber : (uint)second.RecordNumber;
                var expectedSequence = change.Name == "f-removed" ? first.SequenceNumber : second.SequenceNumber;
                Assert.AreEqual(KeyOf(journal.Indexed.Root, expectedRecord, expectedSequence),
                    change.Entry.RecordKey, context);
            }

            CollectionAssert.AreEqual(expectedFirst, journal.NamesOf(first.RecordNumber), context);
            CollectionAssert.AreEqual(expectedSecond, journal.NamesOf(second.RecordNumber), context);
            Assert.AreEqual(expectedCounts, journal.LiveCounts, context);
            Assert.AreEqual(1u, journal.Block.LinkRowCount, context);
            Assert.AreEqual(0u, journal.Block.FreeLinkRow, context);
            journal.AssertSound();
        }

        Assert.IsGreaterThan(3, restarted);
    }

    [TestMethod]
    public async Task MoreRemovesThanFreeSlots_ReusesEverySlotInOneBatchAndKeepsEachDeletedRecordKey()
    {
        await using var scenario = await LinkedWatchScenario.OpenAsync(linkCapacity: 2, includeDirectoryViewOnB: false,
            extraInitialLinksOnF: ["f-link-2.txt"], cancellationToken: Token);
        var index = scenario.VolumeIndex;
        Assert.AreEqual(2u, index.CurrentBlock!.Block.LinkCapacity);
        Assert.AreEqual(2u, index.CurrentBlock.Block.LinkRowCount);
        Assert.AreEqual(0u, index.CurrentBlock.Block.FreeLinkRow);

        var expectedFKey = KeyOf(index.Status.Root, FileF, SequenceF);
        var expectedGKey = KeyOf(index.Status.Root, FileG, SequenceG);

        var changes = await index.ApplyJournalEntriesAsync(Volume,
        [
            JournalRecord(FileF, 1001, FolderB, "f-link.txt", UsnReason.HardLinkChange | UsnReason.Close, SequenceF),
            JournalRecord(FileF, 1002, FolderB, "f-link-2.txt", UsnReason.HardLinkChange | UsnReason.Close, SequenceF),
            JournalRecord(FileG, 1003, FolderB, "g-link-1.txt", UsnReason.HardLinkChange | UsnReason.Close, SequenceG),
            JournalRecord(FileG, 1004, FolderB, "g-link-2.txt", UsnReason.HardLinkChange | UsnReason.Close, SequenceG)
        ], new UsnJournalCursor(JournalIdentifier, 1005));

        Assert.HasCount(4, changes);
        Assert.AreEqual(2u, index.CurrentBlock.Block.LinkCapacity, "Reused slots must not force link-region growth.");
        Assert.AreEqual(2u, index.CurrentBlock.Block.LinkRowCount);
        Assert.AreEqual(0u, index.CurrentBlock.Block.FreeLinkRow);
        Assert.IsFalse(index.Status.Block!.IsCapacityExhausted);
        Assert.AreEqual(expectedFKey, changes[0].Entry.RecordKey);
        Assert.AreEqual(expectedFKey, changes[1].Entry.RecordKey);
        Assert.AreEqual(expectedGKey, changes[2].Entry.RecordKey);
        Assert.AreEqual(expectedGKey, changes[3].Entry.RecordKey);
    }

    [TestMethod]
    public async Task SubscriberCancellationDuringDelivery_AndDisposalBeforeDelivery_KeepKeysAndLeakNoSlot()
    {
        await using var scenario = await LinkedWatchScenario.OpenAsync(linkCapacity: 1, includeDirectoryViewOnB: true,
            cancellationToken: Token);
        var volumeIndex = scenario.VolumeIndex;
        var directoryView = scenario.DirectoryViewOnB!;
        var expectedFKey = KeyOf(volumeIndex.Status.Root, FileF, SequenceF);
        var expectedGKey = KeyOf(volumeIndex.Status.Root, FileG, SequenceG);

        var directoryChanges = new ConcurrentQueue<FileChange>();
        directoryView.Changed += directoryChanges.Enqueue;

        var beforeDeliveryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDelivery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseFirstBatch = 1;
        volumeIndex.ScanHooksForTest.BeforeWatchChanged = () =>
        {
            if (Interlocked.Exchange(ref pauseFirstBatch, 0) == 1)
            {
                beforeDeliveryEntered.TrySetResult();
                releaseDelivery.Task.Wait(Token);
            }
        };

        var subscriberObservedKeys = new ConcurrentQueue<(FileChangeKind Kind, IndexRecordKey Key)>();
        Exception? firstSubscriberKeyFailure = null;
        FileChange? retainedDeleted = null;
        volumeIndex.Changed += change =>
        {
            if (change.Name == "f-link.txt")
            {
                retainedDeleted = change;
                try
                {
                    Assert.AreEqual(expectedFKey, change.Entry.RecordKey);
                }
                catch (Exception failure)
                {
                    firstSubscriberKeyFailure = failure;
                }

                throw new OperationCanceledException("Subscriber cancelled change handling.");
            }
        };
        volumeIndex.Changed += change => subscriberObservedKeys.Enqueue((change.Kind, change.Entry.RecordKey));

        var start = await volumeIndex.StartWatchingAsync(Token);
        Assert.AreEqual(RootOperationOutcome.Succeeded, start.Outcome, start.Exception?.Message);
        var watch = await scenario.Watches.WaitForStartAsync(Volume, 1, Token);

        var firstBatch = watch.QueueBatchAsync(
        [
            SyntheticRecord(FileF, 1001, FolderB, "f-link.txt",
                SyntheticJournalReason.HardLinkChange | SyntheticJournalReason.Close, SequenceF),
            SyntheticRecord(FileG, 1002, FolderB, "g-link.txt",
                SyntheticJournalReason.HardLinkChange | SyntheticJournalReason.Close, SequenceG)
        ], new SyntheticJournalCursor(JournalIdentifier, 1003));

        try
        {
            await beforeDeliveryEntered.Task.WaitAsync(Token);
            // Dispose the directory view while the applied batch has not yet been delivered.
            await directoryView.DisposeAsync();
        }
        finally
        {
            releaseDelivery.TrySetResult();
        }

        await firstBatch.WaitAsync(Token);
        await watch.PublishBatchAsync(
        [
            SyntheticRecord(FileG, 1003, FolderB, "g-link.txt",
                SyntheticJournalReason.HardLinkChange | SyntheticJournalReason.Close, SequenceG),
            SyntheticRecord(FileF, 1004, FolderB, "f-returned.txt",
                SyntheticJournalReason.HardLinkChange | SyntheticJournalReason.Close, SequenceF)
        ], new SyntheticJournalCursor(JournalIdentifier, 1005), Token);

        if (firstSubscriberKeyFailure is not null)
        {
            throw new AssertFailedException(
                $"Reading RecordKey during cancelled delivery failed: {firstSubscriberKeyFailure.Message}",
                firstSubscriberKeyFailure);
        }

        Assert.IsEmpty(directoryChanges);
        Assert.IsNotNull(retainedDeleted);
        Assert.AreEqual(expectedFKey, retainedDeleted.Entry.RecordKey);
        Assert.AreEqual(1u, volumeIndex.CurrentBlock!.Block.LinkCapacity);
        Assert.AreEqual(1u, volumeIndex.CurrentBlock.Block.LinkRowCount);
        Assert.AreEqual(0u, volumeIndex.CurrentBlock.Block.FreeLinkRow);
        CollectionAssert.AreEqual(
            new[]
            {
                (FileChangeKind.Deleted, expectedFKey),
                (FileChangeKind.Created, expectedGKey),
                (FileChangeKind.Deleted, expectedGKey),
                (FileChangeKind.Created, expectedFKey)
            },
            subscriberObservedKeys.ToArray());

        await volumeIndex.DisposeAsync();
        Assert.IsTrue(retainedDeleted.Entry.IsDisposed);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = retainedDeleted.Entry.RecordKey);
    }

    void AssertAllLinksHaveKey(FileIndex index, string[] expectedNames, IndexRecordKey expectedKey)
    {
        var found = new List<string>();
        foreach (var name in expectedNames)
        {
            var matches = index.Search(new SearchQuery(name, NameMatchMode.Exact), Token);
            Assert.HasCount(1, matches, $"Expected one row named {name}.");
            Assert.AreEqual(expectedKey, matches[0].RecordKey, $"Row {name} had the wrong RecordKey.");
            found.Add(matches[0].Name);
        }

        foreach (var row in index.EnumerateRows(new SearchQuery(null) { IsDirectory = false }, Token))
        {
            if (expectedNames.Contains(row.Name.ToString(), StringComparer.Ordinal))
            {
                Assert.AreEqual(expectedKey, row.RecordKey);
            }
        }

        Assert.HasCount(expectedNames.Length, found);
    }

    void AssertSupersededChangeEntry(FileIndex index, FileChange deleted, FileEntry preDeleteEntry,
        FileEntry replacementEntry, IndexRecordKey expectedKey, string expectedPath, string expectedName)
    {
        var entry = deleted.Entry;
        Assert.AreEqual(expectedKey, entry.RecordKey);
        Assert.AreEqual(index.Status.Root, entry.Root);
        Assert.IsTrue(entry.IsValid);
        Assert.IsFalse(entry.IsDisposed);
        Assert.IsTrue(entry.IsDeleted);
        Assert.AreEqual(preDeleteEntry, entry);
        Assert.AreEqual(preDeleteEntry.GetHashCode(), entry.GetHashCode());
        Assert.AreNotEqual(replacementEntry, entry);
        Assert.AreEqual($"<superseded FileEntry> ({expectedKey})", entry.ToString());
        Assert.AreEqual(expectedPath, deleted.Path);
        Assert.AreEqual(expectedName, deleted.Name);
        Assert.AreEqual(EventMoment, deleted.Timestamp);

        Assert.ThrowsExactly<InvalidOperationException>(() => _ = entry.Name);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = entry.Path);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = entry.Parent);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = entry.Size);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = entry.IsSizeKnown);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = entry.LastWriteTime);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = entry.IsLastWriteTimeKnown);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = entry.Attributes);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = entry.IsDirectory);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = entry.HasOtherLinks);
        Assert.ThrowsExactly<FileNotFoundException>(() => entry.Open(FileAccess.Read).Dispose());
        Assert.IsEmpty(entry.Children(Token));
        Assert.ThrowsExactly<ArgumentException>(
            () => index.Search(new SearchQuery(null) { Subtree = entry }, Token));

        var pinned = PinnedRootBlock.Current(index.CurrentBlock!);
        var plan = InlineContentPlan.Create(pinned, [entry], Token);
        Assert.AreSequenceEqual([(0, InlineContentOutcome.Superseded)], plan.Decided);
        Assert.IsEmpty(plan.SortReads().Requests);
    }

    static (List<byte[]> Images, IReadOnlyList<FileChange> Changes) RecordEveryStoreWithChanges(LinkJournal journal,
        IReadOnlyList<UsnJournalEntry> records)
    {
        List<byte[]> images = [journal.TakeImage()];
        var writer = journal.Writer;
        writer.Hooks._stored = () => images.Add(journal.TakeImage());
        var changes = new JournalMutator(writer).ApplyWhole(journal.Indexed, records, LinkJournal.JournalIdentifier,
            records[^1].Usn + 1);
        writer.Hooks._stored = null;
        return (images, changes);
    }

    static MftRecord DirectoryRecord(ulong recordNumber, ulong parentRecordNumber, string name, ushort sequenceNumber) =>
        new(recordNumber, parentRecordNumber,
            new MftRecordFields(flags: 3, FileAttributes.Directory, size: 0, modifiedFileTime: 0, sequenceNumber,
                parentSequenceNumber: 1), name);

    static MftRecord FileRecord(ulong recordNumber, ulong parentRecordNumber, string name, ushort sequenceNumber,
        long size) =>
        new(recordNumber, parentRecordNumber,
            new MftRecordFields(flags: 1, FileAttributes.Archive, size, modifiedFileTime: 0, sequenceNumber,
                parentSequenceNumber: 1), name);

    static unsafe MftParsedSlice PackedLink(ulong recordNumber, ushort sequenceNumber, ulong parentRecordNumber,
        string name)
    {
        var bytes = new byte[MFTLibNative.NativeCompactLinkSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, recordNumber);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), parentRecordNumber);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(24), (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(26), sequenceNumber);
        fixed (byte* link = bytes)
        fixed (char* units = name)
        {
            return MftParsedSlice.CopyLinksFromNative(link, 1, MFTLibNative.NativeCompactLinkSize, (ushort*)units,
                (ulong)name.Length);
        }
    }

    sealed class BlockWriterLinkSink : IMftLinkRowSink
    {
        const RowFlags CopiedFlags =
            RowFlags.InUse | RowFlags.Directory | RowFlags.SizeUnknown | RowFlags.LastWriteTimeUnknown;

        public WriteRefusal TryAddLink(BlockWriter writer, BlockAccessScope access, in MftScannedLink link,
            ReadOnlySpan<char> name)
        {
            access.Validate(writer.Block);
            var data = writer.Block.RowAt(link.RecordNumber);
            var columns = new RowColumns(link.ParentRecordNumber, data.Flags & CopiedFlags, data.Attributes,
                data.Size, data.ModifiedTicks, link.SequenceNumber);
            return writer.TryAddLinkRow(link.RecordNumber, name, in columns, out _);
        }
    }

    sealed class SyntheticEveryNameSliceSource(IReadOnlyList<MftRecord> records, IReadOnlyList<MftParsedSlice> links)
        : IMftSliceSource
    {
        public MftRowValidation Validation => MftRowValidation.None;

        public IEnumerable<MftParsedSlice> Slices() => [MftParsedSlice.Pack(records), .. links];

        public MftSliceCompletion Finish() => new(0, []);

        public void Dispose()
        {
        }
    }

    sealed class LinkedWatchScenario : IAsyncDisposable
    {
        readonly MemoryCacheDirectory _cache = new(new FakeTimeProvider());
        readonly MemoryDirectoryTree _tree;
        readonly VolumeScanRegistry _registry = new();
        readonly ulong _volumeSerial = TestVolumeSerial.GetNext();
        FileIndex? _volumeIndex;

        LinkedWatchScenario(string rootPath, ScriptedWatchSource watches)
        {
            _tree = new MemoryDirectoryTree(rootPath);
            _tree.AddDirectory(Path.Combine(rootPath, "A"));
            _tree.AddDirectory(Path.Combine(rootPath, "B"));
            Watches = watches;
        }

        public FileIndex VolumeIndex =>
            _volumeIndex ?? throw new InvalidOperationException("The volume index has not opened.");

        public FileIndex? DirectoryViewOnB { get; private set; }

        public ScriptedWatchSource Watches { get; }

        public string PathIn(params string[] segments) => Path.Combine([_tree.RootPath, .. segments]);

        public static async Task<LinkedWatchScenario> OpenAsync(uint linkCapacity, bool includeDirectoryViewOnB,
            string[]? extraInitialLinksOnF = null, CancellationToken cancellationToken = default)
        {
            var watches = new ScriptedWatchSource();
            var rootPath = Path.Combine(TestRootDirectory.For('T'), $"link-change-{Guid.NewGuid():N}");
            var scenario = new LinkedWatchScenario(rootPath, watches);
            try
            {
                var mftSource = new MftIndexSource(
                    (request, token) => Task.FromResult(new MftBlockProduceResult(
                        BuildBlock(request, linkCapacity, extraInitialLinksOnF, token), 0)),
                    watches.IndexSource);

                var volumeOptions = SyntheticVolumeFacts.Apply(scenario._cache.Apply(new FileIndexOptions
                {
                    Root = Volume,
                    Producer = ProducerSelection.MftOnly,
                    CacheMode = CacheMode.Persistent,
                    MftSource = mftSource,
                    DirectorySource = scenario._tree,
                    ScanRegistry = scenario._registry
                }), scenario._volumeSerial, volume: Volume, volumeRootDirectory: scenario._tree.RootPath);

                scenario._volumeIndex = await FileIndex.OpenAsync(volumeOptions, cancellationToken);
                Assert.AreEqual(RootState.Ready, scenario._volumeIndex.Status.State,
                    scenario._volumeIndex.Status.Failure?.Message);

                if (includeDirectoryViewOnB)
                {
                    var directoryOptions = SyntheticVolumeFacts.Apply(scenario._cache.Apply(new FileIndexOptions
                    {
                        Root = RootKey.FromDirectory(scenario.PathIn("B")),
                        Producer = ProducerSelection.MftOnly,
                        CacheMode = CacheMode.Persistent,
                        MftSource = mftSource,
                        DirectorySource = scenario._tree,
                        ScanRegistry = scenario._registry
                    }), scenario._volumeSerial, volume: Volume, volumeRootDirectory: scenario._tree.RootPath);

                    scenario.DirectoryViewOnB = await FileIndex.OpenAsync(directoryOptions, cancellationToken);
                    Assert.AreEqual(RootState.Ready, scenario.DirectoryViewOnB.Status.State,
                        scenario.DirectoryViewOnB.Status.Failure?.Message);
                }

                return scenario;
            }
            catch
            {
                await scenario.DisposeAsync();
                throw;
            }
        }

        static BlockFile BuildBlock(MftBlockProduceRequest request, uint linkCapacity,
            string[]? extraInitialLinksOnF, CancellationToken cancellationToken)
        {
            var slotCapacity = Math.Max(64u, request.MinimumCapacities.SlotCapacity);
            var nameEntryCapacity = Math.Max(256u, request.MinimumCapacities.NameEntryCapacity);
            var namePoolCapacity = Math.Max(1u << 16, request.MinimumCapacities.NamePoolCapacity);
            var deltaCapacity = Math.Max(64u, request.MinimumCapacities.DeltaCapacity);
            var plannedLinks = Math.Max(linkCapacity, request.MinimumCapacities.LinkCapacity);

            var block = BlockFile.Create(new BlockFileCreateOptions
            {
                Path = request.BlockPath,
                Root = request.Volume,
                VolumeSerial = request.VolumeSerial,
                ProducerKind = ProducerKind.Mft,
                Store = request.Store,
                RootRow = RootRecord,
                SlotCapacity = slotCapacity,
                NameEntryCapacity = nameEntryCapacity,
                NamePoolCapacity = namePoolCapacity,
                DeltaCapacity = deltaCapacity,
                LinkCapacity = plannedLinks,
                HoldsEveryName = true,
                DeleteOnClose = request.DeleteOnClose,
                Diagnostics = request.Diagnostics,
                CacheTag = request.CacheTag,
                ScanShape = request.ScanShape
            });

            try
            {
                var writer = new BlockWriter(block);
                var directoryColumns = new RowColumns(RootRecord, RowFlags.InUse | RowFlags.Directory,
                    (uint)FileAttributes.Directory, 0, ScanMoment.Ticks, 1);
                LinkBlocks.Accept(writer.TryWriteRow(RootRecord, ".", directoryColumns));
                LinkBlocks.Accept(writer.TryWriteRow(FolderA, "A", directoryColumns));
                LinkBlocks.Accept(writer.TryWriteRow(FolderB, "B", directoryColumns));

                var columnsF = new RowColumns(FolderA, RowFlags.InUse, (uint)FileAttributes.Archive, 100,
                    ScanMoment.Ticks, SequenceF);
                var columnsG = new RowColumns(FolderA, RowFlags.InUse, (uint)FileAttributes.Archive, 200,
                    ScanMoment.Ticks, SequenceG);
                LinkBlocks.Accept(writer.TryWriteRow(FileF, "f-main.txt", columnsF));
                LinkBlocks.Accept(writer.TryWriteRow(FileG, "g-main.txt", columnsG));
                LinkBlocks.Accept(writer.TryAddLinkRow(FileF, "f-link.txt", columnsF with { ParentRow = FolderB }, out _));
                foreach (var extra in extraInitialLinksOnF ?? [])
                {
                    LinkBlocks.Accept(writer.TryAddLinkRow(FileF, extra, columnsF with { ParentRow = FolderB }, out _));
                }

                writer.SetJournalCursor(new UsnJournalCursor(JournalIdentifier, InitialNextUsn));
                writer.Complete(ScanMoment, null, cancellationToken: cancellationToken);
                return block;
            }
            catch
            {
                block.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (DirectoryViewOnB is not null)
            {
                await DirectoryViewOnB.DisposeAsync();
            }

            if (_volumeIndex is not null)
            {
                await _volumeIndex.DisposeAsync();
            }

            _cache.Dispose();
        }
    }
}
