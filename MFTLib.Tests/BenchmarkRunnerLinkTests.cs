using System.Globalization;
using System.Text.RegularExpressions;
using Benchmark;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
public sealed class BenchmarkRunnerLinkTests
{
    public TestContext TestContext { get; set; } = null!;

    static BenchmarkRunner CreateSteppingRunner(StringWriter output) =>
        new(output, new FakeTimeProvider { AutoAdvanceAmount = TimeSpan.FromMilliseconds(2) },
            BenchmarkRunnerTests.FixedMemoryAsync);

    [TestMethod]
    [TestCategory("DumpFile")]
    public async Task Run_NativeTimings_WithLinks_ParsesExtraNamesAndReportsTimePerRow()
    {
        await using var zeroOut = new StringWriter();
        var zeroRunner = CreateSteppingRunner(zeroOut);
        Assert.AreEqual(0, await zeroRunner.RunAsync(["native-timings", "--synthetic", "256", "--iterations", "1"]),
            zeroOut.ToString());

        await using var linkedOut = new StringWriter();
        var linkedRunner = CreateSteppingRunner(linkedOut);
        Assert.AreEqual(0, await linkedRunner.RunAsync([
            "native-timings", "--synthetic", "256", "--linked-file-share", "0.25", "--extra-names", "6",
            "--seed", "42", "--iterations", "1"
        ]), linkedOut.ToString());

        var zeroText = zeroOut.ToString();
        var zeroReturned = ParseReturnedRecords(zeroText);
        var linkedText = linkedOut.ToString();
        var linkedReturned = ParseReturnedRecords(linkedText);
        Assert.Contains("  Parse path: streaming (OpenSliceStream)", zeroText);
        Assert.Contains("  Parse path: streaming (OpenSliceStream)", linkedText);
        Assert.IsGreaterThan(256UL, linkedReturned, linkedText);
        Assert.IsGreaterThan(zeroReturned, linkedReturned, linkedText);
        Assert.Contains("  Time per row: ", linkedText);
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public async Task Run_NativeTimings_DefaultAndBaseOnlyLinked_ShareBaseCountsAndAccountForStreamedRows()
    {
        await using var zeroOut = new StringWriter();
        var zeroRunner = CreateSteppingRunner(zeroOut);
        Assert.AreEqual(0, await zeroRunner.RunAsync(["native-timings", "--synthetic", "256", "--iterations", "1"]),
            zeroOut.ToString());

        await using var linkedOut = new StringWriter();
        var linkedRunner = CreateSteppingRunner(linkedOut);
        Assert.AreEqual(0, await linkedRunner.RunAsync([
            "native-timings", "--synthetic", "256", "--linked-file-share", "0.25", "--extra-names", "2",
            "--iterations", "1"
        ]), linkedOut.ToString());

        var zeroText = zeroOut.ToString();
        var linkedText = linkedOut.ToString();
        Assert.Contains("  Parse path: streaming (OpenSliceStream)", zeroText);
        Assert.Contains("  Parse path: streaming (OpenSliceStream)", linkedText);

        var (zeroBase, zeroLinks) = ParseStreamedRows(zeroText);
        var (linkedBase, linkedLinks) = ParseStreamedRows(linkedText);
        Assert.AreEqual(zeroBase, linkedBase, $"Zero:\n{zeroText}\nLinked:\n{linkedText}");
        Assert.AreEqual(0UL, zeroLinks, zeroText);
        Assert.IsGreaterThan(0UL, linkedLinks, linkedText);
        Assert.AreEqual(zeroBase + zeroLinks, ParseReturnedRecords(zeroText), zeroText);
        Assert.AreEqual(linkedBase + linkedLinks, ParseReturnedRecords(linkedText), linkedText);
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public async Task Run_MftEnumeration_WithLinks_ReportsDefaultAndOneRowPerFileAndTimePerRow()
    {
        await using var output = new StringWriter();
        var runner = CreateSteppingRunner(output);

        Assert.AreEqual(0, await runner.RunAsync([
            "mft-enumeration", "--synthetic", "256", "--linked-file-share", "0.25", "--extra-names", "6",
            "--seed", "42", "--exact-many-records", "64", "--iterations", "1"
        ]), output.ToString());

        var report = BenchmarkRunnerTests.Normalize(output.ToString());
        var scanBlock = BenchmarkRunnerTests.BlockText(report, "mft-enumeration-scan");
        var defaultRowsBlock = BenchmarkRunnerTests.BlockText(report, "mft-enumeration-rows");
        var onePerFileBlock = BenchmarkRunnerTests.BlockText(report, "mft-enumeration-rows-one-per-file");
        var exactBlock = BenchmarkRunnerTests.BlockText(report, "mft-enumeration-exact-name");

        var liveRows = ParseFieldUInt64(scanBlock, @"Live rows: ([0-9]+)");
        var liveFiles = ParseFieldUInt64(scanBlock, @"Live files: ([0-9]+)");
        var defaultRows = ParseFieldUInt64(defaultRowsBlock, @"Rows: ([0-9]+)");
        var deduplicatedRows = ParseFieldUInt64(onePerFileBlock, @"Rows: ([0-9]+)");

        Assert.AreEqual(liveRows, defaultRows, report);
        Assert.IsGreaterThan(liveFiles, liveRows, report);
        Assert.IsLessThan(defaultRows, deduplicatedRows, report);
        Assert.Contains("  Time per row: ", scanBlock);
        Assert.Contains("  Time per row: ", defaultRowsBlock);
        Assert.Contains("  Time per row: ", onePerFileBlock);
        Assert.Contains("  Time per row: ", exactBlock);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows | OperatingSystems.Linux)]
    [TestCategory("OsSpecific")]
    public async Task Run_IndexWriteAndStorage_WithLinks_WriteLinkRowsAndReportTimePerRow()
    {
        await using var writeOut = new StringWriter();
        var writeRunner = CreateSteppingRunner(writeOut);
        Assert.AreEqual(0, await writeRunner.RunAsync([
            "index-write", "--synthetic", "200", "--iterations", "1", "--unique-names", "20",
            "--linked-file-share", "0.10", "--extra-names", "5"
        ]), writeOut.ToString());

        var writeReport = writeOut.ToString();
        Assert.Contains("Production transfer time per row: ", writeReport);
        var linkRows = ParseFieldUInt64(writeReport, @"link rows: ([0-9]+)");
        Assert.IsGreaterThan(0UL, linkRows, writeReport);

        await using var storageOut = new StringWriter();
        var storageRunner = CreateSteppingRunner(storageOut);
        Assert.AreEqual(0, await storageRunner.RunAsync([
            "index-storage", "--synthetic", "200", "--linked-file-share", "0.10", "--extra-names", "5"
        ]), storageOut.ToString());

        var storageReport = storageOut.ToString();
        Assert.IsGreaterThan(200UL, ParseFieldUInt64(storageReport, @"Live rows: ([0-9]+)"), storageReport);
        Assert.IsGreaterThan(0UL, ParseFieldUInt64(storageReport, @"Link rows: ([0-9]+)"), storageReport);
        Assert.Contains("Scan write time per row: ", storageReport);

        await using var indexOut = new StringWriter();
        var indexRunner = CreateSteppingRunner(indexOut);
        Assert.AreEqual(0, await indexRunner.RunAsync([
            "index", "--synthetic", "100", "--linked-file-share", "0.10", "--extra-names", "4", "--iterations", "1"
        ]), indexOut.ToString());
        Assert.Contains("  Time per row: ", indexOut.ToString());

        await using var pipelineOut = new StringWriter();
        var pipelineRunner = CreateSteppingRunner(pipelineOut);
        Assert.AreEqual(0, await pipelineRunner.RunAsync([
            "index-pipeline", "--synthetic", "100", "--linked-file-share", "0.10", "--extra-names", "4",
            "--iterations", "1"
        ]), pipelineOut.ToString());
        var pipelineReport = BenchmarkRunnerTests.Normalize(pipelineOut.ToString());
        Assert.Contains("--- rows-one-per-file ---", pipelineReport);
        Assert.Contains("  Time per row: ", BenchmarkRunnerTests.BlockText(pipelineReport, "rows-names"));
        Assert.Contains("  Time per row: ", BenchmarkRunnerTests.BlockText(pipelineReport, "rows-one-per-file"));
    }

    [TestMethod]
    [DataRow("0", "0", DisplayName = "zero initial links with journal link adds and removes")]
    [DataRow("0.10", "4", DisplayName = "initial scanned links with journal link adds and removes")]
    public async Task Run_IndexCatchUp_WithRealLinkAddsAndRemoves_AppliesAndVerifiesBoth(
        string linkedShare, string extraNames)
    {
        await using var output = new StringWriter();
        var runner = CreateSteppingRunner(output);
        string[] arguments = linkedShare == "0"
            ? ["index-catch-up", "--synthetic", "128", "--hard-link-share", "0.5", "--iterations", "1"]
            : [
                "index-catch-up", "--synthetic", "128", "--linked-file-share", linkedShare,
                "--extra-names", extraNames, "--hard-link-share", "0.5", "--iterations", "1"
            ];

        Assert.AreEqual(0, await runner.RunAsync(arguments), output.ToString());

        var report = output.ToString();
        var adds = ParseFieldUInt64(report, @"([0-9]+) link adds");
        var removes = ParseFieldUInt64(report, @"([0-9]+) link removes");
        Assert.IsGreaterThan(0UL, adds, report);
        Assert.IsGreaterThan(0UL, removes, report);
        Assert.Contains("Cold index scan time per row: ", report);
        Assert.Contains("Catch-up time per row: ", report);
    }

    [TestMethod]
    public async Task Run_IndexGrowth_WithLinks_MeasuresLinkRegionCopyAndBurstAndTimePerRow()
    {
        await using var zeroOut = new StringWriter();
        var zeroRunner = CreateSteppingRunner(zeroOut);
        Assert.AreEqual(0, await zeroRunner.RunAsync(["index-growth", "--synthetic", "100", "--iterations", "1"]),
            zeroOut.ToString());

        await using var linkedOut = new StringWriter();
        var linkedRunner = CreateSteppingRunner(linkedOut);
        Assert.AreEqual(0, await linkedRunner.RunAsync([
            "index-growth", "--synthetic", "100", "--linked-file-share", "0.10", "--extra-names", "4",
            "--iterations", "1"
        ]), linkedOut.ToString());

        var zeroReport = BenchmarkRunnerTests.Normalize(zeroOut.ToString());
        var linkedReport = BenchmarkRunnerTests.Normalize(linkedOut.ToString());
        Assert.Contains("--- growth-links ---", zeroReport);
        Assert.Contains("--- growth-links ---", linkedReport);
        Assert.Contains("  Time per row: ", linkedReport);
        Assert.Contains("--- growth-links-burst ---", linkedReport);
        Assert.Contains("refused by the Links region", linkedReport);
        // A burst with no plain batch has nothing to measure its pause against and reports zero.
        var linkBurst = ExtractSection(linkedReport, "growth-links-burst");
        Assert.DoesNotContain("median: 0.000 ms", linkBurst, linkedReport);
        Assert.DoesNotContain("Time per row", linkBurst, linkedReport);

        var zeroBytes = ParseFieldUInt64(ExtractSection(zeroReport, "growth-links"), @"Bytes written: ([0-9]+)");
        var linkedBytes = ParseFieldUInt64(ExtractSection(linkedReport, "growth-links"), @"Bytes written: ([0-9]+)");
        Assert.IsGreaterThan(zeroBytes, linkedBytes, linkedReport);
    }

    [TestMethod]
    [DataRow("native-timings", "--synthetic", "64", "--linked-file-share", "0.1")]
    [DataRow("native-timings", "--synthetic", "64", "--extra-names", "4")]
    [DataRow("native-timings", "--synthetic", "64", "--linked-file-share", "0.1", "--extra-names", "1024")]
    [DataRow("native-timings", "--synthetic", "64", "--linked-file-share", "NaN", "--extra-names", "4")]
    [DataRow("native-timings", "--synthetic", "64", "--seed", "-1")]
    [DataRow("native-timings", "--dump", "some.mft", "--linked-file-share", "0.1", "--extra-names", "4")]
    [DataRow("mft-enumeration", "--synthetic", "64", "--linked-file-share", "-0.1", "--extra-names", "4")]
    [DataRow("mft-enumeration", "--dump", "some.mft", "--seed", "7")]
    [DataRow("index", "--synthetic", "100", "--linked-file-share", "0.1")]
    [DataRow("index-pipeline", "--synthetic", "100", "--extra-names", "4")]
    [DataRow("index-write", "--synthetic", "200", "--iterations", "1", "--unique-names", "20", "--extra-names", "3")]
    [DataRow("index-storage", "--synthetic", "200", "--linked-file-share", "1.5", "--extra-names", "3")]
    [DataRow("index-catch-up", "--synthetic", "64", "--hard-link-share", "1.5")]
    [DataRow("index-catch-up", "--synthetic", "64", "--hard-link-share", "NaN")]
    [DataRow("index-growth", "--synthetic", "100", "--linked-file-share", "0.1", "--extra-names", "0")]
    public async Task Run_LinkBenchmarks_InvalidLinkArguments_ReportUsage(params string[] arguments)
    {
        await using var output = new StringWriter();
        var runner = CreateSteppingRunner(output);

        Assert.AreEqual(1, await runner.RunAsync(arguments), output.ToString());
        Assert.Contains("Usage: Benchmark.exe ", output.ToString());
    }

    static ulong ParseReturnedRecords(string text) =>
        ParseFieldUInt64(text, @"Records: [0-9]+ examined, ([0-9]+) returned");

    static (ulong BaseEntries, ulong LinkEntries) ParseStreamedRows(string text)
    {
        var match = Regex.Match(text, @"Streamed rows: ([0-9]+) base, ([0-9]+) links");
        Assert.IsTrue(match.Success, $"Expected Streamed rows in:\n{text}");
        return (
            ulong.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
            ulong.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
    }

    static ulong ParseFieldUInt64(string text, string pattern)
    {
        var match = Regex.Match(text, pattern);
        Assert.IsTrue(match.Success, $"Expected /{pattern}/ in:\n{text}");
        return ulong.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    static string ExtractSection(string report, string label)
    {
        var start = report.IndexOf($"--- {label} ---", StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, start, label);
        var end = report.IndexOf("--- ", start + label.Length + 8, StringComparison.Ordinal);
        return end < 0 ? report[start..] : report[start..end];
    }
}
