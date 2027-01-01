using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class DirectoryAttributeProjectionTests
{
    const FileAttributes HiddenSystem = FileAttributes.Hidden | FileAttributes.System;
    const FileAttributes RawHighBit = (FileAttributes)0x10000000;
    const FileAttributes DirectoryBit = FileAttributes.Directory;
    const FileAttributes Archive = FileAttributes.Archive;
    const string CacheName = "cache";
    const string HiddenName = "hidden-system";
    const string FileName = "file.txt";
    const int CacheRecord = 6;
    const int HiddenRecord = 7;
    const int FileRecord = 12;
    const char Volume = 'T';
    const string Sentinel = "watch-delivered.txt";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task DumpScan_ProjectsDirectoryBitFromRecordKind()
    {
        using var directory = new TempDirectory();
        var dump = WriteDump(directory.Path);
        var token = TestContext.CancellationToken;

        await using var index = await FileIndex.OpenAsync(new FileIndexOptions
        {
            MftSource = MftIndexSources.FromMftDumpFile(dump, Volume),
            BlockStore = MemoryBlockDirectory.Anonymous
        }, token);

        AssertRows(index, Archive, token);
    }

    [TestMethod]
    public async Task DirectoryAttributeProjection_PreservesKindAcrossScanCloseAndCacheReopen()
    {
        using var directory = new TempDirectory();
        using var cache = new TempDirectory(create: false);
        var records = DirectParse.ParseFile(WriteDump(directory.Path), out _);
        var token = TestContext.CancellationToken;
        await using var broker = new ScriptedWatchBrokerHarness(token,
            scanVolume: (_, _, _, _, _, _) => [records]);
        var options = new FileIndexOptions
        {
            CacheMode = CacheMode.Persistent,
            CacheDirectory = cache.Path,
            MftSource = new BrokerMftBlockProducer(broker.ConnectAsync).CreateIndexSource()
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey(Volume), directory.Path, 123u));
        const FileAttributes updatedFileAttributes = Archive | FileAttributes.ReadOnly;
        await using (var index = await FileIndex.OpenAsync(options, token))
        {
            Assert.AreEqual(BlockOrigin.ProducedByScan, index.Status.Block!.Origin);
            AssertRows(index, Archive, token);
            var generation = index.Status.Block.Generation;
            var tip = ScriptedWatchBrokerHarness.DefaultTip;
            await index.ApplyJournalEntriesAsync([Close(CacheRecord, CacheName, DirectoryBit, tip.NextUsn)],
                new UsnJournalCursor(tip.JournalIdentifier, tip.NextUsn + 1));
            Assert.AreEqual(generation, index.Status.Block!.Generation, "A same-kind close did not change the row.");
            AssertRow(index, CacheName, DirectoryBit, isDirectory: true, token);

            var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            index.Changed += change =>
            {
                if (change.Name == Sentinel)
                {
                    delivered.TrySetResult();
                }
            };
            Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.StartWatchingAsync(token)).Outcome);
            var run = await broker.Watch(Volume).RunAsync(1);
            var usn = run.Since.NextUsn;
            run.Push([
                Close(CacheRecord, CacheName, DirectoryBit, usn),
                Close(HiddenRecord, HiddenName, HiddenSystem, usn + 1),
                Close(FileRecord, FileName, DirectoryBit | updatedFileAttributes, usn + 2),
                JournalEntries.Create(13, usn + 3, Sentinel, UsnReason.FileCreate | UsnReason.Close, Archive, sequenceNumber: 1)
            ], nextUsn: usn + 4);
            await delivered.Task.WaitAsync(token);
            AssertRows(index, updatedFileAttributes, token);
            Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.StopWatchingAsync(token)).Outcome);
        }

        await using var reopened = await FileIndex.OpenAsync(options with { CacheMode = CacheMode.ExistingOnly }, token);
        Assert.AreEqual(BlockOrigin.WarmStartedFromCache, reopened.Status.Block!.Origin);
        AssertRows(reopened, updatedFileAttributes, token);
    }

    static string WriteDump(string directory) => MftDumpFixture.WriteFile(directory, MftDumpFixture.Build(1024, 16,
        new Dictionary<int, DumpRecord>
        {
            [0] = new("$MFT", 5),
            [5] = new(".", 5) { IsDirectory = true },
            [CacheRecord] = new(CacheName, 5) { IsDirectory = true, FileAttributes = 0 },
            [HiddenRecord] = new(HiddenName, 5) { IsDirectory = true, FileAttributes = (uint)HiddenSystem },
            [8] = new("high-bit", 5) { IsDirectory = true, FileAttributes = (uint)RawHighBit },
            [9] = new("fallback-zero", 5) { IsDirectory = true, FileAttributes = 0, OmitStandardInformation = true },
            [10] = new("fallback-hidden-system", 5)
            { IsDirectory = true, FileAttributes = (uint)HiddenSystem, OmitStandardInformation = true },
            [11] = new("fallback-high-bit", 5)
            { IsDirectory = true, FileAttributes = (uint)RawHighBit, OmitStandardInformation = true },
            [FileRecord] = new(FileName, 5) { FileAttributes = (uint)(DirectoryBit | Archive) }
        }));

    static UsnJournalEntry Close(ulong record, string name, FileAttributes attributes, long usn) =>
        JournalEntries.Create(record, usn, name, fileAttributes: attributes, sequenceNumber: 1);

    static void AssertRows(FileIndex index, FileAttributes fileAttributes, CancellationToken token)
    {
        AssertRow(index, CacheName, DirectoryBit, isDirectory: true, token);
        AssertRow(index, HiddenName, DirectoryBit | HiddenSystem, isDirectory: true, token);
        AssertRow(index, "high-bit", DirectoryBit | RawHighBit, isDirectory: true, token);
        AssertRow(index, "fallback-zero", DirectoryBit, isDirectory: true, token);
        AssertRow(index, "fallback-hidden-system", DirectoryBit | HiddenSystem, isDirectory: true, token);
        AssertRow(index, "fallback-high-bit", DirectoryBit | RawHighBit, isDirectory: true, token);
        AssertRow(index, FileName, fileAttributes, isDirectory: false, token);
    }

    static void AssertRow(FileIndex index, string name, FileAttributes attributes, bool isDirectory, CancellationToken token)
    {
        var query = new SearchQuery(name, NameMatchMode.Exact);
        var entry = index.Search(query, token).Single();
        Assert.AreEqual(attributes, entry.Attributes, name);
        Assert.AreEqual(isDirectory, entry.IsDirectory, name);
        foreach (var row in index.EnumerateRows(query, token))
        {
            Assert.AreEqual(attributes, row.Attributes, name);
            Assert.AreEqual(isDirectory, row.IsDirectory, name);
            return;
        }

        Assert.Fail($"IndexRow missing for {name}.");
    }
}
