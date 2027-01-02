// Holds the existing benchmark CLI, worker-memory, report, and comparison regression fixture in one partial module.
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Benchmark;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
[SuppressMessage("Design", "CA1001",
    Justification = "Cleanup is [TestCleanup], the MSTest-idiomatic disposal path this test project uses " +
                     "throughout rather than IDisposable on the test class itself.")]
public partial class BenchmarkRunnerTests
{
    [TestMethod]
    public void Constructor_NullTimeProvider_ThrowsArgumentNullException()
    {
        var exception = Assert.ThrowsExactly<ArgumentNullException>(
            () => new BenchmarkRunner(_output, null!));
        Assert.AreEqual("timeProvider", exception.ParamName);
    }

    [TestMethod]
    [DataRow("--synthetic", "0")]
    [DataRow("--synthetic", "invalid")]
    [DataRow("--synthetic", "4294967295")]
    [DataRow("--unknown", "10")]
    [DataRow("--synthetic", "10", "--iterations", "0")]
    [DataRow("--synthetic", "10", "--iterations", "invalid")]
    [DataRow("--synthetic", "10", "--iterations")]
    [DataRow("--iterations", "2", "--synthetic", "10")]
    [DataRow("--synthetic", "10", "--out")]
    [DataRow("--synthetic", "10", "--cache-directory", "other")]
    [DataRow("--cache-directory", "")]
    [DataRow("--synthetic")]
    [DataRow]
    public async Task Run_Index_InvalidArguments_ReportUsage(params string[] arguments)
    {
        Assert.AreEqual(1, await _runner.RunAsync(["index", .. arguments]));
        Assert.Contains("Usage: Benchmark.exe index", _output.ToString());
    }

    [TestMethod]
    public void PrintIndexMedian_UsesElapsedQueryTime()
    {
        const int iterations = 3;
        const string expected = "5.000";
        var clock = new FakeTimeProvider();
        using var output = new StringWriter();
        var runner = new BenchmarkRunner(output, clock);
        var durations = new Queue<double>([9, 1, 5]);
        runner.PrintIndexMedian("exact-search", () =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(durations.Dequeue()));
            return Array.Empty<FileEntry>();
        }, iterations, output.WriteLine);
        Assert.Contains($"Median: {expected} ms; Matches: 0", output.ToString());
        Assert.IsEmpty(durations);
    }

    [TestMethod]
    [DataRow(1, 3)]
    [DataRow(10, 4)]
    public async Task Run_Index_Synthetic_ReportsGeometryAndControlledMedians(int rows, int iterations)
    {
        Assert.AreEqual(0, await _runner.RunAsync(["INDEX", "--synthetic", rows.ToString(CultureInfo.InvariantCulture), "--iterations", iterations.ToString(CultureInfo.InvariantCulture)]));
        var output = _output.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains($"Rows: {rows}", output);
        Assert.Contains($"Slot capacity: {BlockLayout.ComputeSlotCapacity((uint)rows)}", output);
        Assert.Contains("File bytes:", output);
        Assert.Contains("Name-pool bytes:", output);
        Assert.Contains("Name-pool capacity bytes:", output);
        Assert.Contains("Multi-name exact (5 names): median", output);
        Assert.Contains("Differing rows vs per-name search: 0", output);
        Assert.Contains("--- exact-search ---", output);
        Assert.Contains("--- substring-search ---", output);
        Assert.Contains("--- dense-substring-search ---", output);
        Assert.Contains("Dense query: file-", output);
        Assert.Contains($"Matches: {(rows == 1 ? 0 : 1)}", output);
        Assert.Contains("  Peak private bytes: 100\n  Peak working set: 300\n  Memory measurement: windows-os-peak", output);
        Assert.Contains("  Peak private bytes: 200\n  Peak working set: 300\n  Memory measurement: windows-os-peak", output);
        Assert.IsLessThan(
            output.IndexOf("--- substring-search ---", StringComparison.Ordinal),
            output.IndexOf("Peak private bytes: 100", StringComparison.Ordinal));
        Assert.IsGreaterThan(
            output.IndexOf("--- substring-search ---", StringComparison.Ordinal),
            output.IndexOf("Peak private bytes: 200", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("--synthetic", "15")]
    [DataRow("--synthetic", "invalid")]
    [DataRow("--synthetic", "10000001")]
    [DataRow("--dump", "")]
    [DataRow("--synthetic", "64", "--iterations", "0")]
    [DataRow("--unknown", "64")]
    [DataRow]
    public async Task Run_NativeTimings_InvalidArguments_ReportUsage(params string[] arguments)
    {
        Assert.AreEqual(1, await _runner.RunAsync(["native-timings", .. arguments]));
        Assert.Contains("Usage: Benchmark.exe native-timings", _output.ToString());
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    [OSCondition(OperatingSystems.Windows | OperatingSystems.Linux)]
    [TestCategory("OsSpecific")]
    public async Task Run_NativeTimings_Synthetic_PrintsTheIoFixupParseTotalBreakdown()
    {
        var runner = new BenchmarkRunner(_output, new FakeTimeProvider());
        Assert.AreEqual(0, await runner.RunAsync(["native-timings", "--synthetic", "4096", "--iterations", "2"]));
        var output = _output.ToString();
        Assert.Contains("Commit:", output);
        Assert.Contains("--- native-parse-timings ---", output);
        Assert.Contains("  Parse path: streaming (OpenSliceStream)", output);
        Assert.MatchesRegex(@"(?m)^  Streamed rows: [1-9][0-9]* base, 0 links\r?$", output);
        Assert.MatchesRegex(@"(?m)^  Median: [0-9.]+ ms\r?$", output);
        Assert.MatchesRegex(@"(?m)^  Peak private bytes: [1-9][0-9]*\r?$", output);
        Assert.MatchesRegex(@"(?m)^  Peak working set: [1-9][0-9]*\r?$", output);
        Assert.Contains("Memory measurement:", output);
        Assert.Contains("Records: 4096 examined", output);
        Assert.Contains("(median of 2 runs)", output);
        var milliseconds = new Dictionary<string, double>();
        foreach (var label in new[] { "Native I/O", "Native fixup", "Native parse", "Native total" })
        {
            var match = Regex.Match(output, Regex.Escape(label) + @":\s+([0-9.]+) ms");
            Assert.IsTrue(match.Success, $"{label} line is present.");
            milliseconds[label] = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        }
        foreach (var label in new[] { "Native I/O", "Native fixup", "Native parse" })
        {
            Assert.IsGreaterThanOrEqualTo(milliseconds[label], milliseconds["Native total"], $"The total bounds {label}.");
        }
        Assert.MatchesRegex(BoundStageRegex(), output);
        Assert.Contains("buffered", output);
        Assert.DoesNotContain("disk is the bottleneck", output, "The verdict names a stage, not the disk.");

        var reportPath = Path.Combine(_directory, "native-report.txt");
        await File.WriteAllTextAsync(reportPath, output, TestContext.CancellationToken);
        Assert.AreEqual(0, await runner.RunAsync(["compare", reportPath, reportPath, "native-parse-timings"]));
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public async Task Run_NativeTimings_OverAFixedMemoryReading_PrintsTheBreakdownOnEveryPlatform()
    {
        // The test above measures in a worker process, which macOS refuses; this one keeps the breakdown covered there.
        var runner = new BenchmarkRunner(_output, new FakeTimeProvider(), async request =>
        {
            await using var capture = FixedMemoryCapture();
            return await BenchmarkRunner.MeasureNativeMemoryAsync(request, capture);
        });

        Assert.AreEqual(0, await runner.RunAsync(["native-timings", "--synthetic", "4096", "--iterations", "2"]));

        var output = _output.ToString();
        Assert.Contains("  Parse path: streaming (OpenSliceStream)", output);
        Assert.MatchesRegex(@"(?m)^  Streamed rows: [1-9][0-9]* base, 0 links\r?$", output);
        Assert.Contains("Records: 4096 examined", output);
        Assert.Contains("(median of 2 runs)", output);
        foreach (var label in new[] { "Native I/O", "Native fixup", "Native parse", "Native total" })
        {
            Assert.MatchesRegex(Regex.Escape(label) + @":\s+[0-9.]+ ms", output);
        }
        Assert.MatchesRegex(BoundStageRegex(), output);
    }

    [TestMethod]
    [DataRow(10, 4, 5, "the read (I/O) stage dominates")]
    [DataRow(9, 4, 5, "the parse (CPU) stage dominates")]
    public void DescribeDominantStage_IdentifiesWhetherIoExceedsFixupPlusParse(
        int ioMilliseconds, int fixupMilliseconds, int parseMilliseconds, string expected) =>
        Assert.AreEqual(expected, BenchmarkRunner.DescribeDominantStage(
            TimeSpan.FromMilliseconds(ioMilliseconds),
            TimeSpan.FromMilliseconds(fixupMilliseconds),
            TimeSpan.FromMilliseconds(parseMilliseconds)));

    [TestMethod]
    public async Task Run_NativeTimings_MissingDump_ReportsError()
    {
        using var missingDump = new TempFile("missing-dump", create: false);
        Assert.AreEqual(1, await _runner.RunAsync(["native-timings", "--dump", missingDump.Path]));
        Assert.Contains("Error:", _output.ToString());
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ScenarioMemoryProcess.MeasureAsync(
                new ScenarioMemoryRequest("native-parse-timings", missingDump.Path, 1), TestContext.CancellationToken));
        Assert.Contains("native-parse-timings", exception.Message);
    }

    [TestMethod]
    public async Task Run_Index_DefaultIterations_ReportsThreeSamples()
    {
        Assert.AreEqual(0, await _runner.RunAsync(["index", "--synthetic", "2"]));
        Assert.Contains("median of 3 runs", _output.ToString());
    }

    [TestMethod]
    public async Task Run_TrailingIterations_CaseInsensitiveSpelling_IsAcceptedForIndexAndNativeTimings()
    {
        Assert.AreEqual(0, await _runner.RunAsync(["index", "--synthetic", "2", "--ITERATIONS", "2"]));
        Assert.Contains("median of 2 runs", _output.ToString());

        _output.GetStringBuilder().Clear();
        using var missingDump = new TempFile("missing-dump-case", create: false);
        Assert.AreEqual(1, await _runner.RunAsync(["native-timings", "--dump", missingDump.Path, "--ITERATIONS", "2"]));
        Assert.Contains("Error:", _output.ToString());
        Assert.DoesNotContain("Usage:", _output.ToString());
    }

    [TestMethod]
    public async Task Run_Index_CacheDirectory_UsesEachStoredTagAndLeavesBlocksIntact()
    {
        using var directoryOwner = new TempDirectory("benchmark-index-test");
        var directory = directoryOwner.Path;

        void WriteBlock(char drive, ulong scanShape, ProducerKind producer = ProducerKind.Walk) =>
            WriteCacheBlock(directory, directory, drive, scanShape, producer);

        var expectedShape = SyntheticScanShape.Default(ProducerKind.Walk);
        WriteBlock('T', expectedShape);
        WriteBlock('U', expectedShape);

        // One block per row-shaping option the benchmark does not supply (issue #678): each must
        // be declined as an unsupported scan shape and its bytes left intact.
        var declined = new (char Drive, ulong Shape, ProducerKind Producer)[]
        {
            ('X', ScanShape.ForWalk(new DirectoryWalkOptions { PrunedDirectoryNames = ["build"] }, RootKey.FromDirectory(directory), directory), ProducerKind.Walk),
            ('Y', ScanShape.ForWalk(new DirectoryWalkOptions { PrunedDirectoryPaths = [Path.Combine(directory, "build")] }, RootKey.FromDirectory(directory), directory), ProducerKind.Walk),
            ('Z', ScanShape.ForWalk(new DirectoryWalkOptions { PrunedDirectoryAttributes = FileAttributes.Hidden }, RootKey.FromDirectory(directory), directory), ProducerKind.Walk),
            ('S', ScanShape.ForWalk(new DirectoryWalkOptions { PruneDotDirectories = true }, RootKey.FromDirectory(directory), directory), ProducerKind.Walk),
            ('N', ScanShape.ForMft(includeFreed: true), ProducerKind.Mft)
        };
        foreach (var (drive, shape, producer) in declined)
        {
            WriteBlock(drive, shape, producer);
        }

        var requests = new List<ScenarioMemoryRequest>();
        var runner = new BenchmarkRunner(_output, new FakeTimeProvider(), request =>
        {
            requests.Add(request);
            Assert.IsNotNull(request.Index);
            var blockPath = Path.Combine(request.InputPath, $"{request.Index.Drive}-0000000000000001.mlix");
            using var lockHandle = BlockOwnerLock.TryAcquire(blockPath);
            Assert.IsNotNull(lockHandle, "Parent must release block ownership before starting the memory worker.");
            return FixedMemoryAsync(request);
        });

        var originals = Directory.GetFiles(directory, "*.mlix").ToDictionary(path => path, File.ReadAllBytes);
        Assert.HasCount(2 + declined.Length, originals);
        Assert.AreEqual(1, await runner.RunAsync(["index", "--cache-directory", directory]));
        var output = _output.ToString();
        Assert.Contains("Root: T", output);
        Assert.Contains("Root: U", output);
        Assert.Contains("Rows: 2", output);
        Assert.Contains("Matches: 1", output);
        var usedNameBytes = directory.Length + "file-0000000001".Length;
        var fileBytes = new FileInfo(Path.Combine(directory, "T-0000000000000001.mlix")).Length;
        Assert.Contains(string.Create(CultureInfo.InvariantCulture,
            $"Name-pool bytes: {usedNameBytes} ({100.0 * usedNameBytes / fileBytes:F2}% of file)"), output);
        foreach (var (drive, _, _) in declined)
        {
            Assert.Contains($"{drive}-0000000000000001.mlix: unsupported scan shape", output);
        }
        foreach (var original in originals)
        {
            Assert.AreSequenceEqual(original.Value, await File.ReadAllBytesAsync(original.Key, TestContext.CancellationToken));
        }
        CollectionAssert.AreEqual(
            new (string, string, uint, uint, ulong)[]
            {
                ("T", "exact-search", new CacheTag("TEST", 'T').PackedFourCc, 'T', expectedShape),
                ("T", "substring-search", new CacheTag("TEST", 'T').PackedFourCc, 'T', expectedShape),
                ("T", "dense-substring-search", new CacheTag("TEST", 'T').PackedFourCc, 'T', expectedShape),
                ("U", "exact-search", new CacheTag("TEST", 'U').PackedFourCc, 'U', expectedShape),
                ("U", "substring-search", new CacheTag("TEST", 'U').PackedFourCc, 'U', expectedShape),
                ("U", "dense-substring-search", new CacheTag("TEST", 'U').PackedFourCc, 'U', expectedShape)
            },
            requests.Select(request => (
                request.Index!.Drive,
                request.Scenario,
                request.Index.PackedFourCc,
                request.Index.TagVersion,
                request.Index.ScanShape)).ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Run_Index_EmptyOrCorruptCache_FailsWithoutScanning(bool corrupt)
    {
        using var directoryOwner = new TempDirectory("benchmark-index-test");
        var directory = directoryOwner.Path;
        if (corrupt)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "T-0000000000000001.mlix"), "corrupt", TestContext.CancellationToken);
        }
        Assert.AreEqual(1, await _runner.RunAsync(["index", "--cache-directory", directory]));
        Assert.Contains(corrupt ? "Invalid" : "No cache blocks", _output.ToString());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Run_Index_OfflineOrLockedCache_ReportsUnavailable(bool locked)
    {
        using var directoryOwner = new TempDirectory("benchmark-index-test");
        var directory = directoryOwner.Path;
        var path = Path.Combine(directory, "T-0000000000000001.mlix");
        using (var block = TestBlocks.Create(path, slotCapacity: 8, namePoolCapacity: 4096,
            volumeSerial: 1, scanShape: SyntheticScanShape.Default(ProducerKind.Walk)))
        {
            var writer = new BlockWriter(block);
            writer.TryWriteRow(0, Path.Combine(directory, "missing-root"),
                new RowColumns(0, RowFlags.InUse | RowFlags.Directory, 0, 0, 0, 0));
            writer.Complete(new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc), null, cancellationToken: CancellationToken.None);
        }
        using var owner = locked ? BlockOwnerLock.TryAcquire(path) : null;
        Assert.AreEqual(1, await _runner.RunAsync(["index", "--cache-directory", directory]));
        Assert.Contains(locked ? "InUse" : "Offline", _output.ToString());
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public async Task Run_Index_MftCache_OpensWithJournalIsolationEnabled()
    {
        using var directoryOwner = new TempDirectory("benchmark-index-test");
        var directory = directoryOwner.Path;
        var drive = Path.GetPathRoot(directory)![0];
        using (var block = TestBlocks.Create(Path.Combine(directory, $"{drive}-0000000000000001.mlix"),
            ProducerKind.Mft, 8, 4096, volumeSerial: 1, rootRow: 5,
            scanShape: SyntheticScanShape.Default(ProducerKind.Mft)))
        {
            var writer = new BlockWriter(block);
            writer.TryWriteRow(5, "", new RowColumns(5, RowFlags.InUse | RowFlags.Directory, 0, 0, 0, 0));
            block.Header.UsnJournalIdentifier = 123;
            block.Header.UsnNextUsn = 456;
            writer.Complete(new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc), null, cancellationToken: CancellationToken.None);
        }
        Assert.AreEqual(0, await _runner.RunAsync(["index", "--cache-directory", directory]),
            _output.ToString());
        Assert.Contains("Rows: 6", _output.ToString());
        Assert.Contains("Name-pool bytes: 0 (0.00% of file)", _output.ToString());
    }

    [TestMethod]
    public async Task Run_NoVerb_ReportsUsage()
    {
        Assert.AreEqual(1, await _runner.RunAsync([]));
        Assert.Contains("Usage: Benchmark.exe <index|index-storage|index-pipeline|index-write|index-growth|index-catch-up|compare|native-timings|directory-walk|mft-enumeration>", _output.ToString());
    }

    [TestMethod]
    public async Task Run_Index_PrintsSystemInfo()
    {
        Assert.AreEqual(0, await _runner.RunAsync(["index", "--synthetic", "2"]));
        var output = _output.ToString();
        Assert.Contains("System Info", output);
        Assert.Contains("CPU:", output);
        Assert.Contains("Disk:", output);
        var informational = typeof(BenchmarkRunner).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion;
        var separator = informational.IndexOf('+', StringComparison.Ordinal);
        Assert.IsTrue(separator >= 0, "The benchmark build must carry SourceRevisionId.");
        Assert.Contains($"Commit: {informational[(separator + 1)..]}", output);
        Assert.ThrowsExactly<InvalidOperationException>(() => BenchmarkRunner.ParseBuildCommit("1.0.0"));
        Assert.ThrowsExactly<InvalidOperationException>(() => BenchmarkRunner.ParseBuildCommit("1.0.0+"));
    }

    [TestMethod]
    public async Task Run_Index_WithoutOut_WritesNoFile()
    {
        var beforeFiles = Directory.GetFiles(_directory);
        Assert.AreEqual(0, await _runner.RunAsync(["index", "--synthetic", "2"]));
        Assert.AreSequenceEqual(beforeFiles, Directory.GetFiles(_directory));
        Assert.IsFalse(_output.ToString().Contains("Report saved to", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Run_Index_Failure_WritesNoReport()
    {
        var report = Path.Combine(_directory, "report.txt");
        await File.WriteAllTextAsync(report, "keep me", TestContext.CancellationToken);
        var emptyCache = Directory.CreateDirectory(Path.Combine(_directory, "empty-cache")).FullName;
        Assert.AreEqual(1, await _runner.RunAsync(["index", "--cache-directory", emptyCache, "--out", report]));
        Assert.AreEqual("keep me", await File.ReadAllTextAsync(report, TestContext.CancellationToken));

        var failingRunner = new BenchmarkRunner(_output, new FakeTimeProvider(),
            _ => throw new InvalidOperationException("worker failed"));
        Assert.AreEqual(1, await failingRunner.RunAsync(["index", "--synthetic", "2", "--out", report]));
        Assert.Contains("worker failed", _output.ToString());
        Assert.AreEqual("keep me", await File.ReadAllTextAsync(report, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task Run_Index_WriteFailure_ReportsError()
    {
        Assert.AreEqual(1, await _runner.RunAsync(["index", "--synthetic", "2", "--out", _directory]));
        Assert.Contains("Error:", _output.ToString());
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows | OperatingSystems.Linux)]
    [TestCategory("OsSpecific")]
    public async Task Run_OutputIsBorrowedAndReportsAreRealFiles()
    {
        await using var output = new StringWriter();
        var runner = new BenchmarkRunner(output, new FakeTimeProvider());
        var path = Path.Combine(_directory, "report with spaces.txt");
        Assert.AreEqual(0, await runner.RunAsync(["index", "--synthetic", "2", "--out", path]));
        var saved = await File.ReadAllTextAsync(path, TestContext.CancellationToken);
        Assert.Contains("--- exact-search ---", saved);
        Assert.Contains("--- substring-search ---", saved);
        Assert.Contains("--- dense-substring-search ---", saved);
        Assert.AreEqual(3, Regex.Count(saved, @"(?m)^  Peak private bytes: [1-9][0-9]*\r?$"));
        Assert.AreEqual(3, Regex.Count(saved, @"(?m)^  Peak working set: [1-9][0-9]*\r?$"));
        Assert.Contains($"Commit: {BenchmarkRunner.GetBuildCommit()}", saved);
        Assert.Contains($"Report saved to {Path.GetFullPath(path)}", output.ToString());
        Assert.AreEqual(0, await runner.RunAsync(["compare", path, path, "exact-search"]));
        var changed = new Regex(@"(?m)^(  Peak private bytes: )([0-9]+)(\r?)$")
            .Replace(saved, match =>
            {
                var bytes = long.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                var grown = checked((long)decimal.Floor(bytes * 1.25m) + 1);
                return match.Groups[1].Value + grown.ToString(CultureInfo.InvariantCulture) + match.Groups[3].Value;
            }, 1);
        var grownPath = Path.Combine(_directory, "real-memory-growth.txt");
        await File.WriteAllTextAsync(grownPath, changed, TestContext.CancellationToken);
        Assert.AreEqual(1, await runner.RunAsync(["compare", path, grownPath, "exact-search"]));
        Assert.AreEqual(0, await runner.RunAsync(["compare", path, grownPath, "substring-search"]));
        await output.WriteLineAsync("still owned by caller");
        Assert.Contains("still owned by caller", output.ToString());
    }

    internal static Task<ScenarioMemoryResult> FixedMemoryAsync(ScenarioMemoryRequest request) =>
        Task.FromResult(new ScenarioMemoryResult(
            request.Scenario == "exact-search" ? 100 : 200, 300, "windows-os-peak", Environment.ProcessId));

    TempDirectory _directoryOwner = null!;
    string _directory = null!;
    StringWriter _output = null!;
    BenchmarkRunner _runner = null!;

    [TestInitialize]
    public void Initialize()
    {
        _directoryOwner = new TempDirectory("benchmark-host");
        _directory = _directoryOwner.Path;
        _output = new StringWriter();
        _runner = new BenchmarkRunner(_output, new FakeTimeProvider(), FixedMemoryAsync);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _output.Dispose();
        _directoryOwner.Dispose();
    }

    [GeneratedRegex(@"Bound: the (read \(I/O\)|parse \(CPU\)) stage dominates")]
    private static partial Regex BoundStageRegex();
}
