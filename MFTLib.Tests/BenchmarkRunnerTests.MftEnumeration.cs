using System.Globalization;
using System.Text.RegularExpressions;
using Benchmark;
using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BenchmarkRunnerTests
{
    internal static readonly string[] MftEnumerationBlocks =
    [
        "mft-enumeration-scan", "mft-enumeration-rows", "mft-enumeration-exact-name", "mft-enumeration-substring-name",
        .. MftEnumerationShapeBlocks
    ];

    [TestMethod]
    [DataRow("--synthetic", "15")]
    [DataRow("--synthetic", "invalid")]
    [DataRow("--synthetic", "10000001")]
    [DataRow("--dump", "")]
    [DataRow("--dump", " ")]
    [DataRow("--exact-many-records", "15")]
    [DataRow("--exact-many-records", "10000001")]
    [DataRow("--exact-many-records", "invalid")]
    [DataRow("--exact-many-records", "64", "--exact-many-records", "64")]
    [DataRow("--synthetic", "64", "--dump", "volume.mft")]
    [DataRow("--SYNTHETIC", "64", "--DUMP", "volume.mft")]
    [DataRow("--iterations", "0")]
    [DataRow("--iterations", "invalid")]
    [DataRow("--iterations", "2", "--iterations", "3")]
    [DataRow("--iterations", "2", "--ITERATIONS", "3")]
    [DataRow("--out", " ")]
    [DataRow("--out")]
    [DataRow("--unknown", "1")]
    public async Task Run_MftEnumeration_InvalidArguments_ReportUsage(params string[] arguments)
    {
        Assert.AreEqual(1, await _runner.RunAsync(["mft-enumeration", .. arguments]));
        Assert.Contains("Usage: Benchmark.exe mft-enumeration", _output.ToString());
    }

    [TestMethod]
    public async Task Run_MftEnumeration_CaseInsensitiveIterations_IsAccepted()
    {
        Assert.AreEqual(1, await _runner.RunAsync(["mft-enumeration", "--dump", Path.Combine(_directory, "absent.mft"), "--ITERATIONS", "2"]));
        Assert.Contains("Error:", _output.ToString());
        Assert.DoesNotContain("Usage:", _output.ToString());
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public async Task Run_MftEnumeration_MemoryFailure_ReportsErrorKeepsReportAndDeletesTheGeneratedDump()
    {
        var reportPath = Path.Combine(_directory, "report.txt");
        await File.WriteAllTextAsync(reportPath, "keep me", TestContext.CancellationToken);
        string? input = null;
        var runner = new BenchmarkRunner(_output, new FakeTimeProvider(), request =>
        {
            input = request.InputPath;
            throw new InvalidOperationException("injected memory failure");
        });

        Assert.AreEqual(1, await runner.RunAsync(["mft-enumeration", "--synthetic", "64", "--iterations", "1",
            "--out", reportPath]));

        Assert.Contains("Error: injected memory failure", _output.ToString());
        Assert.AreEqual("keep me", await File.ReadAllTextAsync(reportPath, TestContext.CancellationToken));
        Assert.IsNotNull(input);
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(input)), "The generated dump is deleted on failure.");
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public async Task Run_MftEnumeration_MissingOrInvalidDump_ReportsError()
    {
        Assert.AreEqual(1, await _runner.RunAsync(["mft-enumeration", "--dump", Path.Combine(_directory, "absent.mft")]));
        Assert.Contains("Error:", _output.ToString());

        var invalid = MftDumpFixture.Standard();
        invalid[(7 * 1024) + 510] ^= 0xFF;
        var dump = MftDumpFixture.WriteFile(_directory, invalid);
        Assert.AreEqual(1, await _runner.RunAsync(["mft-enumeration", "--dump", dump]));
        Assert.Contains("Error: Root T: Failed (The dump contains an invalid MFT record fixup.).", _output.ToString());
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    [OSCondition(OperatingSystems.Windows | OperatingSystems.Linux)]
    [TestCategory("OsSpecific")]
    public async Task MeasureMemory_MftEnumeration_RunsEachScenarioThroughTheWorkerEntryAndRejectsInvalidRequests()
    {
        // The worker's request, entry point and result parsing, in this process. MemoryProcess_UsesANewProcessForEveryScenario
        // proves the process boundary itself, so the scenarios here need no process each.
        var dump = MftDumpFixture.WriteFile(_directory, MftDumpFixture.Standard());
        foreach (var scenario in MftEnumerationBlocks.Where(block =>
                     !block.Contains("small-index", StringComparison.Ordinal) || block.EndsWith("-1000", StringComparison.Ordinal)))
        {
            await using var workerOut = new StringWriter();
            await using var workerError = new StringWriter();
            var exitCode = await BenchmarkRunner.RunMemoryWorkerAsync(new StringReader(
                System.Text.Json.JsonSerializer.Serialize(new ScenarioMemoryRequest(scenario, dump, 1))), workerOut, workerError);
            var result = ScenarioMemoryProcess.ParseWorkerResult(scenario, Environment.ProcessId, exitCode,
                workerOut.ToString(), workerError.ToString());
            Assert.IsGreaterThan(0, result.PeakPrivateBytes);
        }

        foreach (var payload in new[]
        {
            "{\"Scenario\":\"mft-enumeration-scan\",\"InputPath\":\"absent.mft\",\"Iterations\":1}",
            $"{{\"Scenario\":\"mft-enumeration-rows\",\"InputPath\":{System.Text.Json.JsonSerializer.Serialize(dump)},\"Iterations\":1,\"Rows\":1}}"
        })
        {
            await using var workerOut = new StringWriter();
            await using var workerError = new StringWriter();
            Assert.AreEqual(1, await BenchmarkRunner.RunMemoryWorkerAsync(new StringReader(payload), workerOut, workerError));
            Assert.StartsWith("Error: Invalid MFT enumeration memory request.", workerError.ToString());
        }
    }

    internal static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
}

[TestClass]
public sealed class BenchmarkRunnerMftEnumerationSyntheticTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [TestCategory("DumpFile")]
    public async Task Run_MftEnumeration_Synthetic_ReportsEveryBlockAndDeletesTheGeneratedDump()
    {
        // The stepping clock makes every sample equal, so more timed runs add work and no evidence; each run also
        // repeats the whole own-input catalog.
        const int iterations = 1;
        var memoryInputs = new List<string>();
        using var directory = new TempDirectory("benchmark-host");
        await using var output = new StringWriter();
        var runner = new BenchmarkRunner(output, new FakeTimeProvider { AutoAdvanceAmount = TimeSpan.FromMilliseconds(2) }, request =>
        {
            Assert.IsTrue(File.Exists(request.InputPath), "Each memory worker reads the generated dump.");
            memoryInputs.Add(request.InputPath);
            return BenchmarkRunnerTests.FixedMemoryAsync(request);
        });
        var reportPath = Path.Combine(directory.Path, "mft report.txt");

        Assert.AreEqual(0, await runner.RunAsync(["MFT-ENUMERATION", "--synthetic", "4096",
            "--exact-many-records", "4096", "--iterations", iterations.ToString(CultureInfo.InvariantCulture), "--out", reportPath]), output.ToString());

        var report = await File.ReadAllTextAsync(reportPath, TestContext.CancellationToken);
        Assert.StartsWith(report, output.ToString());
        Assert.Contains($"Commit: {BenchmarkRunner.GetBuildCommit()}", report);
        Assert.Contains("synthetic dump from the native bulk generator 'synthetic.mft': 4096 records of 1024 bytes", report);
        Assert.Contains($"the median of {iterations}", report);
        // Each timed interval reads the stepping clock twice, so every median is one step.
        Assert.MatchesRegex(@"--- mft-enumeration-scan ---\n  Median: 2\.000 ms; Records: 4096; Slots: [1-9][0-9]*; Live rows: [1-9][0-9]*\n", BenchmarkRunnerTests.Normalize(report));
        Assert.AreEqual(BenchmarkRunnerTests.MftEnumerationBlocks.Length, Regex.Count(report, @"(?m)^  Median: 2\.000 ms; Records: [1-9][0-9]*;"));
        Assert.Contains("Records per second: 2048000", report);
        Assert.MatchesRegex(@"--- mft-enumeration-exact-name ---\r?\n  Median: 2\.000 ms; Records: [0-9]+; Matches: [1-9]", report);
        Assert.MatchesRegex(@"--- mft-enumeration-substring-name ---\r?\n  Median: 2\.000 ms; Records: [0-9]+; Matches: [1-9]", report);
        Assert.AreEqual(BenchmarkRunnerTests.MftEnumerationBlocks.Length, Regex.Count(report, @"(?m)^  Peak private bytes: 200\r?$"));
        Assert.AreEqual(BenchmarkRunnerTests.MftEnumerationBlocks.Length, Regex.Count(report, @"(?m)^  Memory measurement: windows-os-peak\r?$"));

        Assert.HasCount(BenchmarkRunnerTests.MftEnumerationBlocks.Length, memoryInputs);
        // The command input serves its ten blocks; exact-many and each of six small-index sizes read a dump of their own.
        Assert.AreEqual(8, memoryInputs.Distinct().Count());
        foreach (var input in memoryInputs.Distinct())
        {
            Assert.IsFalse(File.Exists(input), "Each generated dump is deleted.");
        }

        foreach (var scenario in BenchmarkRunnerTests.MftEnumerationBlocks)
        {
            Assert.AreEqual(0, await runner.RunAsync(["compare", reportPath, reportPath, scenario]), output.ToString());
        }
    }
}
