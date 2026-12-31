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
}
