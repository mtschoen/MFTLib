using System.Text.Json;
using Benchmark;
using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The scenario memory capture, its worker process, and the peak-memory readings the benchmark reports.
public partial class BenchmarkRunnerTests
{
    [TestMethod]
    [DataRow(true, 900L, "windows-os-peak")]
    [DataRow(false, 800L, "linux-sampled-vmdata-10ms")]
    public async Task MemoryCapture_RetainsThePeakAndSamplesBeforeFinish(
        bool operatingSystemPeak, long expectedPrivate, string expectedMethod)
    {
        var clock = new FakeTimeProvider();
        var readings = new Queue<MemoryReading>(
        [
            new MemoryReading(100, 300, 400),
            new MemoryReading(800, 900, 1000),
            new MemoryReading(200, 900, 1000)
        ]);
        var capture = new ScenarioMemoryCapture(
            () => readings.Count > 1 ? readings.Dequeue() : readings.Peek(),
            operatingSystemPeak,
            clock);
        capture.Sample();
        clock.Advance(TimeSpan.FromMilliseconds(10));
        var result = await capture.FinishAsync();
        Assert.AreEqual(expectedPrivate, result.PeakPrivateBytes);
        Assert.AreEqual(1000L, result.PeakWorkingSetBytes);
        Assert.AreEqual(expectedMethod, result.Method);
        Assert.AreEqual(Environment.ProcessId, result.ProcessId);
        await capture.DisposeAsync();
        await capture.DisposeAsync();
    }

    [TestMethod]
    public async Task MemoryCapture_SamplerFailureCannotProduceAResult()
    {
        var clock = new FakeTimeProvider();
        var readings = new Queue<MemoryReading>([new MemoryReading(100, 0, 200)]);
        await using (var capture = new ScenarioMemoryCapture(
            () => readings.TryDequeue(out var reading) ? reading : throw new IOException("counter unavailable"),
            false, clock))
        {
            clock.Advance(TimeSpan.FromMilliseconds(10));
            var exception = await Assert.ThrowsAsync<IOException>(() => capture.FinishAsync());
            Assert.Contains("counter unavailable", exception.Message);
            Assert.ThrowsExactly<IOException>(() => capture.Sample());
        }

        await using var zeroCapture = new ScenarioMemoryCapture(
            () => new MemoryReading(0, 0, 0), true, clock);
        var zeroException = await Assert.ThrowsAsync<InvalidOperationException>(() => zeroCapture.FinishAsync());
        Assert.Contains("Process memory counters are unavailable.", zeroException.Message);
        Assert.ThrowsExactly<PlatformNotSupportedException>(
            () => ScenarioMemoryCapture.EnsureSupportedPlatform(isWindows: false, isLinux: false));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows | OperatingSystems.Linux)]
    [TestCategory("OsSpecific")]
    public async Task MemoryWorker_LinkedStorageRequest_ReturnsTheMeasuredCounters()
    {
        var request = new ScenarioMemoryRequest("index-storage", _directory, 1, Rows: 64,
            Links: new SyntheticLinkOptions(0.25, 2), Delivery: "broker");
        using var input = new StringReader(JsonSerializer.Serialize(request));
        await using var output = new StringWriter();
        await using var error = new StringWriter();

        Assert.AreEqual(0, await BenchmarkRunner.RunMemoryWorkerAsync(input, output, error), error.ToString());

        var result = JsonSerializer.Deserialize<ScenarioMemoryResult>(output.ToString());
        Assert.IsNotNull(result);
        Assert.IsGreaterThan(0L, result.PeakPrivateBytes);
        Assert.IsGreaterThan(0L, result.PeakWorkingSetBytes);
        Assert.AreEqual(Environment.ProcessId, result.ProcessId);
        Assert.AreEqual("", error.ToString());
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows | OperatingSystems.Linux)]
    [TestCategory("OsSpecific")]
    public async Task MemoryProcess_UsesANewProcessForEveryScenario()
    {
        var startInfo = ScenarioMemoryProcess.CreateStartInfo(typeof(BenchmarkRunner).Assembly.Location);
        CollectionAssert.Contains(startInfo.ArgumentList, "--measure-memory");

        var cache = Directory.CreateDirectory(Path.Combine(_directory, "cache with spaces")).FullName;
        var expectedShape = SyntheticScanShape.Default(ProducerKind.Walk);
        WriteCacheBlock(cache, cache, 'T', expectedShape);
        var input = new IndexMemoryInput("T:", cache, 1, ProducerKind.Walk,
            new CacheTag("TEST", 'T').PackedFourCc, 'T', expectedShape);
        var first = await ScenarioMemoryProcess.MeasureAsync(
            new ScenarioMemoryRequest("exact-search", cache, 1, input), TestContext.CancellationToken);
        var second = await ScenarioMemoryProcess.MeasureAsync(
            new ScenarioMemoryRequest("substring-search", cache, 1, input), TestContext.CancellationToken);
        Assert.AreNotEqual(Environment.ProcessId, first.ProcessId);
        Assert.AreNotEqual(Environment.ProcessId, second.ProcessId);
        Assert.IsTrue(first.PeakPrivateBytes > 0 && second.PeakPrivateBytes > 0);
        Assert.IsTrue(first.PeakWorkingSetBytes > 0 && second.PeakWorkingSetBytes > 0);
        Assert.AreEqual(first.Method, second.Method);
        Assert.IsTrue(File.Exists(Path.Combine(cache, "T-0000000000000001.mlix")));

        var walkRoot = Directory.CreateDirectory(Path.Combine(_directory, "walk-root")).FullName;
        foreach (var walkScenario in new[] { "directory-walk-sequential", "directory-walk-parallel" })
        {
            var walkResult = await ScenarioMemoryProcess.MeasureAsync(
                new ScenarioMemoryRequest(walkScenario, walkRoot, 1, Rows: 1), TestContext.CancellationToken);
            Assert.AreNotEqual(Environment.ProcessId, walkResult.ProcessId);
            Assert.IsGreaterThan(0, walkResult.PeakPrivateBytes);
            Assert.IsGreaterThan(0, walkResult.PeakWorkingSetBytes);
        }
        Assert.IsTrue(Directory.Exists(walkRoot));

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            ScenarioMemoryProcess.MeasureAsync(
                new ScenarioMemoryRequest("exact-search", cache, 1, input), cancelled.Token));

        var missingCache = Path.Combine(_directory, "missing-cache");
        var missingFailure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ScenarioMemoryProcess.MeasureAsync(
                new ScenarioMemoryRequest("exact-search", missingCache, 1, input), TestContext.CancellationToken));
        Assert.Contains("exact-search", missingFailure.Message);

        foreach (var payload in new[]
        {
            "",
            "null",
            "{invalid",
            "{\"Scenario\":\"exact-search\",\"InputPath\":\"\",\"Iterations\":1}",
            "{\"Scenario\":\"unknown\",\"InputPath\":\"x\",\"Iterations\":1}",
            "{\"Scenario\":\"exact-search\",\"InputPath\":\"x\",\"Iterations\":1}",
            "{\"Scenario\":\"native-parse-timings\",\"InputPath\":\"x\",\"Iterations\":1,\"Rows\":1}",
            "{\"Scenario\":\"directory-walk-sequential\",\"InputPath\":\"x\",\"Iterations\":1,\"Rows\":0}",
            "{\"Scenario\":\"index-storage\",\"InputPath\":\"x\",\"Iterations\":1,\"Rows\":5}",
            "{\"Scenario\":\"index-storage\",\"InputPath\":\"x\",\"Iterations\":1,\"Rows\":100000001}",
            "{\"Scenario\":\"index-storage\",\"InputPath\":\"x\",\"Iterations\":1,\"Rows\":64,\"Delivery\":\"pipes\"}",
            "{\"Scenario\":\"index-storage\",\"InputPath\":\"x\",\"Iterations\":1,\"Rows\":64,\"Index\":{}}"
        })
        {
            await using var workerOut = new StringWriter();
            await using var workerError = new StringWriter();
            Assert.AreEqual(1, await BenchmarkRunner.RunMemoryWorkerAsync(
                new StringReader(payload), workerOut, workerError));
            Assert.AreEqual("", workerOut.ToString());
            Assert.StartsWith("Error:", workerError.ToString());
        }

        Assert.ThrowsExactly<InvalidOperationException>(
            () => ScenarioMemoryProcess.ParseWorkerResult("exact-search", 1, 0, "{bad", ""));
        Assert.ThrowsExactly<InvalidOperationException>(
            () => ScenarioMemoryProcess.ParseWorkerResult(
                "exact-search", 1, 0, "{\"PeakPrivateBytes\":0,\"PeakWorkingSetBytes\":1,\"Method\":\"m\",\"ProcessId\":1}", ""));
        Assert.ThrowsExactly<InvalidOperationException>(
            () => ScenarioMemoryProcess.ParseWorkerResult(
                "exact-search", 1, 0, "{\"PeakPrivateBytes\":1,\"PeakWorkingSetBytes\":1,\"Method\":\"m\",\"ProcessId\":2}", ""));
    }
}
