using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SampleProgram.Watch;

namespace MFTLib.Tests;

// --prune-name on the SampleProgram.Watch scan verb: a real directory walk of a small temporary tree.
[TestClass]
public sealed class WatchHostPruneTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(new string[0], "Index holds 6 name rows, 3 files; 0 records skipped")]
    [DataRow(new[] { "--prune-name", "node_modules" }, "Index holds 5 name rows, 2 files; 0 records skipped")]
    [DataRow(new[] { "--prune-name", "node_modules", "--prune-name", "bin" }, "Index holds 4 name rows, 1 files; 0 records skipped")]
    public async Task Scan_PruneName_RecordsThePrunedDirectoryButNotItsChildren(string[] pruneOptions, string expected)
    {
        using var directory = new TempDirectory("watchHostPrune");
        foreach (var name in new[] { "node_modules", "bin" })
        {
            var child = Directory.CreateDirectory(Path.Combine(directory.Path, name)).FullName;
            await File.WriteAllTextAsync(Path.Combine(child, "inside.txt"), "x", TestContext.CancellationToken);
        }

        await File.WriteAllTextAsync(Path.Combine(directory.Path, "kept.txt"), "x", TestContext.CancellationToken);
        string[] arguments = ["scan", directory.Path, "--producer", "walk", .. pruneOptions];
        Assert.IsTrue(WatchArguments.TryParse(arguments, out var parsed, out var error), error);
        var lines = new List<string>();
        var host = new SampleHost(new LineCollectingWriter(lines), TextReader.Null, new FakeTimeProvider());
        var session = BrokerTestHarness.CreateSession(_ => throw new AssertFailedException("A walk needs no broker."));

        var result = await host.RunThroughBrokerAsync(parsed!, session, TestContext.CancellationToken);

        Assert.AreEqual(0, result, string.Join(Environment.NewLine, lines));
        Assert.Contains(expected, lines, string.Join(Environment.NewLine, lines));
    }
}
