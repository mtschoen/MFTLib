using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>The samples over a file with two names: one place in the largest list, one size in a total, both names listed.</summary>
[TestClass]
public class LinkedSampleTests
{
    public TestContext TestContext { get; set; } = null!;

    static Task<LinkedIndex> OpenAsync()
    {
        var linked = new LinkedIndex().File(8, "big.bin", size: 900).File(9, "small.bin", size: 100);
        linked.Link(8, "big-link.bin");
        linked.Link(8, "big-again.bin");
        return linked.OpenAsync();
    }

    [TestMethod]
    public async Task Largest_ListsALinkedFileOnce()
    {
        await using var linked = await OpenAsync();

        var results = SampleProgram.Direct.LargestFiles.Find(linked.Index, 5, under: null, TestContext.CancellationToken);

        Assert.AreSequenceEqual(["big.bin", "small.bin"], [.. results.Select(entry => entry.Name)]);
    }

    [TestMethod]
    public async Task Largest_RanksAnInvalidatedSizeAndLabelsItAsAnEstimate()
    {
        await using var linked = await new LinkedIndex().File(8, "big.bin", size: 900)
            .File(9, "small.bin", size: 100).OpenAsync();
        linked.Writer.UpdateRowMetadata(8, (uint)FileAttributes.Archive, RowFreshness.ContentInvalidated);

        var largest = SampleProgram.Direct.LargestFiles.Find(linked.Index, 1, under: null, TestContext.CancellationToken).Single();

        Assert.AreEqual($"{linked.Entry(8).Path}  900 (estimate)",
            SampleProgram.Direct.SampleHost.DescribeRow(largest, includeFreed: false));
    }

    [TestMethod]
    public async Task WatchTotals_CountALinkedFilesBytesOnce()
    {
        await using var linked = await OpenAsync();

        var totals = SampleProgram.Watch.SampleHost.TotalFiles(new FileIndexSet([linked.Index]), TestContext.CancellationToken);

        Assert.AreEqual((2L, 1000L), totals);
    }

    [TestMethod]
    public async Task ARowLine_SaysWhenTheFileIsHardLinked()
    {
        await using var linked = await OpenAsync();
        var first = linked.Entry(8);

        Assert.AreEqual($"{first.Path}  900  hard-linked",
            SampleProgram.Direct.SampleHost.DescribeRow(first, includeFreed: false));
        Assert.AreEqual($"{linked.Entry(9).Path}  100  deleted=False",
            SampleProgram.Direct.SampleHost.DescribeRow(linked.Entry(9), includeFreed: true));
    }

    [TestMethod]
    public async Task DirectScan_CountsLinkedFilesOnceAndReportsAllFileNames()
    {
        var linked = new LinkedIndex();
        var unknownHidden = new RowColumns(LinkedIndex.FolderA, RowFlags.InUse | RowFlags.SizeUnknown,
            (uint)(FileAttributes.Archive | FileAttributes.Hidden), 0, 0, 1);
        Assert.AreEqual(WriteRefusal.None, linked.Writer.TryWriteRow(8, "linked.bin", in unknownHidden));
        Assert.AreEqual(WriteRefusal.None, linked.Writer.TryAddLinkRow(8, "linked-two.bin",
            unknownHidden with { ParentRow = LinkedIndex.FolderB }, out _));
        Assert.AreEqual(WriteRefusal.None, linked.Writer.TryAddLinkRow(8, "linked-three.bin",
            unknownHidden with { ParentRow = LinkedIndex.FolderB }, out _));
        linked.File(9, "plain.bin", size: 100);
        await using var opened = await linked.OpenAsync();

        Assert.IsTrue(SampleProgram.Direct.DirectArguments.TryParse(["scan", "T"], out var parsed, out var error), error);
        await using var output = new StringWriter();
        var host = new SampleProgram.Direct.SampleHost(output, TextReader.Null, AppContext.BaseDirectory,
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider());
        host.WriteVerb(opened.Index, parsed!, TestContext.CancellationToken);

        var text = output.ToString();
        Assert.Contains("Index holds 7 name rows, 2 files; 0 records skipped", text);
        Assert.Contains("T: 2 live files (4 file names), 3 live directories, 0 retained deleted rows", text);
        Assert.Contains("T: 1 files with unknown size, 0 with unknown last-write time, 1 hidden,", text);
    }

    [TestMethod]
    public async Task DirectDuplicateNames_CountsOneLinkedFileAcrossTwoFoldersOnce()
    {
        var linked = new LinkedIndex().File(8, "shared.bin", folder: LinkedIndex.FolderA, size: 900);
        linked.Link(8, "shared.bin", folder: LinkedIndex.FolderB);
        await using var opened = await linked.OpenAsync();

        Assert.IsTrue(SampleProgram.Direct.DirectArguments.TryParse(["duplicate-names", "T"], out var parsed, out var error), error);
        await using var output = new StringWriter();
        var host = new SampleProgram.Direct.SampleHost(output, TextReader.Null, AppContext.BaseDirectory,
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider());
        host.WriteVerb(opened.Index, parsed!, TestContext.CancellationToken);

        Assert.Contains("shared.bin: 2 entries (1 files), first ", output.ToString());
    }

    [TestMethod]
    public void SampleUsage_DescribesNameRowsAndDistinctFileCounts()
    {
        Assert.Contains("one row per hard link", SampleProgram.Direct.DirectArguments.Usage);
        Assert.Contains("count each linked file once", SampleProgram.Direct.DirectArguments.Usage);
        Assert.Contains("one row per hard link", SampleProgram.Watch.WatchArguments.Usage);
        Assert.Contains("count each linked file once", SampleProgram.Watch.WatchArguments.Usage);
    }
}
