using System.Reflection;
using Benchmark;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BenchmarkRunnerTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Windows | OperatingSystems.Linux)]
    [TestCategory("OsSpecific")]
    public async Task Run_IndexPipeline_ReportsExactSizingPhasesAndGeometry()
    {
        Assert.AreEqual(0, await _runner.RunAsync(["index-pipeline", "--synthetic", "100", "--iterations", "1"]), _output.ToString());
        var output = _output.ToString();
        foreach (var label in new[]
                 {
                     "Base slice time:", "Link count time:", "Link extension time:", "Link write time:",
                     "Posting build time:", "Total managed-writer time:", "Final file bytes:", "Peak file bytes:",
                     "Link entry bytes:", "Link bucket bytes:", "Posting row words:"
                 })
        {
            Assert.Contains(label, output);
        }
    }

    [TestMethod]
    public async Task Run_IndexStorage_BrokerReportsFramesAndDerivedReserve()
    {
        Assert.AreEqual(0, await _runner.RunAsync([
            "index-storage", "--synthetic", "200", "--linked-file-share", "0.10", "--extra-names", "5",
            "--delivery", "broker"
        ]), _output.ToString());
        var output = _output.ToString();
        Assert.Contains("Delivery: broker (in-memory managed writer and frame codec)", output);
        Assert.Contains("Broker frame bytes: ", output);
        Assert.Contains("Broker throughput bytes per second: ", output);
        Assert.Contains("Derived former-reserve link capacity: ", output);
        Assert.Contains("Derived former-reserve file bytes: ", output);
        Assert.Contains("Final file bytes: ", output);
        Assert.Contains("Peak file bytes: ", output);
        Assert.Contains("Base slice time: ", output);
        Assert.Contains("Link count time: ", output);
        Assert.Contains("Link extension time: ", output);
        Assert.Contains("Link write time: ", output);
        Assert.Contains("Total managed-writer time: ", output);
        Assert.Contains("Peak private bytes: ", output);
        Assert.Contains("Peak working set bytes: ", output);
        Assert.Contains("Broker stream decode passes: 1", output);
        Assert.IsTrue(BenchmarkRunner.RequiresBrokerLinkFrames(nameRegionsNeedGrowth: false));
        Assert.IsFalse(BenchmarkRunner.RequiresBrokerLinkFrames(nameRegionsNeedGrowth: true));
    }

    [TestMethod]
    public async Task Run_IndexStorage_ZeroLinksChecksByteIdentity()
    {
        Assert.AreEqual(0, await _runner.RunAsync(["index-storage", "--synthetic", "200"]), _output.ToString());
        Assert.Contains("Zero-link block byte-identical: yes", _output.ToString());
        Assert.Contains("Derived former-reserve link capacity: 26215", _output.ToString());
        Assert.Contains("Derived exact-minus-former file bytes: -1384448", _output.ToString());
    }

    [TestMethod]
    [DataRow("--delivery", "pipes")]
    [DataRow("--delivery")]
    public async Task Run_IndexStorage_InvalidDelivery_ReportsUsage(params string[] arguments)
    {
        Assert.AreEqual(1, await _runner.RunAsync(["index-storage", "--synthetic", "200", .. arguments]));
        Assert.Contains("Usage: Benchmark.exe index-storage", _output.ToString());
    }
}

public partial class BenchmarkRunnerTests
{
    [TestMethod]
    public void Median_EvenLongSample_TruncatesMidpoint_Issue1079()
    {
        var method = typeof(BenchmarkRunner).GetMethod(
            "Median",
            BindingFlags.NonPublic | BindingFlags.Static,
            [typeof(IEnumerable<long>)]);
        Assert.IsNotNull(method);
        var median = method.CreateDelegate<Func<IEnumerable<long>, long>>();
        Assert.AreEqual(6L, median([20L, 5L, 2L, 8L]));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows | OperatingSystems.Linux)]
    [TestCategory("OsSpecific")]
    public async Task Run_IndexPipeline_ReportsCompletionAndBothRowPasses_Issue882()
    {
        Assert.AreEqual(0, await _runner.RunAsync(["index-pipeline", "--synthetic", "200", "--distinct-names", "20", "--iterations", "5"]), _output.ToString());
        var output = _output.ToString();
        Assert.Contains("Rows: 200; Distinct names: 20; Iterations: 5", output);
        Assert.Contains("--- block-completion ---", output);
        Assert.Contains("--- posting-rebuild ---", output);
        Assert.Contains("--- rows-metadata ---", output);
        Assert.Contains("--- rows-names ---", output);
        Assert.Contains("--- rows-paths ---", output);
        Assert.Contains("Path allocated bytes:", output);
        Assert.Contains("Checksum: 200", output);
        Assert.Contains("Name Checksum: -8998155903086285788", output);
        Assert.Contains("Peak private bytes:", output);
        Assert.Contains("Peak working set:", output);
    }

    [TestMethod]
    [DataRow]
    [DataRow("--synthetic")]
    [DataRow("--synthetic", "invalid")]
    [DataRow("--synthetic", "100000001")]
    [DataRow("--synthetic", "0")]
    [DataRow("--synthetic", "200", "--iterations")]
    [DataRow("--synthetic", "200", "--iterations", "invalid")]
    [DataRow("--synthetic", "200", "--iterations", "1", "--iterations", "2")]
    [DataRow("--synthetic", "200", "--distinct-names", "invalid")]
    [DataRow("--synthetic", "200", "--distinct-names", "201")]
    [DataRow("--synthetic", "200", "--iterations", "0")]
    [DataRow("--synthetic", "200", "--ITERATIONS", "1")]
    [DataRow("--synthetic", "200", "--DISTINCT-NAMES", "20")]
    [DataRow("--iterations", "1", "--synthetic", "200")]
    [DataRow("--synthetic", "200", "--distinct-names", "0")]
    [DataRow("--synthetic", "200", "--unknown", "5")]
    public async Task Run_IndexPipeline_RejectsInvalidArguments(params string[] arguments)
    {
        Assert.AreEqual(1, await _runner.RunAsync(["index-pipeline", .. arguments]));
        Assert.Contains("Usage: Benchmark.exe index-pipeline", _output.ToString());
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows | OperatingSystems.Linux)]
    [TestCategory("OsSpecific")]
    public async Task Run_IndexPipeline_AcceptsIterationsBeforeDistinctNames()
    {
        Assert.AreEqual(0, await _runner.RunAsync(["index-pipeline", "--synthetic", "20", "--iterations", "2", "--distinct-names", "10"]), _output.ToString());
        Assert.Contains("Rows: 20; Distinct names: 10; Iterations: 2", _output.ToString());
    }

    [TestMethod]
    public async Task Run_IndexStorage_ReportsProductionWritesAndNameRegionUsage()
    {
        var runner = new BenchmarkRunner(_output,
            new FakeTimeProvider { AutoAdvanceAmount = TimeSpan.FromMilliseconds(1) }, FixedMemoryAsync);
        Assert.AreEqual(0, await runner.RunAsync(["index-storage", "--synthetic", "200"]), _output.ToString());
        var output = _output.ToString();
        Assert.Contains("Input records: 200", output);
        Assert.Contains("Live rows: 200", output);
        Assert.Contains("Name entries: 198", output);
        Assert.Contains("Name-pool used bytes: 3909", output);
        Assert.Contains("Name-entry used bytes: 2376", output);
        Assert.Contains("Name entry capacity: ", output);
        Assert.Contains("Bucket bytes: 131072", output);
        Assert.Contains("Scan write time: 7.000 ms", output);
        Assert.Contains("Scan write time per row: 35000.00 ns", output);
        Assert.Contains("Skipped records: 0", output);
    }

    [TestMethod]
    [DataRow("--synthetic", "0")]
    [DataRow("--synthetic", "5")]
    [DataRow("--synthetic", "invalid")]
    [DataRow("--synthetic", "100000001")]
    [DataRow("--synthetic", "200", "--unknown", "5")]
    [DataRow("--synthetic", "200", "--iterations", "2")]
    [DataRow("--unknown", "200")]
    public async Task Run_IndexStorage_InvalidArguments_ReportUsage(params string[] arguments)
    {
        Assert.AreEqual(1, await _runner.RunAsync(["index-storage", .. arguments]));
        Assert.Contains("Usage: Benchmark.exe index-storage", _output.ToString());
    }

    [TestMethod]
    public async Task Run_IndexStorage_ClockFailure_ReportsErrorAndReturnsOne()
    {
        await using var output = new StringWriter();
        var runner = new BenchmarkRunner(output, new ThrowingClock());

        Assert.AreEqual(1, await runner.RunAsync(["index-storage", "--synthetic", "6"]));
        Assert.Contains("Error: injected clock failure", output.ToString());
    }

    sealed class ThrowingClock : TimeProvider
    {
        public override long GetTimestamp() => throw new InvalidOperationException("injected clock failure");
    }

    [TestMethod]
    public async Task Run_IndexStorage_WithoutSyntheticCount_PrintsUsage()
    {
        Assert.AreEqual(1, await _runner.RunAsync(["index-storage"]));
        Assert.Contains("Usage: Benchmark.exe index-storage --synthetic N", _output.ToString());
    }
}
