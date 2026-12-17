using System.Runtime.InteropServices;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
[DoNotParallelize]
public class ElevatedEntryPointTests
{
    static readonly TempDirectory InvalidDiagnosticsOwner = new("Invalid diagnostics", create: false);
    static readonly TempDirectory ClientDiagnosticsOwner = new("Client diagnostics", create: false);
    static string InvalidDiagnosticsDirectory => InvalidDiagnosticsOwner.Path;
    static string ClientLogPath => Path.Combine(ClientDiagnosticsOwner.Path, "broker-diagnostics.ui.log");
    static readonly string[] BrokerArgs = ["--broker", "--pipe", "mftlib-pipe-123"];
    static readonly string[] LeadingExecutablePathArgs = [@"C:\apps\SomeApp.exe", "--broker", "--pipe", "p"];
    static readonly string[] ScanOnlyArgs = ["--scan-only"];
    static readonly string[] BrokerWithDiagLogArgs =
        ["--broker", "--pipe", "p", "--diag", "--diag-log", ClientLogPath];
    static readonly string[] BrokerWithDiagIncludeSelfArgs =
        ["--broker", "--pipe", "p", "--diag", "--diag-log", ClientLogPath, "--diag-include-self"];
    static readonly string[] DiagLogWithoutDiagArgs =
        ["--broker", "--pipe", "p", "--diag-log", @"C:\client-app\broker-diagnostics.ui.log"];
    static readonly string[] PipeFlagWithNoValueArgs = ["--broker", "--pipe"];
    static readonly string[] NoPipeFlagArgs = ["--broker"];

    [ClassCleanup]
    public static void CleanupDirectories()
    {
        try
        {
            InvalidDiagnosticsOwner.Dispose();
        }
        finally
        {
            ClientDiagnosticsOwner.Dispose();
        }
    }

    [TestMethod]
    public void RunBrokerIfRequested_BrokerMode_RoutesPipeName_AndReturnsTrue()
    {
        var runner = new RecordingRunner();

        var handled = ElevatedEntryPoint.RunBrokerIfRequested(BrokerArgs, runner.RunBroker, runner.RecordExit);

        Assert.IsTrue(handled);
        Assert.AreEqual(1, runner.BrokerCalls);
        Assert.AreEqual("mftlib-pipe-123", runner.BrokerPipe);
        Assert.IsEmpty(runner.ExitCodes);
    }

    [TestMethod]
    public void RunBrokerIfRequested_IgnoresLeadingExecutablePath()
    {
        // A caller might pass Environment.GetCommandLineArgs(), whose first element
        // is the executable path. The dispatch must scan past it to find the mode flag.
        var runner = new RecordingRunner();

        var handled = ElevatedEntryPoint.RunBrokerIfRequested(LeadingExecutablePathArgs, runner.RunBroker, runner.RecordExit);

        Assert.IsTrue(handled);
        Assert.AreEqual("p", runner.BrokerPipe);
    }

    [TestMethod]
    public void RunBrokerIfRequested_UnknownArgs_ReturnsFalse_AndInvokesNothing()
    {
        var runner = new RecordingRunner();

        Assert.IsFalse(ElevatedEntryPoint.RunBrokerIfRequested(ScanOnlyArgs, runner.RunBroker, runner.RecordExit));
        Assert.IsFalse(ElevatedEntryPoint.RunBrokerIfRequested([], runner.RunBroker, runner.RecordExit));
        Assert.AreEqual(0, runner.TotalCalls);
    }

    [TestMethod]
    public void RunBrokerIfRequested_WithoutARunner_NormalLaunch_ReturnsFalseWithoutStartingABroker()
    {
        // The public overload runs the production runner, which exits the process, so only a
        // launch that carries no mode flag can be exercised here.
        Assert.IsFalse(ElevatedEntryPoint.RunBrokerIfRequested(ScanOnlyArgs));
        Assert.IsFalse(ElevatedEntryPoint.RunBrokerIfRequested([]));
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await BrokerDiagnosticsTestSupport.DrainAsync();
        BrokerDiagnostics.Dependencies.ResetToDefaults();
    }

    [TestMethod]
    [DynamicData(nameof(ClientDiagnosticsPathKinds))]
    public async Task RunBrokerIfRequested_BrokerModeWithDiagFlag_EnablesDiagnostics(bool extendedLength, string directoryName)
    {
        var runner = new RecordingRunner();
        using var directoryOwner = new TempDirectory("Elevated child diagnostics");
        var temporaryDirectory = directoryOwner.Path;
        var cleanupDirectory = extendedLength ? @"\\?\" + temporaryDirectory : temporaryDirectory;
        var clientDirectory = Path.Combine(cleanupDirectory, directoryName);
        try
        {
            Directory.CreateDirectory(clientDirectory);
            BrokerDiagnostics.Enable("Client-2_test", clientDirectory);
            var suppliedPath = BrokerDiagnostics.LogPath;
            BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "client-enabled-check");
            await BrokerDiagnostics.FlushAsync(CancellationToken.None);
            BrokerDiagnostics.Dependencies.ResetToDefaults();
            var handled = ElevatedEntryPoint.RunBrokerIfRequested(
                ["--broker", "--pipe", "p", "--diag", "--diag-log", suppliedPath], runner.RunBroker, runner.RecordExit);

            Assert.IsTrue(handled);
            Assert.AreEqual(1, runner.BrokerCalls);
            Assert.IsEmpty(runner.ExitCodes);
            var brokerPath = Path.Combine(clientDirectory, "broker-diagnostics.broker.log");
            Assert.AreEqual(brokerPath, BrokerDiagnostics.LogPath,
                "The child must configure the supplied directory before any diagnostics write.");
            Assert.AreEqual(suppliedPath, BrokerDiagnostics.ClientLogPath);
            BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "diag-enabled-check");
            await BrokerDiagnostics.FlushAsync(CancellationToken.None);
            if (OperatingSystem.IsWindows())
            {
                Assert.ThrowsExactly<IOException>(() => File.Move(brokerPath, brokerPath + ".moved"),
                    "The active broker log must remain owned by its original handle.");
            }
            BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "second-broker-record");
            await BrokerDiagnosticsTestSupport.DrainAsync();
            File.Move(brokerPath, brokerPath + ".moved");
            File.Move(brokerPath + ".moved", brokerPath);
            var artifact = await File.ReadAllTextAsync(brokerPath, TestContext.CancellationToken);
            Assert.Contains("[broker:", artifact);
            Assert.IsFalse(artifact.Contains("client-enabled-check", StringComparison.Ordinal));
            Assert.Contains("client-enabled-check", await File.ReadAllTextAsync(suppliedPath, TestContext.CancellationToken));
            Assert.Contains("diag-enabled-check", artifact);
            Assert.Contains("second-broker-record", artifact);
        }
        finally
        {
            try
            {
                try
                {
                    await BrokerDiagnosticsTestSupport.DrainAsync();
                }
                finally
                {
                    BrokerDiagnostics.Dependencies.ResetToDefaults();
                }
            }
            finally
            {
                if (extendedLength && directoryName.Length != 0 && Directory.Exists(clientDirectory))
                {
                    // The child must be addressed through its extended path (NUL, CON, and similar names).
                    Directory.Delete(clientDirectory, recursive: true);
                }
            }
        }
    }

    public static IEnumerable<object[]> ClientDiagnosticsPathKinds()
    {
        yield return [false, ""];
        if (OperatingSystem.IsWindows())
        {
            yield return [true, ""];
            foreach (var directoryName in new[] { "NUL", "CON", "COM1", "NUL.txt", "LPT\u00b9" })
            {
                yield return [true, directoryName];
            }
        }
    }

    [TestMethod]
    [DynamicData(nameof(InvalidDiagnosticsArguments))]
    public void RunBrokerIfRequested_InvalidDiagnosticsPath_HandlesModeWithoutRunningBroker(string[] arguments)
    {
        var runner = new RecordingRunner();
        Directory.CreateDirectory(Path.Combine(InvalidDiagnosticsDirectory, BrokerDiagnostics.LogFileName));
        Assert.IsTrue(ElevatedEntryPoint.RunBrokerIfRequested(arguments, runner.RunBroker, runner.RecordExit));
        Assert.AreEqual(0, runner.TotalCalls);
        Assert.AreSequenceEqual([1], runner.ExitCodes);
    }

    public static IEnumerable<object[]> InvalidDiagnosticsArguments()
    {
        yield return [new[] { "--broker", "--diag" }];
        yield return [new[] { "--broker", "--diag", "--diag-log" }];
        string[] paths = ["", " ", "relative/broker-diagnostics.ui.log", "--diag-include-self",
            Path.Combine(Path.GetTempPath(), "bad\0path"), Path.GetPathRoot(Path.GetTempPath())!, Path.GetTempPath(),
            Path.TrimEndingDirectorySeparator(InvalidDiagnosticsDirectory),
            Path.Combine(InvalidDiagnosticsDirectory, BrokerDiagnostics.LogFileName),
            Path.Combine(InvalidDiagnosticsDirectory, "."),
            Path.Combine(InvalidDiagnosticsDirectory, ".."),
            Path.Combine(InvalidDiagnosticsDirectory, "wrong-name.log"),
            Path.Combine(InvalidDiagnosticsDirectory, "broker-diagnostics.log"),
            Path.Combine(InvalidDiagnosticsDirectory, "broker-diagnostics..log"),
            Path.Combine(InvalidDiagnosticsDirectory, "broker-diagnostics.ui.role.log"),
            Path.Combine(InvalidDiagnosticsDirectory, "broker-diagnostics.ui role.log"),
            Path.Combine(InvalidDiagnosticsDirectory, "broker-diagnostics.ui!.log"),
            Path.Combine(InvalidDiagnosticsDirectory, "broker-diagnostics.ui.LOG"),
            Path.Combine(InvalidDiagnosticsDirectory, ".", BrokerDiagnostics.LogFileName),
            Path.Combine(InvalidDiagnosticsDirectory, "..", BrokerDiagnostics.LogFileName)];
        foreach (var path in paths)
        {
            yield return [new[] { "--broker", "--diag", "--diag-log", path }];
        }

        if (OperatingSystem.IsWindows())
        {
            var extendedDirectory = @"\\?\" + InvalidDiagnosticsDirectory;
            yield return [new[] { "--broker", "--diag", "--diag-log",
                Path.Combine(extendedDirectory, "..", BrokerDiagnostics.LogFileName) }];
            yield return [new[] { "--broker", "--diag", "--diag-log",
                Path.Combine(extendedDirectory, "bad?directory", BrokerDiagnostics.LogFileName) }];
            yield return [new[] { "--broker", "--diag", "--diag-log", Path.Combine(InvalidDiagnosticsDirectory, new string('a', 40000), BrokerDiagnostics.LogFileName) }];
            foreach (var reservedName in new[] { "NUL", "CON", "COM1", "NUL.txt", "PRN", "AUX", "LPT9", "COM3", "con", "Aux.txt", "COM\u00b9", "COM\u00b2", "COM\u00b3", "LPT\u00b3", "CONIN$", "CONOUT$", "CONOUT$.txt" })
            {
                yield return [new[] { "--broker", "--diag", "--diag-log", Path.Combine(InvalidDiagnosticsDirectory, reservedName, BrokerDiagnostics.LogFileName) }];
            }

            foreach (var root in new[]
                     {
                         @"\\.\NUL", @"\\.\CON", @"\\.\pipe\x", @"\\.\PhysicalDrive0",
                         @"\\.\GLOBALROOT\Device\HarddiskVolume1", @"\\server\share", @"\\?\UNC\server\share",
                         @"\\?\GLOBALROOT\Device\HarddiskVolume1", @"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}",
                         @"\??\C:", "//./NUL", "//server/share", "//?/UNC/server/share", "//?/C:"
                     })
            {
                yield return [new[] { "--broker", "--diag", "--diag-log", root + @"\" + BrokerDiagnostics.LogFileName }];
            }

            yield return [new[] { "--broker", "--diag", "--diag-log", "C:relative.log" }];
            yield return [new[] { "--broker", "--diag", "--diag-log", Path.Combine(Path.GetTempPath(), "bad|name.log") }];
            yield return [new[] { "--broker", "--diag", "--diag-log", Path.Combine(Path.GetTempPath(), "bad?directory", "broker-diagnostics.ui.log") }];
        }
    }

    [TestMethod]
    [DataRow("COM10")]
    [DataRow("CONIN")]
    [DataRow("COMX")]
    [DataRow("LPT")]
    [DataRow("CONOUT$$")]
    public void RunBrokerIfRequested_DirectoryNamedLikeButNotAReservedDeviceName_IsAccepted(string directoryName)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Reserved device names are a Windows rule.");
        }

        var runner = new RecordingRunner();
        var path = Path.Combine(InvalidDiagnosticsDirectory, directoryName, BrokerDiagnostics.LogFileName);

        var handled = ElevatedEntryPoint.RunBrokerIfRequested(
            ["--broker", "--pipe", "p", "--diag", "--diag-log", path], runner.RunBroker, runner.RecordExit);

        Assert.IsTrue(handled);
        Assert.AreEqual(1, runner.BrokerCalls);
        Assert.IsEmpty(runner.ExitCodes);
    }

    [TestMethod]
    [DataRow(@"C:\logs\x.log", true, true)]
    [DataRow(@"c:\logs\x.log", true, true)]
    [DataRow(@"\\?\C:\logs\x.log", true, true)]
    [DataRow(@"\\?\z:\logs\x.log", true, true)]
    [DataRow("C:/logs/x.log", true, false)]
    [DataRow(@"\\?\C:/logs/x.log", true, false)]
    [DataRow("C:logs/x.log", true, false)]
    [DataRow(@"\\.\NUL\x.log", true, false)]
    [DataRow(@"\\.\pipe\x.log", true, false)]
    [DataRow(@"\\.\PhysicalDrive0\x.log", true, false)]
    [DataRow(@"\\.\GLOBALROOT\Device\HarddiskVolume1\x.log", true, false)]
    [DataRow(@"\\server\share\x.log", true, false)]
    [DataRow(@"\\?\UNC\server\share\x.log", true, false)]
    [DataRow(@"\\?\GLOBALROOT\Device\x.log", true, false)]
    [DataRow(@"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\x.log", true, false)]
    [DataRow(@"\??\C:\x.log", true, false)]
    [DataRow("//./NUL/x.log", true, false)]
    [DataRow("//server/share/x.log", true, false)]
    [DataRow("//?/C:/x.log", true, false)]
    [DataRow(@"1:\x.log", true, false)]
    [DataRow(@"C:", true, false)]
    [DataRow(@"\\server\share\x.log", false, true)]
    public void HasAcceptedRoot_AppliesTheWindowsDriveLetterRuleOnlyOnWindows(string path, bool windows, bool expected)
    {
        Assert.AreEqual(expected, ElevatedEntryPoint.HasAcceptedRoot(path, windows));
    }

    [TestMethod]
    public void RunBrokerIfRequested_BrokerModeWithDiagLog_ForwardsClientLogPathToDiagnostics()
    {
        var runner = new RecordingRunner();

        var handled = ElevatedEntryPoint.RunBrokerIfRequested(BrokerWithDiagLogArgs, runner.RunBroker, runner.RecordExit);

        Assert.IsTrue(handled);
        Assert.AreEqual(ClientLogPath, BrokerDiagnostics.ClientLogPath);
        Assert.IsFalse(BrokerDiagnostics.IncludeSelfEntries);
    }

    [TestMethod]
    public void RunBrokerIfRequested_BrokerModeWithDiagIncludeSelf_SetsIncludeSelfEntries()
    {
        var runner = new RecordingRunner();

        var handled = ElevatedEntryPoint.RunBrokerIfRequested(BrokerWithDiagIncludeSelfArgs, runner.RunBroker, runner.RecordExit);

        Assert.IsTrue(handled);
        Assert.IsTrue(BrokerDiagnostics.IncludeSelfEntries);
    }

    [TestMethod]
    [DynamicData(nameof(OccupiedDiagnosticsTargets))]
    public async Task RunBrokerIfRequested_OccupiedBrokerLog_IsNotWritten_Issue780(string kind)
    {
        using var directoryOwner = new TempDirectory("BrokerDiagOccupied");
        var directory = directoryOwner.Path;
        var target = Path.Combine(directory, "target.txt");
        var logPath = Path.Combine(directory, "broker-diagnostics.broker.log");
        const string sentinel = "original target bytes";
        var targetExists = kind != "dangling-symbolic-link";
        try
        {
            if (targetExists)
            {
                await File.WriteAllTextAsync(target, sentinel, TestContext.CancellationToken);
            }
            PlaceOccupiedDiagnosticsTarget(kind, logPath, target);
            var runner = new RecordingRunner();
            Assert.IsTrue(ElevatedEntryPoint.RunBrokerIfRequested(
                ["--broker", "--pipe", "p", "--diag", "--diag-log",
                    Path.Combine(directory, "broker-diagnostics.ui.log")], runner.RunBroker, runner.RecordExit));
            Assert.AreEqual(1, runner.BrokerCalls);
            Assert.IsEmpty(runner.ExitCodes);

            BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "must-not-reach-target");
            BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "second-refused-record");
            await BrokerDiagnostics.FlushAsync(CancellationToken.None)
                .WaitAsync(TestContext.CancellationToken);

            Assert.AreEqual(targetExists, File.Exists(target));
            if (targetExists)
            {
                Assert.AreEqual(sentinel, await File.ReadAllTextAsync(target, TestContext.CancellationToken));
                Assert.AreEqual(sentinel, await File.ReadAllTextAsync(logPath, TestContext.CancellationToken));
            }
        }
        finally
        {
            await BrokerDiagnosticsTestSupport.DrainAsync();
            BrokerDiagnostics.Dependencies.ResetToDefaults();
        }
    }

    public static IEnumerable<object[]> OccupiedDiagnosticsTargets()
    {
        yield return ["regular-file"];
        if (OperatingSystem.IsWindows())
        {
            yield return ["hardlink"];
        }
        else
        {
            yield return ["symbolic-link"];
            yield return ["dangling-symbolic-link"];
        }
    }

    static void PlaceOccupiedDiagnosticsTarget(string kind, string logPath, string target)
    {
        switch (kind)
        {
            case "regular-file":
                File.Copy(target, logPath);
                break;
            case "hardlink":
                if (!CreateHardLink(logPath, target, IntPtr.Zero))
                {
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                }
                break;
            case "symbolic-link":
            case "dangling-symbolic-link":
                File.CreateSymbolicLink(logPath, target);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RunBrokerIfRequested_DiagLogWithoutDiag_LeavesClientLogPathNull(bool environmentOptIn)
    {
        var previous = Environment.GetEnvironmentVariable("MFTLIB_BROKER_DIAG");
        try
        {
            Environment.SetEnvironmentVariable("MFTLIB_BROKER_DIAG", environmentOptIn ? "1" : null);
            var runner = new RecordingRunner();
            Assert.IsTrue(ElevatedEntryPoint.RunBrokerIfRequested(DiagLogWithoutDiagArgs, runner.RunBroker, runner.RecordExit));
            Assert.AreEqual(1, runner.BrokerCalls);
            Assert.IsNull(BrokerDiagnostics.ClientLogPath);
            Assert.IsFalse(BrokerDiagnostics.Enabled,
                "Inherited environment opt-in must not select the ordinary append sink in a broker child.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MFTLIB_BROKER_DIAG", previous);
        }
    }

    [TestMethod]
    public void RunBrokerIfRequested_BrokerMode_PipeFlagWithNoValue_PipeNameIsNull()
    {
        var runner = new RecordingRunner();

        var handled = ElevatedEntryPoint.RunBrokerIfRequested(PipeFlagWithNoValueArgs, runner.RunBroker, runner.RecordExit);

        Assert.IsTrue(handled);
        Assert.IsNull(runner.BrokerPipe);
    }

    [TestMethod]
    public void RunBrokerIfRequested_BrokerMode_NoPipeFlagAtAll_PipeNameIsNull()
    {
        var runner = new RecordingRunner();

        var handled = ElevatedEntryPoint.RunBrokerIfRequested(NoPipeFlagArgs, runner.RunBroker, runner.RecordExit);

        Assert.IsTrue(handled);
        Assert.IsNull(runner.BrokerPipe);
    }

    // Records which runner method was invoked and with what arguments, so the
    // dispatch can be tested without spawning a real elevated process, pipe, or scan.
    sealed class RecordingRunner
    {
        public List<int> ExitCodes { get; } = [];
        public void RecordExit(int code) => ExitCodes.Add(code);

        public int BrokerCalls { get; private set; }
        public string? BrokerPipe { get; private set; }

        public int TotalCalls => BrokerCalls;

        public void RunBroker(string? controlPipeName)
        {
            BrokerCalls++;
            BrokerPipe = controlPipeName;
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
