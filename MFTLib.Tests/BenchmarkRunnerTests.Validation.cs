using System.Diagnostics;
using Benchmark;
using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// What the benchmark refuses before it measures anything: unreadable reports, malformed worker requests, bad
// arguments, and a growth session that cannot open its block.
public partial class BenchmarkRunnerTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Compare_UnreadableReportFile_ReturnsOneAndNamesTheSide(bool beforeIsLocked)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("FileShare.None does not prevent another read handle on this platform.");
        }

        var before = Path.Combine(_directory, "before.txt");
        var after = Path.Combine(_directory, "after.txt");
        await File.WriteAllTextAsync(before, ScenarioReport("1.000"), TestContext.CancellationToken);
        await File.WriteAllTextAsync(after, ScenarioReport("1.000"), TestContext.CancellationToken);

        await using (new FileStream(beforeIsLocked ? before : after, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.AreEqual(1, await _runner.RunAsync(["compare", before, after, "exact-search"]));
        }

        Assert.Contains($"Error: {(beforeIsLocked ? "Baseline before" : "Benchmark after")} file could not be read", _output.ToString());
        Assert.DoesNotContain("PASSED", _output.ToString());
        _output.GetStringBuilder().Clear();
        Assert.AreEqual(0, await _runner.RunAsync(["compare", before, after, "exact-search"]));
    }

    static IndexMemoryInput ValidIndexInput(string root, ProducerKind producer = ProducerKind.Enumeration,
        ulong? scanShape = null) =>
        new("T:", root, 1, producer, new CacheTag("TEST", 'T').PackedFourCc, 1,
            scanShape ?? SyntheticScanShape.Default(producer));

    [TestMethod]
    [DataRow("exact-search", 1u, null, "Invalid index memory scenario")]
    [DataRow("exact-search", 0u, "blank-root", "Invalid index memory identity")]
    [DataRow("exact-search", 0u, "bad-drive", "Invalid index memory identity")]
    [DataRow("exact-search", 0u, "bad-producer", "Invalid index memory identity")]
    [DataRow("exact-search", 0u, "bad-fourcc", "Invalid index memory identity")]
    [DataRow("substring-search", 0u, "enumeration-with-mft-shape", "Unsupported index memory scan shape")]
    [DataRow("substring-search", 0u, "mft-with-enumeration-shape", "Unsupported index memory scan shape")]
    public async Task MeasureMemory_InvalidIndexRequest_IsRefusedBeforeTheCacheIsTouched(
        string scenario, uint rows, string? defect, string message)
    {
        var cache = Directory.CreateDirectory(Path.Combine(_directory, "untouched-cache")).FullName;
        var valid = ValidIndexInput(cache);
        var index = defect switch
        {
            "blank-root" => valid with { RootDirectory = " " },
            "bad-drive" => valid with { Drive = "1:" },
            "bad-producer" => valid with { Producer = (ProducerKind)99 },
            "bad-fourcc" => valid with { PackedFourCc = 0x80808080 },
            "enumeration-with-mft-shape" => valid with { ScanShape = SyntheticScanShape.Default(ProducerKind.Mft) },
            "mft-with-enumeration-shape" => valid with { Producer = ProducerKind.Mft },
            _ => valid
        };

        await using var capture = FixedMemoryCapture();
        var exception = await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            BenchmarkRunner.MeasureIndexMemoryAsync(new ScenarioMemoryRequest(scenario, cache, 1, index, rows), capture));

        Assert.StartsWith(message, exception.Message);
        Assert.IsEmpty(Directory.GetFileSystemEntries(cache));
    }

    // For tests whose subject is not the reading, so they need no operating system memory counters.
    static ScenarioMemoryCapture FixedMemoryCapture() =>
        new(() => new MemoryReading(1, 1, 1), useOperatingSystemPeak: true, new FakeTimeProvider());

    [TestMethod]
    public async Task MeasureIndexMemory_AnotherScenarioName_IsRefused()
    {
        await using var capture = FixedMemoryCapture();
        var exception = await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            BenchmarkRunner.MeasureIndexMemoryAsync(
                new ScenarioMemoryRequest("native-parse-timings", _directory, 1, ValidIndexInput(_directory)), capture));
        Assert.StartsWith("Invalid index memory scenario 'native-parse-timings'", exception.Message);
    }

    [TestMethod]
    [DataRow("native-parse-timings", true, 0u, "Invalid native memory request")]
    [DataRow("native-parse-timings", false, 1u, "Invalid native memory request")]
    [DataRow("enumeration-walk-sequential", true, 1u, "Invalid enumeration walk memory request")]
    [DataRow("enumeration-walk-parallel", false, 0u, "Invalid enumeration walk memory request")]
    [DataRow("enumeration-walk-parallel", false, 10_000_001u, "Invalid enumeration walk memory request")]
    public async Task MeasureMemory_NativeAndWalkRequestsWithAnIndexOrBadRows_AreRefused(
        string scenario, bool withIndex, uint rows, string message)
    {
        var request = new ScenarioMemoryRequest(scenario, _directory, 1, withIndex ? ValidIndexInput(_directory) : null, rows);

        await using var capture = FixedMemoryCapture();
        var exception = await Assert.ThrowsExactlyAsync<ArgumentException>(() => scenario == "native-parse-timings"
            ? BenchmarkRunner.MeasureNativeMemoryAsync(request, capture)
            : BenchmarkRunner.MeasureWalkMemoryAsync(request, capture));

        Assert.StartsWith(message, exception.Message);
    }

    // The dispatcher opens a real capture. Other tests reach these two scenario names only in a worker process.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows | OperatingSystems.Linux)]
    [TestCategory("OsSpecific")]
    [DataRow("substring-search", ProducerKind.Enumeration, ProducerKind.Mft, 0u, "Unsupported index memory scan shape")]
    [DataRow("substring-search", ProducerKind.Mft, ProducerKind.Enumeration, 0u, "Unsupported index memory scan shape")]
    [DataRow("enumeration-walk-parallel", null, null, 0u, "Invalid enumeration walk memory request")]
    [DataRow("enumeration-walk-parallel", null, null, 10_000_001u, "Invalid enumeration walk memory request")]
    public async Task MeasureMemory_DispatchedInvalidRequest_IsRefusedByItsScenario(
        string scenario, ProducerKind? producer, ProducerKind? shapeProducer, uint rows, string message)
    {
        var index = producer is { } indexProducer && shapeProducer is { } indexShape
            ? ValidIndexInput(_directory, indexProducer, SyntheticScanShape.Default(indexShape))
            : null;
        var request = new ScenarioMemoryRequest(scenario, _directory, 1, index, rows);

        var exception = await Assert.ThrowsExactlyAsync<ArgumentException>(() => BenchmarkRunner.MeasureMemoryAsync(request));

        Assert.StartsWith(message, exception.Message);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task MeasureNativeAndWalkMemory_AnotherScenarioName_IsRefused(bool native)
    {
        await using var capture = FixedMemoryCapture();
        var request = new ScenarioMemoryRequest("exact-search", _directory, 1, null, native ? 0u : 1u);

        var exception = await Assert.ThrowsExactlyAsync<ArgumentException>(() => native
            ? BenchmarkRunner.MeasureNativeMemoryAsync(request, capture)
            : BenchmarkRunner.MeasureWalkMemoryAsync(request, capture));

        Assert.StartsWith(native ? "Invalid native memory request" : "Invalid enumeration walk memory request", exception.Message);
    }

    [TestMethod]
    public void CachedBlockOptions_DirectoryRoot_ReportsNoVolumeAndTheStoredIdentity()
    {
        var root = RootKey.FromDirectory(_directory);

        var options = CachedBlockOptionsFactory.Create(root, _directory, 7, ProducerKind.Enumeration);

        Assert.AreEqual(ProducerSelection.WalkOnly, options.Producer);
        var facts = options.VolumeFacts!(root, _directory);
        Assert.IsNull(facts.Volume);
        Assert.AreEqual(7UL, facts.VolumeSerial);
        Assert.AreEqual(_directory, facts.VolumeRootDirectory);
    }

    [TestMethod]
    public void GrowthSyntheticVolume_FewerRowsThanTheMinimum_IsRefused()
    {
        var exception = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => new GrowthSyntheticVolume(GrowthSyntheticVolume.MinimumRows - 1));
        Assert.AreEqual("rows", exception.ParamName);
    }

    [TestMethod]
    public async Task GrowthSession_BlockThatDoesNotOpen_IsRefusedAndNothingStaysOpen()
    {
        var blockPath = Path.Combine(_directory, BlockFile.BlockFileName(GrowthSyntheticVolume.Volume, 0));
        await File.WriteAllTextAsync(blockPath, "not a block", TestContext.CancellationToken);
        var work = Directory.CreateDirectory(Path.Combine(_directory, "work")).FullName;

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            GrowthSession.OpenAsync(blockPath, work, new FakeTimeProvider()));

        Assert.StartsWith("The synthetic growth block did not open:", exception.Message);
    }

    [TestMethod]
    public async Task GrowthSession_DisposedTwice_RefusesToReadItsBlock()
    {
        var blockPath = Path.Combine(_directory, BlockFile.BlockFileName(GrowthSyntheticVolume.Volume, 0));
        new GrowthSyntheticVolume(GrowthSyntheticVolume.MinimumRows).Write(blockPath);
        var work = Directory.CreateDirectory(Path.Combine(_directory, "work")).FullName;
        var session = await GrowthSession.OpenAsync(blockPath, work, new FakeTimeProvider());
        Assert.IsNotNull(session.Block);

        await session.DisposeAsync();
        await session.DisposeAsync();

        Assert.ThrowsExactly<ObjectDisposedException>(() => session.Block);
    }

    [TestMethod]
    public async Task Program_ChildWithoutTheMeasureFlag_PrintsUsageAndExitsOne()
    {
        var startInfo = ScenarioMemoryProcess.CreateStartInfo(typeof(BenchmarkRunner).Assembly.Location);
        startInfo.ArgumentList[^1] = "bogus";
        startInfo.RedirectStandardInput = false;
        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.CancellationToken);
        await process.WaitForExitAsync(TestContext.CancellationToken);

        Assert.AreEqual(1, process.ExitCode);
        Assert.Contains("Usage: Benchmark.exe <", await output);
    }
}
