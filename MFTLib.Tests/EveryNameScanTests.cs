using System.Security.Cryptography;
using System.Text;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     A scan that emits every name: each file's row keeps the name a one-name scan gives it, and every other non-DOS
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
            new MftScanOptions { LinkRowSink = sink });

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

        using var scanned = ScanDump(HardLinkVolume.Build(records), new MftScanOptions { LinkRowSink = sink });

        Assert.AreSequenceEqual(HardLinkVolume.Names(records),
            HardLinkVolume.Sorted(Rows(scanned.Block).Concat(sink.Links)));
    }

    [TestMethod]
    public void Volume_EveryName_KeepsTheRowsOfAOneNameScan()
    {
        var image = HardLinkVolume.Build(HardLinkVolume.Records());
        var sink = new RecordingLinkSink();

        using var oneName = ScanVolume(image, 4, new MftScanOptions());
        using var everyName = ScanVolume(image, 4, new MftScanOptions { LinkRowSink = sink });

        Assert.AreSequenceEqual(Describe(oneName.Block), Describe(everyName.Block));
        Assert.AreEqual(oneName.Result, everyName.Result);
        Assert.IsNotEmpty(sink.Links);
    }

    // The bytes a one-name parse of the mixed volume produced before the parser could emit every name.
    [TestMethod]
    [TestCategory("DumpFile")]
    public void Dump_OneName_EntriesAndStringsAreUnchanged()
    {
        var path = MftDumpFixture.WriteFile(_directory.Path, HardLinkVolume.Build(HardLinkVolume.Records()));
        using var input = MftDumpInput.Open(path);
        // Entry string offsets are slice-local, so the byte baseline needs fixed slice boundaries.
        using var stream = input.OpenSliceStream(null, new ParseThreadAllowance(1), TestContext.CancellationToken);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var linkSlices = 0;

        foreach (var slice in stream.Slices())
        {
            hash.AppendData(slice.Entries, 0, slice.EntryCount * (int)MFTLibNative.NativeCompactEntrySize);
            hash.AppendData(Encoding.Unicode.GetBytes(slice.Strings, 0, slice.StringUnits));
            linkSlices += slice.LinkCount > 0 || slice.ExtensionDataSizes is not null ? 1 : 0;
            slice.Return();
        }

        stream.Finish();
        Assert.AreEqual(0, linkSlices);
        Assert.AreEqual("9e4fbac30be3856b9223e522b49ef9bf44f9e84610b8f287662374d6f9e884ce", Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    [TestMethod]
    public void Volume_EveryName_HandsOverLinksAfterTheirRowsHaveTheirSizes()
    {
        var sink = new RecordingLinkSink();

        using var scanned = ScanVolume(HardLinkVolume.Build(HardLinkVolume.Records()), 4,
            new MftScanOptions { LinkRowSink = sink });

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
            new MftScanOptions { IncludeFreed = true, LinkRowSink = sink });

        Assert.IsTrue(scanned.Block.Rows[16].IsDeleted);
        Assert.DoesNotContain(link => link.RecordNumber == 16, sink.Links);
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
            new MftScanOptions { LinkRowSink = sink });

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
            new MftScanOptions { LinkRowSink = sink });

        Assert.HasCount(ManyNameFiles * 5, sink.Links);
        Assert.AreSequenceEqual(HardLinkVolume.Names(records),
            HardLinkVolume.Sorted(Rows(scanned.Block).Concat(sink.Links)));
    }

    // The second name claims more characters than its attribute holds, so the record is not decoded at all.
    [TestMethod]
    [DataRow(false, DisplayName = "one name")]
    [DataRow(true, DisplayName = "every name")]
    public void Volume_MalformedFurtherName_OmitsTheWholeRecord(bool everyName)
    {
        var records = HardLinkVolume.Records();
        var image = HardLinkVolume.Build(records);
        var record = image.AsSpan(9 * 1024, 1024);
        var needle = Encoding.Unicode.GetBytes("b.txt");
        record[record.IndexOf(needle) - 2] = 200;
        var sink = new RecordingLinkSink();

        using var scanned = ScanVolume(image, 64, new MftScanOptions { LinkRowSink = everyName ? sink : null });

        Assert.IsFalse(scanned.Block.Rows[9].IsInUse);
        Assert.DoesNotContain(link => link.RecordNumber == 9, sink.Links);
        Assert.AreEqual(1L, scanned.Result.SkippedRecordCount);
    }
}
