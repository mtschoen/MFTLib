using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Benchmark;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.BenchmarkRunnerTests;

namespace MFTLib.Tests;

// The enumeration-walk cases that install EnumerationWalkLimit's process-wide hooks.
[TestClass]
[DoNotParallelize]
[SuppressMessage("Design", "CA1001",
    Justification = "Cleanup is [TestCleanup], the MSTest-idiomatic disposal path this test project uses " +
                     "throughout rather than IDisposable on the test class itself.")]
public sealed class BenchmarkRunnerHookTests
{
    string _directory = null!;
    StringWriter _output = null!;
    BenchmarkRunner _runner = null!;
    TempDirectory _directoryOwner = null!;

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

    [TestMethod]
    public void MemoryProcess_DotnetHostPathEnvironment_SelectsThatHost()
    {
        var previous = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        var expected = Path.Combine(_directory, "dotnet host");
        try
        {
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", expected);

            var start = ScenarioMemoryProcess.CreateStartInfo(typeof(BenchmarkRunner).Assembly.Location);

            Assert.AreEqual(expected, start.FileName);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", previous);
        }
    }

    [TestMethod]
    public void MemoryProcess_NoDotnetHostPathEnvironment_UsesDotnet()
    {
        var previous = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        try
        {
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", null);

            var start = ScenarioMemoryProcess.CreateStartInfo(typeof(BenchmarkRunner).Assembly.Location);

            Assert.AreEqual("dotnet", start.FileName);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", previous);
        }
    }

    [TestMethod]
    [DataRow(1, 0, 3)]
    [DataRow(10, 2, 4)]
    public async Task Run_EnumerationWalk_ReportsBothModesAndDeletesGeneratedTree(int directories,
        int filesPerDirectory, int iterations)
    {
        var clock = new FakeTimeProvider();
        var visits = new ConcurrentDictionary<string, int>();
        EnumerationWalkLimit.Hooks._directoryEntered = (_, path, _) =>
        {
            visits.AddOrUpdate(path, 1, (_, count) => count + 1);
            clock.Advance(TimeSpan.FromMilliseconds(1));
        };
        try
        {
            var reportPath = Path.Combine(_directory, "walk report.txt");
            await using var output = new StringWriter();
            var runner = new BenchmarkRunner(output, clock, FixedMemoryAsync);
            Assert.AreEqual(0, await runner.RunAsync(["ENUMERATION-WALK",
                "--directories", directories.ToString(CultureInfo.InvariantCulture),
                "--files-per-directory", filesPerDirectory.ToString(CultureInfo.InvariantCulture),
                "--iterations", iterations.ToString(CultureInfo.InvariantCulture), "--out", reportPath]),
                output.ToString());

            var report = await File.ReadAllTextAsync(reportPath, TestContext.CancellationToken);
            Assert.StartsWith(report, output.ToString());
            Assert.Contains($"Directories: {directories} (including root)", report);
            Assert.Contains($"Files: {directories * filesPerDirectory}", report);
            Assert.Contains($"median of {iterations} runs", report);
            Assert.Contains("--- enumeration-walk-sequential ---", report);
            Assert.Contains("--- enumeration-walk-parallel ---", report);
            Assert.Contains(string.Create(CultureInfo.InvariantCulture,
                $"Median: {directories:F3} ms; Rows: {directories * (filesPerDirectory + 1)}"), report);
            Assert.Contains("Speedup (sequential / parallel): 1.000x", report);
            Assert.Contains("warm filesystem cache", report);
            Assert.AreEqual(2, Regex.Count(report, @"(?m)^  Peak private bytes: 200\r?$"));
            Assert.AreEqual(2, Regex.Count(report, @"(?m)^  Peak working set: 300\r?$"));
            Assert.Contains($"Commit: {BenchmarkRunner.GetBuildCommit()}", report);
            Assert.HasCount(directories, visits);
            foreach (var (path, count) in visits)
            {
                Assert.AreEqual(2 * (iterations + 1), count, "Both modes warm up and repeat the whole walk.");
                Assert.IsFalse(Directory.Exists(path), "Generated directories are removed after measurement.");
            }
            foreach (var mode in new[] { "sequential", "parallel" })
            {
                Assert.AreEqual(0, await runner.RunAsync(["compare", reportPath, reportPath,
                    $"enumeration-walk-{mode}"]));
            }
        }
        finally
        {
            EnumerationWalkLimit.Hooks.ResetToDefaults();
        }
    }

    [TestMethod]
    public async Task Run_EnumerationWalk_UsesBaseOnlyThenDefaultSharedWorkers()
    {
        if (Environment.ProcessorCount < 2)
        {
            Assert.Inconclusive("Additional enumeration workers require at least two processors.");
        }

        // Two warm-ups, then pairs that alternate their order. Every root starts a new walk;
        // producer drain guarantees its children finish before the next root is entered.
        bool[] sequential = [true, false, true, false, false, true];
        string? root = null;
        var walks = new List<WalkReads>();
        EnumerationWalkLimit.Hooks._directoryEntered = (_, path, _) =>
        {
            WalkReads current;
            lock (walks)
            {
                root ??= path;
                if (path == root)
                {
                    walks.Add(new WalkReads());
                }
                current = walks[^1];
            }

            var childOrder = current.Enter(child: path != root);
            // A parallel walk's first child read waits for a second, so overlap is observed, not raced.
            if (childOrder == 1 && !sequential[walks.Count - 1])
            {
                TestGate.WaitSynchronously(current.SecondChildEntered, TestContext.CancellationToken);
            }
        };
        EnumerationWalkLimit.Hooks._directoryExited = (_, _) =>
        {
            lock (walks)
            {
                walks[^1].Exit();
            }
        };
        try
        {
            Assert.AreEqual(0, await _runner.RunAsync(["enumeration-walk", "--directories", "9",
                "--files-per-directory", "0", "--iterations", "2"]), _output.ToString());
            Assert.HasCount(sequential.Length, walks);
            for (var walk = 0; walk < sequential.Length; walk++)
            {
                if (sequential[walk])
                {
                    Assert.AreEqual(1, walks[walk].Peak, "Sequential reads use only the base permit, one at a time.");
                }
                else
                {
                    Assert.IsGreaterThan(1, walks[walk].Peak, "Parallel reads use additional shared-budget readers.");
                }
            }
        }
        finally
        {
            EnumerationWalkLimit.Hooks.ResetToDefaults();
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task Run_EnumerationWalk_IncompleteWalk_ReportsFailureAndCleansUp(
        bool throwBeforeReading, bool throwDuringMemory)
    {
        var visits = new ConcurrentBag<string>();
        EnumerationWalkLimit.Hooks._directoryEntered = (_, path, _) =>
        {
            visits.Add(path);
            if (throwBeforeReading)
            {
                throw new IOException("injected read failure");
            }
            if (!throwDuringMemory)
            {
                Directory.Delete(path, recursive: true);
            }
        };
        try
        {
            var report = Path.Combine(_directory, "report.txt");
            await File.WriteAllTextAsync(report, "keep me", TestContext.CancellationToken);
            var runner = throwDuringMemory
                ? new BenchmarkRunner(_output, new FakeTimeProvider(),
                    _ => throw new InvalidOperationException("injected memory failure"))
                : _runner;
            Assert.AreEqual(1, await runner.RunAsync(["enumeration-walk", "--directories", "2", "--out", report]));
            Assert.Contains("Error:", _output.ToString());
            var expectedMessage = throwBeforeReading
                ? "injected read failure"
                : throwDuringMemory ? "injected memory failure" : "Incomplete enumeration:";
            Assert.Contains(expectedMessage, _output.ToString());
            Assert.AreEqual("keep me", await File.ReadAllTextAsync(report, TestContext.CancellationToken));
            Assert.IsNotEmpty(visits);
            foreach (var path in visits)
            {
                Assert.IsFalse(Directory.Exists(path));
            }
        }
        finally
        {
            EnumerationWalkLimit.Hooks.ResetToDefaults();
        }
    }

    /// <summary>Concurrent directory reads observed for one walk.</summary>
    sealed class WalkReads
    {
        readonly TaskCompletionSource _secondChildEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _active;
        int _peak;
        int _children;

        internal Task SecondChildEntered => _secondChildEntered.Task;
        internal int Peak => Volatile.Read(ref _peak);

        /// <summary>Counts a read as active and returns its order among child reads, or zero for the root.</summary>
        internal int Enter(bool child)
        {
            var active = Interlocked.Increment(ref _active);
            var peak = Volatile.Read(ref _peak);
            while (active > peak && Interlocked.CompareExchange(ref _peak, active, peak) != peak)
            {
                peak = Volatile.Read(ref _peak);
            }

            if (!child)
            {
                return 0;
            }

            var order = Interlocked.Increment(ref _children);
            if (order == 2)
            {
                _secondChildEntered.TrySetResult();
            }

            return order;
        }

        internal void Exit() => Interlocked.Decrement(ref _active);
    }

    public TestContext TestContext { get; set; } = null!;
}
