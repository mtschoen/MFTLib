using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BenchmarkRunnerTests
{
    [TestMethod]
    public async Task Run_IndexFlush_ReportsPersistedPhasesAndRemovesTheSample()
    {
        using var directory = new TempDirectory("benchmark-index-flush");
        Assert.AreEqual(0, await _runner.RunAsync(["index-flush", "--synthetic", "10", "--directory", directory.Path]), _output.ToString());

        var output = _output.ToString();
        Assert.Contains("Live rows: 5", output);
        Assert.Contains("File bytes:", output);
        foreach (var phase in new[] { "Fill", "Postings and stamp", "View flush", "File commit", "Header mark", "Persistence total" })
        {
            Assert.MatchesRegex($@"{phase}: [0-9.]+ ms wall; [0-9.]+ ms CPU", output);
        }

        Assert.IsEmpty(Directory.EnumerateFileSystemEntries(directory.Path).ToArray());
    }

    [TestMethod]
    public async Task Run_IndexFlush_RequiresAnExplicitMeasurementDirectory()
    {
        Assert.AreEqual(1, await _runner.RunAsync(["index-flush", "--synthetic", "10"]));
        Assert.Contains("Usage: Benchmark.exe index-flush --synthetic N --directory", _output.ToString());
    }
}
