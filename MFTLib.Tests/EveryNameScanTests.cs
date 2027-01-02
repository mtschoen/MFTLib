using System.Text;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     Each further non-DOS
///     name reaches the link sink once, through the native volume and dump parses over synthetic records.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed partial class EveryNameScanTests : IDisposable
{
    readonly TempDirectory _directory = new("mftlib-every-name");

    public TestContext TestContext { get; set; } = null!;

    public void Dispose()
    {
        NativeTestHooks.NativeResetTestState();
        MFTLibNative.Hooks.ResetToDefaults();
        FileUtilities.Hooks.ResetToDefaults();
        _directory.Dispose();
    }

    // The volume path reads four records at a time, so names and bases cross chunks and the name pool grows with each.
    [TestMethod]
    [DataRow(4u, 1u, DisplayName = "one thread, a chunk for every four records")]
    [DataRow(4u, 4u, DisplayName = "a thread for every record")]
    [DataRow(64u, 4u, DisplayName = "one chunk")]
    public void Volume_EveryName_DeliversEachNameOfEachFileOnce(uint chunkRecords, uint threads)
    {
        var records = HardLinkVolume.Records();
        NativeTestHooks.NativeSetMaxThreads(threads);
        var sink = new RecordingLinkSink();

        using var scanned = ScanVolume(HardLinkVolume.Build(records), chunkRecords,
            sink);

        Assert.AreSequenceEqual(HardLinkVolume.Names(records),
            HardLinkVolume.Sorted(Rows(scanned.Block).Concat(sink.Links)));
        Assert.AreEqual(0L, scanned.Result.SkippedRecordCount);
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public void Dump_EveryName_DeliversEachNameOfEachFileOnce()
    {
        var records = HardLinkVolume.Records();
        records[0] = records[0] with { OmitFileName = true };
        records.Remove(16);
        var sink = new RecordingLinkSink();

        using var scanned = ScanDump(HardLinkVolume.Build(records), sink);

        Assert.AreSequenceEqual(HardLinkVolume.Names(records),
            HardLinkVolume.Sorted(Rows(scanned.Block).Concat(sink.Links)));
    }

    [TestMethod]
    public void Volume_EveryName_HandsOverLinksAfterTheirRowsHaveTheirSizes()
    {
        var sink = new RecordingLinkSink();

        using var scanned = ScanVolume(HardLinkVolume.Build(HardLinkVolume.Records()), 4,
            sink);

        var sizes = sink.Links.Zip(sink.RowSizes).Where(pair => pair.First.RecordNumber == 14).ToArray();
        Assert.AreSequenceEqual(["second.txt", "third.txt"], sizes.Select(pair => pair.First.Name).ToArray());
        Assert.IsTrue(sizes.All(pair => pair.Second == HardLinkVolume.ExtensionDataSize),
            "the size from the extension record is on the row before its links arrive");
    }

    [TestMethod]
    public void Volume_IncludeFreed_GivesAFreedRecordNoLinks()
    {
        var sink = new RecordingLinkSink();

        using var scanned = ScanVolume(HardLinkVolume.Build(HardLinkVolume.Records()), 64,
            sink, includeFreed: true);

        Assert.IsTrue(scanned.Block.Rows[16].IsDeleted);
        Assert.DoesNotContain(link => link.RecordNumber == 16, sink.Links);
    }

    [TestMethod]
    public void WholeResult_IncludeFreed_KeepsOnlyTheFreedBaseNameAndTheLiveFilesNames()
    {
        var records = HardLinkVolume.Records();
        records[28] = HardLinkVolume.Extension(16, 1, ("freed-alias", 5));
        records[29] = HardLinkVolume.Extension(80, 1, ("past-last-base", 5));
        using var volume = NativeTestHooks.OpenMemoryVolume(SyntheticNtfsImage.Build(HardLinkVolume.Build(records)));

        using var result = new MftResult(MFTLibNative.Hooks._parseMftRecordsWithProgress(
            volume.Handle, true, 16, IntPtr.Zero, default));

        var entries = result.ReadBatches(16).SelectMany(batch => batch).ToArray();
        Assert.AreSequenceEqual(["freed.txt"], entries.Where(row => !row.InUse).Select(row => row.FileName).ToArray());
        Assert.AreSequenceEqual(HardLinkVolume.Names(records),
            HardLinkVolume.Sorted(entries.Where(row => row.InUse).Select(row =>
                new FileName(row.RecordNumber, row.SequenceNumber, row.ParentRecordNumber, row.FileName))));
    }

    // 1,024 links, the most NTFS allows: the base holds one and 205 extension records the others.
    [TestMethod]
    public void Volume_EveryName_DeliversAFileWithTheMostLinksNtfsAllows()
    {
        var records = new Dictionary<int, DumpRecord>
        {
            [5] = new DumpRecord(".", 5) { IsDirectory = true },
            [8] = new DumpRecord("link0000", 5) { AttributeList = true }
        };
        foreach (var (names, index) in Enumerable.Range(1, 1023).Select(link => ($"link{link:D4}", 5UL)).Chunk(5)
                     .Select((names, index) => (names, index)))
        {
            records[9 + index] = HardLinkVolume.Extension(8, 1, names);
        }

        var sink = new RecordingLinkSink();

        using var scanned = ScanVolume(HardLinkVolume.Build(records, 256), 32,
            sink);

        Assert.HasCount(1023, sink.Links);
        Assert.AreSequenceEqual(HardLinkVolume.Names(records),
            HardLinkVolume.Sorted(Rows(scanned.Block).Concat(sink.Links)));
    }

    // More extension names than one call to the sink carries.
    [TestMethod]
    public void Volume_EveryName_DeliversExtensionNamesInSeveralBatches()
    {
        var records = ManyExtensionNames();
        var sink = new RecordingLinkSink();

        using var scanned = ScanVolume(HardLinkVolume.Build(records, 8192), 1024,
            sink);

        Assert.HasCount(ManyNameFiles * 5, sink.Links);
        Assert.AreSequenceEqual(HardLinkVolume.Names(records),
            HardLinkVolume.Sorted(Rows(scanned.Block).Concat(sink.Links)));
    }

    // The second name claims more characters than its attribute holds, so the record is not decoded at all.
    [TestMethod]
    public void Volume_MalformedFurtherName_OmitsTheWholeRecord()
    {
        var records = HardLinkVolume.Records();
        var image = HardLinkVolume.Build(records);
        var record = image.AsSpan(9 * 1024, 1024);
        var needle = Encoding.Unicode.GetBytes("b.txt");
        record[record.IndexOf(needle) - 2] = 200;
        var sink = new RecordingLinkSink();

        using var scanned = ScanVolume(image, 64, sink);

        Assert.IsFalse(scanned.Block.Rows[9].IsInUse);
        Assert.DoesNotContain(link => link.RecordNumber == 9, sink.Links);
        Assert.AreEqual(1L, scanned.Result.SkippedRecordCount);
    }
}
