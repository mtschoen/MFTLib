using Benchmark;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BenchmarkRunnerTests
{
    [TestMethod]
    [DataRow("--directories", "0")]
    [DataRow("--directories", "invalid")]
    [DataRow("--directories", "2147483647")]
    [DataRow("--files-per-directory", "-1")]
    [DataRow("--iterations", "0")]
    [DataRow("--iterations", "1", "--ITERATIONS", "2")]
    [DataRow("--unknown", "1")]
    [DataRow("--directories")]
    [DataRow("--out")]
    [DataRow("--out", " ")]
    [DataRow("--directories", "2", "--directories", "3")]
    public async Task Run_EnumerationWalk_InvalidArguments_ReportUsage(params string[] arguments)
    {
        Assert.AreEqual(1, await _runner.RunAsync(["enumeration-walk", .. arguments]));
        Assert.Contains("Usage: Benchmark.exe enumeration-walk", _output.ToString());
    }

    [TestMethod]
    public async Task Run_EnumerationWalk_DefaultsAndZeroClock_ReportUnavailableRatio()
    {
        await using var output = new StringWriter();
        var runner = new BenchmarkRunner(output, new FakeTimeProvider(), FixedMemoryAsync);
        Assert.AreEqual(0, await runner.RunAsync(["enumeration-walk", "--directories", "2"]));
        Assert.Contains("Files: 2", output.ToString());
        Assert.Contains("median of 5 runs", output.ToString());
        Assert.Contains("Speedup (sequential / parallel): unavailable", output.ToString());
    }

    [TestMethod]
    public async Task Run_EnumerationWalk_CaseInsensitiveIterations_IsAccepted()
    {
        Assert.AreEqual(0, await _runner.RunAsync(["enumeration-walk", "--directories", "1", "--ITERATIONS", "2"]));
        Assert.Contains("median of 2 runs", _output.ToString());
    }

    [TestMethod]
    public async Task Run_EnumerationWalk_WriteFailure_ReportsError()
    {
        Assert.AreEqual(1, await _runner.RunAsync(["enumeration-walk", "--directories", "1", "--out", _directory]));
        Assert.Contains("Error:", _output.ToString());
    }
}
