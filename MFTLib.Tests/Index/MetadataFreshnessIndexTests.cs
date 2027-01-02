using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Through a real <see cref="FileIndex" /> over a seeded cache block: a journal event never replaces a scanned
///     last-write time with its own time, child changes without a parent record leave the parent directory's time
///     and known flag unchanged, a known row survives an unrelated batch until a relevant close carrying data
///     reasons invalidates it, invalidated and journal-created metadata reads as unknown, a last-write range query
///     excludes unknown rows, <see cref="IndexRow" /> exposes the same columns as <see cref="FileEntry" />, and the
///     flags survive a cache reopen and are replaced by a rescan's observations. The index has no watch and no live
///     journal: batches are applied through the test extensions.
/// </summary>
[TestClass]
public sealed class MetadataFreshnessIndexTests : IndexTreeTestBase
{
    protected override bool UsesMemoryTree => true;

    const ulong Serial = 0x2468;
    static readonly DateTime ScannedMoment = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    static readonly DateTime OtherScannedMoment = new(2021, 6, 7, 8, 9, 10, DateTimeKind.Utc);
    static readonly DateTime EventMoment = new(2026, 10, 14, 0, 0, 0, DateTimeKind.Utc);
    static readonly SyntheticJournalCursor Cursor = new(7, 4096);

    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    protected override bool SeedDocuments => false;

    static SyntheticRow[] Rows(long reportSize = 1234) =>
    [
        new SyntheticRow(5, ".", 5) { IsDirectory = true, Attributes = FileAttributes.Directory, LastWriteTime = ScannedMoment },
        new SyntheticRow(6, "documents", 5) { IsDirectory = true, Attributes = FileAttributes.Directory, LastWriteTime = ScannedMoment },
        new SyntheticRow(7, "report.txt", 6)
        {
            Size = reportSize,
            Attributes = FileAttributes.Archive,
            LastWriteTime = ScannedMoment
        },
        new SyntheticRow(8, "stamped-by-journal.txt", 6) { Size = 5, IsLastWriteTimeUnknown = true },
        new SyntheticRow(9, "other.txt", 6) { Size = 77, LastWriteTime = OtherScannedMoment }
    ];

    FileIndexOptions CacheOnly() =>
        Fixture.Options(volumeSerial: Serial, producer: ProducerSelection.MftOnly, cacheMode: CacheMode.ExistingOnly) with
        {
            MftSource = new MftIndexSource((_, _) => throw new InvalidOperationException("the cache must satisfy the open"))
        };

    string Seed() =>
        SyntheticBlock.WriteCached(Fixture.MemoryCache, new VolumeKey('T'), Serial,
            new SyntheticBlockOptions { JournalCursor = Cursor, ScanTimestamp = ScannedMoment }, Rows());

    static SyntheticJournalRecord Record(ulong recordNumber, ulong parent, string name, SyntheticJournalReason reason,
        FileAttributes attributes = FileAttributes.Archive) =>
        new()
        {
            RecordNumber = recordNumber,
            ParentRecordNumber = parent,
            Usn = 100 + (long)recordNumber,
            FileName = name,
            Reason = reason,
            FileAttributes = attributes,
            Timestamp = EventMoment
        };

    static FileEntry Named(FileIndex index, string name) =>
        index.Search(new SearchQuery(name, NameMatchMode.Exact), CancellationToken.None).Single();

    [TestMethod]
    public async Task SeededUnknownRow_ReadsMinValueAndIsExcludedFromEveryBoundedQuery()
    {
        Seed();
        await using var index = await FileIndex.OpenAsync(CacheOnly(), Token);

        var unknown = Named(index, "stamped-by-journal.txt");
        Assert.IsFalse(unknown.IsLastWriteTimeKnown);
        Assert.AreEqual(DateTime.MinValue, unknown.LastWriteTime);

        var farFuture = new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var upper = index.Search(new SearchQuery(null) { IsDirectory = false, LastWriteTimeMaximum = farFuture }, TestContext.CancellationToken);
        Assert.AreSequenceEqual(["report.txt", "other.txt"], [.. upper.Select(entry => entry.Name)], SequenceOrder.InAnyOrder);

        var lower = index.Search(new SearchQuery(null) { IsDirectory = false, LastWriteTimeMinimum = DateTime.MinValue }, TestContext.CancellationToken);
        Assert.AreSequenceEqual(["report.txt", "other.txt"], [.. lower.Select(entry => entry.Name)], SequenceOrder.InAnyOrder);

        var unbounded = index.Search(new SearchQuery(null) { IsDirectory = false }, TestContext.CancellationToken);
        Assert.HasCount(3, unbounded, "Without a last-write bound the unknown row is an ordinary row.");
    }

    [TestMethod]
    public async Task Rename_KeepsTheScannedLastWriteTimeSoAnEventDateQueryDoesNotFindIt()
    {
        Seed();
        await using var index = await FileIndex.OpenAsync(CacheOnly(), Token);

        var changes = await FileIndexTestAccess.ApplyJournalEntriesAsync(index,
            [Record(7, 6, "renamed.txt", SyntheticJournalReason.RenameNewName)], Cursor);

        Assert.AreEqual(FileChangeKind.Renamed, changes.Single().Kind);
        var renamed = Named(index, "renamed.txt");
        Assert.IsTrue(renamed.IsLastWriteTimeKnown);
        Assert.AreEqual(ScannedMoment, renamed.LastWriteTime);
        Assert.AreEqual(1234, renamed.Size);
        Assert.AreEqual(EventMoment, changes.Single().Timestamp);

        var foundByEventDate = index.Search(new SearchQuery("renamed") { LastWriteTimeMinimum = EventMoment }, TestContext.CancellationToken);
        Assert.IsEmpty(foundByEventDate);
    }

    [TestMethod]
    [DataRow(SyntheticJournalReason.DataExtend, 1234L)]
    [DataRow(SyntheticJournalReason.DataExtend, 0L)]
    [DataRow(SyntheticJournalReason.DataTruncation, 1234L)]
    public async Task ContentChange_MarksTheEntryUnknownAndTheRangeQueryExcludesIt(
        SyntheticJournalReason reason, long scannedSize)
    {
        var producer = new SyntheticMftProducer(_ => Rows(scannedSize)) { JournalCursor = Cursor };
        await using var index = await FileIndex.OpenAsync(
            Fixture.Options(volumeSerial: Serial, producer: ProducerSelection.MftOnly) with
            {
                MftSource = new MftIndexSource(producer.Producer)
            }, Token);
        Assert.AreEqual(scannedSize, Named(index, "report.txt").Size);

        await FileIndexTestAccess.ApplyJournalEntriesAsync(index,
            [Record(7, 6, "report.txt", reason)], Cursor);

        var changed = Named(index, "report.txt");
        Assert.IsFalse(changed.IsSizeKnown);
        Assert.AreEqual(0L, changed.Size);
        Assert.AreEqual(scannedSize, changed.LastObservedSize);
        var matches = 0;
        foreach (var row in index.EnumerateRows(new SearchQuery("report.txt", NameMatchMode.Exact), Token))
        {
            Assert.IsFalse(row.IsSizeKnown);
            Assert.AreEqual(0L, row.Size);
            Assert.AreEqual(scannedSize, row.LastObservedSize);
            matches++;
        }

        Assert.AreEqual(1, matches);
        Assert.IsEmpty(index.Search(new SearchQuery("report") { SizeMinimum = 0 }, Token));
        Assert.IsEmpty(index.Search(new SearchQuery("report") { SizeMaximum = scannedSize }, Token));
        Assert.IsFalse(changed.IsLastWriteTimeKnown);
        Assert.AreEqual(DateTime.MinValue, changed.LastWriteTime);
        var ranged = index.Search(new SearchQuery("report")
        {
            LastWriteTimeMinimum = ScannedMoment,
            LastWriteTimeMaximum = EventMoment
        }, TestContext.CancellationToken);
        Assert.IsEmpty(ranged);
    }

    [TestMethod]
    public async Task BasicInfoChange_MarksOnlyTheLastWriteTimeUnknown()
    {
        Seed();
        await using var index = await FileIndex.OpenAsync(CacheOnly(), Token);

        await FileIndexTestAccess.ApplyJournalEntriesAsync(index,
            [Record(7, 6, "report.txt", SyntheticJournalReason.BasicInformationChange, FileAttributes.Hidden)], Cursor);

        var changed = Named(index, "report.txt");
        Assert.IsFalse(changed.IsLastWriteTimeKnown);
        Assert.IsTrue(changed.IsSizeKnown);
        Assert.AreEqual(1234, changed.Size);
        Assert.AreEqual(FileAttributes.Hidden, changed.Attributes);
    }

    [TestMethod]
    public async Task JournalCreatedEntry_IsUnknownForSizeAndLastWriteTime()
    {
        Seed();
        await using var index = await FileIndex.OpenAsync(CacheOnly(), Token);

        var change = (await FileIndexTestAccess.ApplyJournalEntriesAsync(index,
            [Record(10, 6, "created.txt", SyntheticJournalReason.FileCreate)], Cursor)).Single();

        Assert.AreEqual(FileChangeKind.Created, change.Kind);
        Assert.IsFalse(change.Entry.IsSizeKnown);
        Assert.IsNull(change.Entry.LastObservedSize);
        Assert.IsFalse(change.Entry.IsLastWriteTimeKnown);
        Assert.AreEqual(DateTime.MinValue, change.Entry.LastWriteTime);
        Assert.IsEmpty(index.Search(new SearchQuery("created") { LastWriteTimeMaximum = EventMoment }, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task EnumerateRows_ExposesEveryFileEntryColumnWithoutMaterializingAnEntry()
    {
        Seed();
        await using var index = await FileIndex.OpenAsync(CacheOnly(), Token);
        await FileIndexTestAccess.ApplyJournalEntriesAsync(index,
        [
            Record(7, 6, "renamed.txt", SyntheticJournalReason.RenameNewName, FileAttributes.ReadOnly),
            Record(9, 6, "other.txt", SyntheticJournalReason.BasicInformationChange, FileAttributes.Hidden),
            Record(10, 6, "created.txt", SyntheticJournalReason.FileCreate)
        ], Cursor);

        var compared = 0;
        foreach (var row in index.EnumerateRows(new SearchQuery(null) { IncludeDeleted = true }, Token))
        {
            var entry = row.ToEntry();
            Assert.AreEqual(entry.Size, row.Size, entry.Name);
            Assert.AreEqual(entry.LastObservedSize, row.LastObservedSize, entry.Name);
            Assert.AreEqual(entry.IsSizeKnown, row.IsSizeKnown, entry.Name);
            Assert.AreEqual(entry.LastWriteTime, row.LastWriteTime, entry.Name);
            Assert.AreEqual(entry.IsLastWriteTimeKnown, row.IsLastWriteTimeKnown, entry.Name);
            Assert.AreEqual(entry.Attributes, row.Attributes, entry.Name);
            Assert.AreEqual(entry.IsDirectory, row.IsDirectory, entry.Name);
            Assert.AreEqual(entry.IsDeleted, row.IsDeleted, entry.Name);
            compared++;
        }

        Assert.AreEqual(6, compared, "The root, the directory and four files.");
        var renamed = Named(index, "renamed.txt");
        Assert.AreEqual(FileAttributes.ReadOnly, renamed.Attributes);
        Assert.AreEqual(ScannedMoment, renamed.LastWriteTime);
    }

    [TestMethod]
    public async Task CacheReopen_KeepsTheFlagsAndValuesTheJournalLeft()
    {
        var blockPath = Seed();
        await using (var first = await FileIndex.OpenAsync(CacheOnly(), Token))
        {
            await FileIndexTestAccess.ApplyJournalEntriesAsync(first,
            [
                Record(7, 6, "report.txt", SyntheticJournalReason.DataExtend),
                Record(9, 6, "other.txt", SyntheticJournalReason.RenameNewName)
            ], Cursor);
        }

        var stored = SyntheticBlock.ReadRows(Fixture.MemoryCache, blockPath, Serial).ToDictionary(row => row.Row);
        Assert.IsTrue(stored[7].IsLastWriteTimeUnknown);
        Assert.IsNull(stored[7].Size);
        Assert.IsFalse(stored[9].IsLastWriteTimeUnknown);
        Assert.AreEqual(OtherScannedMoment, stored[9].LastWriteTime);

        await using var reopened = await FileIndex.OpenAsync(CacheOnly(), Token);
        var content = Named(reopened, "report.txt");
        Assert.IsFalse(content.IsLastWriteTimeKnown);
        Assert.IsFalse(content.IsSizeKnown);
        Assert.AreEqual(0L, content.Size);
        Assert.AreEqual(1234L, content.LastObservedSize);
        var renamed = Named(reopened, "other.txt");
        Assert.IsTrue(renamed.IsLastWriteTimeKnown);
        Assert.AreEqual(OtherScannedMoment, renamed.LastWriteTime);
    }

    [TestMethod]
    public async Task Rescan_ReplacesUnknownMetadataWithTheScansObservations()
    {
        var files = Rows().ToDictionary(row => row.Row);
        files[8] = files[8] with { IsLastWriteTimeUnknown = false, LastWriteTime = ScannedMoment };
        var producer = new SyntheticMftProducer(_ => files.Values)
        {
            JournalCursor = Cursor,
            ScanTimestamp = ScannedMoment
        };
        await using var index = await FileIndex.OpenAsync(
            Fixture.Options(volumeSerial: Serial, producer: ProducerSelection.MftOnly) with
            {
                MftSource = new MftIndexSource(producer.Producer)
            }, Token);
        files[7] = files[7] with { Size = 0 };
        await FileIndexTestAccess.ApplyJournalEntriesAsync(index,
        [
            Record(7, 6, "report.txt", SyntheticJournalReason.DataTruncation),
            Record(8, 6, "stamped-by-journal.txt", SyntheticJournalReason.BasicInformationChange)
        ], Cursor);
        var truncated = Named(index, "report.txt");
        Assert.IsFalse(truncated.IsLastWriteTimeKnown);
        Assert.IsFalse(truncated.IsSizeKnown);
        Assert.AreEqual(1234L, truncated.LastObservedSize);

        await index.RescanAsync(Token);

        var rescanned = Named(index, "report.txt");
        Assert.IsTrue(rescanned.IsLastWriteTimeKnown);
        Assert.IsTrue(rescanned.IsSizeKnown);
        Assert.AreEqual(ScannedMoment, rescanned.LastWriteTime);
        Assert.AreEqual(0L, rescanned.Size);
        Assert.AreEqual(0L, rescanned.LastObservedSize);
        Assert.IsTrue(Named(index, "stamped-by-journal.txt").IsLastWriteTimeKnown);
    }

    [TestMethod]
    public async Task ChildCreateRenameAndDeleteWithoutParentRecord_KeepParentDirectoryLastWriteTime()
    {
        Seed();
        await using var index = await FileIndex.OpenAsync(CacheOnly(), Token);

        var changes = await FileIndexTestAccess.ApplyJournalEntriesAsync(index,
        [
            Record(10, 6, "child.txt", SyntheticJournalReason.FileCreate | SyntheticJournalReason.Close) with { Usn = 4100 },
            Record(10, 6, "child.txt", SyntheticJournalReason.RenameOldName) with { Usn = 4101 },
            Record(10, 6, "renamed-child.txt", SyntheticJournalReason.RenameNewName | SyntheticJournalReason.Close) with { Usn = 4102 },
            Record(10, 6, "renamed-child.txt", SyntheticJournalReason.FileDelete | SyntheticJournalReason.Close) with { Usn = 4103 }
        ], new SyntheticJournalCursor(Cursor.JournalIdentifier, 4104));

        Assert.AreSequenceEqual(
            [FileChangeKind.Created, FileChangeKind.Renamed, FileChangeKind.Deleted],
            [.. changes.Select(change => change.Kind)]);

        var parent = Named(index, "documents");
        Assert.IsTrue(parent.IsLastWriteTimeKnown);
        Assert.AreEqual(ScannedMoment, parent.LastWriteTime);

        var matchedRows = 0;
        foreach (var row in index.EnumerateRows(new SearchQuery("documents", NameMatchMode.Exact), Token))
        {
            Assert.IsTrue(row.IsLastWriteTimeKnown);
            Assert.AreEqual(ScannedMoment, row.LastWriteTime);
            matchedRows++;
        }

        Assert.AreEqual(1, matchedRows);
    }

    [TestMethod]
    public async Task KnownRowAcrossUnmatchedBatch_StaysKnownUntilFirstCloseWithDataReasonsInvalidatesIt()
    {
        Seed();
        await using var index = await FileIndex.OpenAsync(CacheOnly(), Token);

        await FileIndexTestAccess.ApplyJournalEntriesAsync(index,
        [
            Record(9, 6, "other-renamed.txt", SyntheticJournalReason.RenameNewName | SyntheticJournalReason.Close) with { Usn = 4100 }
        ], new SyntheticJournalCursor(Cursor.JournalIdentifier, 4101));

        var kept = Named(index, "report.txt");
        Assert.IsTrue(kept.IsSizeKnown);
        Assert.AreEqual(1234, kept.Size);
        Assert.IsTrue(kept.IsLastWriteTimeKnown);
        Assert.AreEqual(ScannedMoment, kept.LastWriteTime);

        var closeChanges = await FileIndexTestAccess.ApplyJournalEntriesAsync(index,
        [
            Record(7, 6, "report.txt",
                SyntheticJournalReason.DataOverwrite | SyntheticJournalReason.DataExtend | SyntheticJournalReason.Close) with
            {
                Usn = 4102
            }
        ], new SyntheticJournalCursor(Cursor.JournalIdentifier, 4103));

        Assert.AreEqual(FileChangeKind.Modified, closeChanges.Single().Kind);
        var invalidated = Named(index, "report.txt");
        Assert.IsFalse(invalidated.IsSizeKnown);
        Assert.AreEqual(0, invalidated.Size);
        Assert.IsFalse(invalidated.IsLastWriteTimeKnown);
        Assert.AreEqual(DateTime.MinValue, invalidated.LastWriteTime);
    }
}
