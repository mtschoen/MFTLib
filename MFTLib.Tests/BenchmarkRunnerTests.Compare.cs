using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The compare verb: the growth bound, missing scenarios and files, and invalid memory measurements.
public partial class BenchmarkRunnerTests
{
    [TestMethod]
    public async Task Compare_IndexReportAgainstItself_Passes_AndGrowthBeyondTheBoundFails()
    {
        var baselinePath = Path.Combine(_directory, "baseline.txt");
        Assert.AreEqual(0, await _runner.RunAsync(["index", "--synthetic", "2", "--out", baselinePath]));

        foreach (var scenario in new[] { "exact-search", "substring-search" })
        {
            Assert.AreEqual(0, await _runner.RunAsync(["compare", baselinePath, baselinePath, scenario]));
        }

        var saved = await File.ReadAllTextAsync(baselinePath, TestContext.CancellationToken);
        var changed = new Regex(@"(?m)^(  Peak private bytes: )([0-9]+)(\r?)$")
            .Replace(saved, match =>
            {
                var bytes = long.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                var grown = checked((long)decimal.Floor(bytes * 1.25m) + 1);
                return match.Groups[1].Value + grown.ToString(CultureInfo.InvariantCulture) + match.Groups[3].Value;
            }, 1);
        var memoryGrowthPath = Path.Combine(_directory, "memory-growth.txt");
        await File.WriteAllTextAsync(memoryGrowthPath, changed, TestContext.CancellationToken);
        Assert.AreEqual(1, await _runner.RunAsync(["compare", baselinePath, memoryGrowthPath, "exact-search"]));
        Assert.AreEqual(0, await _runner.RunAsync(["compare", baselinePath, memoryGrowthPath, "substring-search"]));
        Assert.Contains("Peak private bytes", _output.ToString());
        Assert.Contains("FAILED", _output.ToString());

        var literalBaseline = Path.Combine(_directory, "literal-baseline.txt");
        var grownPath = Path.Combine(_directory, "grown.txt");
        await File.WriteAllTextAsync(literalBaseline,
            ScenarioReport("4.000") + ScenarioReport("4.000", scenario: "substring-search"),
            TestContext.CancellationToken);
        await File.WriteAllTextAsync(grownPath,
            ScenarioReport("5.001") + ScenarioReport("5.001", scenario: "substring-search"),
            TestContext.CancellationToken);

        foreach (var scenario in new[] { "exact-search", "substring-search" })
        {
            Assert.AreEqual(1, await _runner.RunAsync(["compare", literalBaseline, grownPath, scenario]));
        }

        Assert.Contains("FAILED", _output.ToString());
    }

    [TestMethod]
    [DataRow("4.000", "5.000", 100L, 125L, 0)]
    [DataRow("0.020", "0.025", 100L, 100L, 0)]
    [DataRow("0.002", "0.003", 100L, 100L, 0)]
    [DataRow("0.002", "0.004", 100L, 100L, 1)]
    [DataRow("32.600", "45.000", 100L, 100L, 1)]
    [DataRow("0.002", "0.003", 100L, 126L, 1)]
    [DataRow("4.000", "5.001", 100L, 100L, 1)]
    [DataRow("0.020", "0.026", 100L, 100L, 1)]
    [DataRow("4.000", "4.000", 100L, 126L, 1)]
    [DataRow("4.000", "1.000", 100L, 126L, 1)]
    [DataRow("4.000", "5.001", 100L, 50L, 1)]
    public async Task Compare_GrowthAgainstTheBound(
        string before, string after, long beforePrivate, long afterPrivate, int expectedExitCode)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            Assert.AreEqual(expectedExitCode, await Compare(
                ScenarioReport(before, beforePrivate),
                ScenarioReport(after, afterPrivate)));
            Assert.Contains("absolute allowance 0.001 ms", _output.ToString());
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [TestMethod]
    public async Task Compare_SpeedupAndZeroBaseline()
    {
        Assert.AreEqual(0, await Compare(ScenarioReport("4.000"), ScenarioReport("1.000")));
        Assert.AreEqual(0, await Compare(ScenarioReport("0.000"), ScenarioReport("0.000")));
        Assert.AreEqual(0, await Compare(ScenarioReport("0.000"), ScenarioReport("0.001")));
        Assert.AreEqual(1, await Compare(ScenarioReport("0.000"), ScenarioReport("0.002")));
        Assert.AreEqual(1, await Compare(
            ScenarioReport("0.0000000000000000000000000001"),
            ScenarioReport("79228162514264337593543950335")));
        Assert.Contains("invalid measurement range", _output.ToString());
    }

    [TestMethod]
    public async Task Compare_ReadsTheNamedScenarioBlock()
    {
        var report = (ScenarioReport("1.000") + ScenarioReport("9.000", scenario: "substring-search"))
            .Replace("\n", "\r\n", StringComparison.Ordinal);
        Assert.AreEqual(0, await Compare(report, report.Replace("1.000", "1.100", StringComparison.Ordinal)));
        var measurements = _runner.ReadScenarioMeasurements(
            Path.Combine(_directory, "before.txt"), "exact-search", "Baseline before");
        Assert.AreEqual(200L, measurements?.PeakWorkingSetBytes);
        Assert.AreEqual(1, await Compare(report, report.Replace("9.000", "99.000", StringComparison.Ordinal), "substring-search"));

        var firstBlockMissingPrivate =
            "--- exact-search ---\r\n  Median: 1.000 ms\r\n  Peak working set: 200\r\n  Memory measurement: windows-os-peak\r\n" +
            ScenarioReport("9.000", scenario: "substring-search").Replace("\n", "\r\n", StringComparison.Ordinal);
        Assert.AreEqual(1, await Compare(firstBlockMissingPrivate, report));
        Assert.Contains("no peak private bytes", _output.ToString());
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("--- exact-search ---\n  Matches: 1")]
    [DataRow("--- other ---\n  Median: 1.000 ms")]
    [DataRow("--- exact-search ---\n  Median: 1.000 ms; Extra: 1")]
    [DataRow("--- exact-search ---\n  Median: 1.000")]
    [DataRow("--- exact-search ---\n  Median: abc ms")]
    [DataRow("--- exact-search ---\n  Median: -1.000 ms")]
    [DataRow("--- exact-search ---\n  Median: NaN ms")]
    [DataRow("--- exact-search ---\n  Median: Infinity ms")]
    [DataRow("--- exact-search ---\n  Median: -Infinity ms")]
    [DataRow("--- exact-search ---\n  Median: 1,000 ms")]
    [DataRow("--- exact-search ---\n  Median: 1.000 s")]
    public async Task Compare_MissingScenarioOrMedian_ReturnsOne(string afterReport)
    {
        Assert.AreEqual(1, await Compare(ScenarioReport("1.000"), afterReport));
        Assert.Contains("no median for scenario 'exact-search'", _output.ToString());
    }

    [TestMethod]
    [DataRow("", "  Peak working set: 200\n", "  Memory measurement: windows-os-peak\n", "no peak private bytes")]
    [DataRow("  Peak private bytes: -1\n", "  Peak working set: 200\n", "  Memory measurement: windows-os-peak\n", "invalid peak private bytes")]
    [DataRow("  Peak private bytes: 0\n", "  Peak working set: 200\n", "  Memory measurement: windows-os-peak\n", "invalid peak private bytes")]
    [DataRow("  Peak private bytes: nope\n", "  Peak working set: 200\n", "  Memory measurement: windows-os-peak\n", "invalid peak private bytes")]
    [DataRow("  Peak private bytes: 9223372036854775808\n", "  Peak working set: 200\n", "  Memory measurement: windows-os-peak\n", "invalid peak private bytes")]
    [DataRow("  Peak private bytes: 100\n  Peak private bytes: 100\n", "  Peak working set: 200\n", "  Memory measurement: windows-os-peak\n", "invalid peak private bytes")]
    [DataRow("  Peak private bytes: 100\n", "", "  Memory measurement: windows-os-peak\n", "invalid peak working set")]
    [DataRow("  Peak private bytes: 100\n", "  Peak working set: 0\n", "  Memory measurement: windows-os-peak\n", "invalid peak working set")]
    [DataRow("  Peak private bytes: 100\n", "  Peak working set: 200\n", "", "no memory measurement method")]
    [DataRow("  Peak private bytes: 100\n", "  Peak working set: 200\n", "  Memory measurement: \n", "no memory measurement method")]
    [DataRow("  Peak private bytes: 100\n", "  Peak working set: 200\n", "  Memory measurement: linux-sampled-vmdata-10ms\n", "memory measurement methods differ")]
    public async Task Compare_InvalidMemory_ReturnsOne(
        string privateLine, string workingSetLine, string methodLine, string message)
    {
        var invalid = "--- exact-search ---\n  Median: 1.000 ms\n" + privateLine + workingSetLine + methodLine;
        Assert.AreEqual(1, await Compare(invalid, ScenarioReport("1.000")));
        if (message != "memory measurement methods differ")
        {
            Assert.Contains("Baseline before", _output.ToString());
        }
        Assert.Contains(message, _output.ToString());
        _output.GetStringBuilder().Clear();
        Assert.AreEqual(1, await Compare(ScenarioReport("1.000"), invalid));
        if (message != "memory measurement methods differ")
        {
            Assert.Contains("Benchmark after", _output.ToString());
        }
        Assert.Contains(message, _output.ToString());
    }

    [TestMethod]
    public async Task Compare_MissingFiles_ReturnsOne()
    {
        var before = Path.Combine(_directory, "before.txt");
        var after = Path.Combine(_directory, "after.txt");
        Assert.AreEqual(1, await _runner.RunAsync(["compare", before, after, "exact-search"]));
        Assert.Contains($"Baseline before file not found: {before}", _output.ToString());
        await File.WriteAllTextAsync(before, ScenarioReport("1.000"), TestContext.CancellationToken);
        Assert.AreEqual(1, await _runner.RunAsync(["compare", before, after, "exact-search"]));
        Assert.Contains($"Benchmark after file not found: {after}", _output.ToString());
    }

    [TestMethod]
    public async Task Compare_MissingArguments_ReportsUsage()
    {
        Assert.AreEqual(1, await _runner.RunAsync(["compare", "before.txt", "after.txt"]));
        Assert.Contains("Usage: Benchmark.exe compare", _output.ToString());
    }

    static string ScenarioReport(string median, long privateBytes = 100, long workingSet = 200,
        string scenario = "exact-search", string method = "windows-os-peak") =>
        string.Create(CultureInfo.InvariantCulture,
            $"--- {scenario} ---\n  Median: {median} ms; Matches: 1\n  Peak private bytes: {privateBytes}\n  Peak working set: {workingSet}\n  Memory measurement: {method}\n");

    async Task<int> Compare(string beforeReport, string afterReport, string scenario = "exact-search")
    {
        var before = Path.Combine(_directory, "before.txt");
        var after = Path.Combine(_directory, "after.txt");
        await File.WriteAllTextAsync(before, beforeReport, TestContext.CancellationToken);
        await File.WriteAllTextAsync(after, afterReport, TestContext.CancellationToken);
        return await _runner.RunAsync(["compare", before, after, scenario]);
    }
}
