using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SampleProgram.Direct;
using DirectHost = SampleProgram.Direct.SampleHost;

namespace MFTLib.Tests;

// What a double-clicked sample does with no arguments: the Direct usage and the window hold shared by both samples,
// and the output.log notice of an elevated relaunch. The consoles are seams; nothing here touches a real window.
[TestClass]
[DoNotParallelize]
public class SampleHostFirstRunTests
{
    string? _previousUnattended;

    [TestInitialize]
    public void SetUp()
    {
        _previousUnattended = Environment.GetEnvironmentVariable(DirectHost.UnattendedVariableName);
        Environment.SetEnvironmentVariable(DirectHost.UnattendedVariableName, null);
    }

    [TestCleanup]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable(DirectHost.UnattendedVariableName, _previousUnattended);
    }

    [TestMethod]
    public void RunAndPause_DirectWithNoArguments_PrintsUsageThenHoldsTheWindow()
    {
        using var output = new StringWriter();
        using var input = new StringReader("xy");
        using var directoryOwner = new TempDirectory("sample-first-run");
        var directory = directoryOwner.Path;
        var host = new DirectHost(output, input, directory, new FakeTimeProvider());

        var result = host.RunAndPause([], ownsWindow: true);

        Assert.AreEqual(2, result);
        var report = output.ToString();
        var usage = report.IndexOf("Usage:", StringComparison.Ordinal);
        var prompt = report.IndexOf(DirectHost.PausePrompt, StringComparison.Ordinal);
        Assert.IsTrue(usage >= 0 && usage < prompt, report);
        Assert.IsTrue(report.TrimEnd().EndsWith(DirectHost.PausePrompt, StringComparison.Ordinal), "The prompt is the last line before the key read.");
        Assert.AreEqual('y', (char)input.Read(), "Exactly one key was consumed.");
    }

    [TestMethod]
    public void RunAndPause_AShellOwnedConsole_DoesNotWait()
    {
        using var output = new StringWriter();
        using var directoryOwner = new TempDirectory("sample-first-run");
        var directory = directoryOwner.Path;
        var host = new DirectHost(output, new FailingReader("A shell run must not wait for a key."), directory, new FakeTimeProvider());

        Assert.AreEqual(2, host.RunAndPause([], ownsWindow: false));
        Assert.IsFalse(output.ToString().Contains(DirectHost.PausePrompt, StringComparison.Ordinal));
    }

    [TestMethod]
    public void RunAndPause_Unattended_DoesNotWaitEvenOnAnOwnedWindow()
    {
        Environment.SetEnvironmentVariable(DirectHost.UnattendedVariableName, "1");
        using var directoryOwner = new TempDirectory("sample-first-run");
        var directory = directoryOwner.Path;
        using var output = new StringWriter();
        using var input = new StringReader("x");
        var host = new DirectHost(output, input, directory, new FakeTimeProvider());
        Assert.AreEqual(2, host.RunAndPause([], ownsWindow: true));
        Assert.AreEqual('x', (char)input.Read());
        Assert.IsFalse(output.ToString().Contains(DirectHost.PausePrompt, StringComparison.Ordinal));
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public void RunAndPause_ParseErrorAndSuccess_BothHoldTheWindowSoTheyReadAlike()
    {
        using var directoryOwner = new TempDirectory("sample-first-run");
        var directory = directoryOwner.Path;
        var dumpFile = MftDumpFixture.WriteFile(directory, MftDumpFixture.Standard());
        foreach (var (arguments, expectedExit) in new[]
                 {
                     (new[] { "no-such-verb" }, 2),
                     (["search", "D", "--source", "dump", "--dump-file", dumpFile, "--name", "notes"], 0)
                 })
        {
            using var output = new StringWriter();
            using var input = new StringReader("xy");
            var host = new DirectHost(output, input, directory, new FakeTimeProvider());

            Assert.AreEqual(expectedExit, host.RunAndPause(arguments, ownsWindow: true), output.ToString());

            Assert.EndsWith(DirectHost.PausePrompt, output.ToString().TrimEnd(), string.Join(' ', arguments));
            Assert.AreEqual('y', (char)input.Read(), $"{string.Join(' ', arguments)}: one key was consumed.");
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Run_ElevatedRelaunchTookOver_NamesTheOutputLogOnTheUnelevatedConsole(bool childSucceeded)
    {
        string[] arguments = ["scan", "C"];
        using var output = new StringWriter();
        using var directoryOwner = new TempDirectory("sample-first-run");
        var directory = directoryOwner.Path;
        IReadOnlyList<string>? relaunchedWith = null;
        var elevationTimeout = TimeSpan.Zero;
        var host = new DirectHost(output, TextReader.Null, directory, new FakeTimeProvider())
        {
            _isElevated = () => false,
            _canSelfElevate = () => true,
            _tryRunElevated = (relaunchArguments, timeout) =>
            {
                relaunchedWith = relaunchArguments;
                elevationTimeout = timeout;
                return childSucceeded;
            }
        };
        DirectNoticeSupport.AcknowledgeDeliberately(host);

        var result = host.RunWithElevation(arguments, ElevationNeed.SelfElevate, () => host.Run(arguments));

        Assert.AreEqual(childSucceeded ? 0 : 1, result);
        Assert.AreSequenceEqual(arguments, [.. relaunchedWith!]);
        Assert.AreEqual(Timeout.InfiniteTimeSpan, elevationTimeout);
        var report = output.ToString();
        Assert.Contains($"The elevated run writes its output to {Path.Combine(directory, "output.log")}", report);
        if (!childSucceeded)
        {
            Assert.Contains("THE ELEVATED RUN DID NOT COMPLETE SUCCESSFULLY", report);
            Assert.Contains("output.log", report);
            Assert.IsFalse(report.Contains("AUTOMATIC ELEVATION FAILED", StringComparison.Ordinal), report);
            Assert.IsFalse(report.Contains("requires Administrative privileges", StringComparison.Ordinal), report);
        }
    }

    [TestMethod]
    public void Run_NoElevatedRunIsAttempted_DoesNotNameAnOutputLogNothingWrites()
    {
        using var output = new StringWriter();
        using var directoryOwner = new TempDirectory("sample-first-run");
        var directory = directoryOwner.Path;
        var host = new DirectHost(output, TextReader.Null, directory, new FakeTimeProvider())
        {
            _isElevated = () => false,
            _canSelfElevate = () => false,
            _tryRunElevated = (_, _) => throw new AssertFailedException("No elevated run starts when the process cannot self-elevate.")
        };

        var result = host.RunWithElevation(["scan", "C"], ElevationNeed.SelfElevate, () => host.Run(["scan", "C"]));

        Assert.AreEqual(1, result);
        Assert.IsFalse(output.ToString().Contains("output.log", StringComparison.Ordinal));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public void RunAndPause_TheElevatedChildWritingToOutputLog_DoesNotHoldItsOwnWindow()
    {
        using var output = new StringWriter();
        using var directoryOwner = new TempDirectory("sample-log");
        var directory = directoryOwner.Path;
        var host = new DirectHost(output, new FailingReader("The elevated child's window closes at once; the parent holds its own."), directory, new FakeTimeProvider())
        {
            _isElevated = () => true
        };

        // A drive letter no volume uses: the elevated local scan fails at the open, and the failure goes to the log.
        var result = host.RunAndPause(["scan", UnusedDriveLetter()], ownsWindow: true);

        Assert.AreEqual(1, result);
        Assert.Contains("Error: ", File.ReadAllText(host.OutputLogPath));
        Assert.AreEqual(string.Empty, output.ToString());
        // The file is closed when the elevated operation returns.
        using (File.Open(host.OutputLogPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    static string UnusedDriveLetter() =>
        char.ToString(Enumerable.Range('Q', 'Z' - 'Q' + 1).Select(letter => (char)letter)
            .First(letter => !Directory.Exists($"{letter}:\\")));

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public void RunAndPause_UnwritableLogDirectory_PropagatesToFailureBoundaryAndLeavesWriterAvailable()
    {
        using var output = new StringWriter();
        using var directoryOwner = new TempDirectory("sample-unwritable");
        var tempDir = directoryOwner.Path;
        var filePath = Path.Combine(tempDir, "not-a-directory");
        File.WriteAllText(filePath, "blocker");
        var host = new DirectHost(output, TextReader.Null, filePath, new FakeTimeProvider()) { _isElevated = () => true };

        var exitCode = host.RunAndPause(["scan", "C"], ownsWindow: true);

        Assert.AreEqual(1, exitCode);
        Assert.Contains("Error: ", output.ToString());
    }
}
