using Benchmark;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BenchmarkRunnerTests
{
    [TestMethod]
    [DataRow(2, "2.000", "256500 records/s")]
    [DataRow(0, "0.000", "elapsed time below clock resolution")]
    public async Task Run_IndexCatchUp_ReportsTheAppliedBacklogAndColdScan(
        int milliseconds, string median, string rate)
    {
        await using var output = new StringWriter();
        var clock = new FakeTimeProvider { AutoAdvanceAmount = TimeSpan.FromMilliseconds(milliseconds) };
        var runner = new BenchmarkRunner(output, clock);
        var priorDirectories = Directory.GetDirectories(Path.GetTempPath(), "mftlib-index-catch-up-*");

        Assert.AreEqual(0, await runner.RunAsync(["index-catch-up", "--synthetic", "513", "--iterations", "1"]),
            output.ToString());

        var report = Normalize(output.ToString());
        Assert.Contains("513 journal records, 2 batches, 2 hard-link records", report);
        Assert.Contains($"Catch-up median: {median} ms", report);
        Assert.Contains(rate, report);
        Assert.Contains($"Cold index scan median: {median} ms", report);
        Assert.IsEmpty(Directory.GetDirectories(Path.GetTempPath(), "mftlib-index-catch-up-*").Except(priorDirectories));
    }

    [TestMethod]
    [DataRow]
    [DataRow("--synthetic", "0")]
    [DataRow("--synthetic", "1000001")]
    [DataRow("--synthetic", "nonnumeric")]
    [DataRow("--synthetic", "513", "--iterations", "0")]
    [DataRow("--synthetic", "513", "--iterations", "101")]
    public async Task Run_IndexCatchUp_InvalidArguments_ReportUsage(params string[] arguments)
    {
        Assert.AreEqual(1, await _runner.RunAsync(["index-catch-up", .. arguments]));
        Assert.Contains("Usage: Benchmark.exe index-catch-up --synthetic N", _output.ToString());
    }
}
