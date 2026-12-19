using System.Diagnostics;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     Runs the NativeParseDemo program, which consumes the native whole-result parse through mft_api.h alone,
///     and checks what it prints against the managed whole-result parse of the same dump.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class NativeParseDemoTests : IDisposable
{
    const int ShownRecords = 5;
    static readonly string DemoPath = Path.Combine(AppContext.BaseDirectory,
        OperatingSystem.IsWindows() ? "NativeParseDemo.exe" : "NativeParseDemo");

    TempDirectory _tempDirectory = null!;

    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void Initialize()
    {
        _tempDirectory = new TempDirectory("mftlib-native-demo-caf\u00E9");
    }

    public void Dispose()
    {
        NativeTestHooks.NativeResetTestState();
        _tempDirectory.Dispose();
    }

    [TestMethod]
    [TestCategory("Smoke")]
    [TestCategory("DumpFile")]
    public async Task Run_FixtureDump_PrintsTheCountsAndNamesTheManagedParseReturns()
    {
        const string fileName = "fixture.mft";
        var path = Path.Combine(_tempDirectory.Path, fileName);
        MftFixture.Generate(path);
        var expected = new List<string>();
        using (var input = MftDumpInput.Open(path))
        using (var result = input.Parse())
        {
            expected.Add($"total={result.TotalRecords} used={result.UsedRecords}");
            var shown = result.ReadBatches(ShownRecords).First();
            expected.AddRange(shown.Select(record =>
                $"record={record.RecordNumber} parent={record.ParentRecordNumber} size={record.Size} name={record.FileName}"));
        }

        var run = await RunDemoAsync(fileName);

        Assert.AreEqual(0, run.ExitCode, run.StandardError);
        Assert.AreEqual(ShownRecords + 1, expected.Count, "The fixture holds at least five used records");
        CollectionAssert.AreEqual(expected, run.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r')).ToList());
    }

    [TestMethod]
    public async Task Run_NoArguments_ReportsUsageWithExitCodeTwo()
    {
        var run = await RunDemoAsync();

        Assert.AreEqual(2, run.ExitCode);
        StringAssert.Contains(run.StandardError, "usage");
        Assert.AreEqual(string.Empty, run.StandardOutput);
    }

    [TestMethod]
    public async Task Run_MissingFile_ReportsTheNativeOpenFailureWithExitCodeOne()
    {
        var run = await RunDemoAsync("missing.mft");

        Assert.AreEqual(1, run.ExitCode);
        StringAssert.Contains(run.StandardError, "open failed");
        Assert.AreEqual(string.Empty, run.StandardOutput);
    }

    [TestMethod]
    public async Task Run_EmptyFile_ReportsTheNativeRejectionWithExitCodeOne()
    {
        const string fileName = "empty.mft";
        await File.WriteAllBytesAsync(Path.Combine(_tempDirectory.Path, fileName), [], TestContext.CancellationToken);

        var run = await RunDemoAsync(fileName);

        Assert.AreEqual(1, run.ExitCode);
        StringAssert.Contains(run.StandardError, "empty");
    }

    async Task<(int ExitCode, string StandardOutput, string StandardError)> RunDemoAsync(params string[] arguments)
    {
        Assert.IsTrue(File.Exists(DemoPath),
            $"NativeParseDemo was not built beside the native library: expected {DemoPath}. "
            + "Build it with scripts/build-windows.ps1 or scripts/build-linux.sh, then rebuild MFTLib.Tests.");
        var startInfo = new ProcessStartInfo(DemoPath)
        {
            WorkingDirectory = _tempDirectory.Path,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.CancellationToken);
        await process.WaitForExitAsync(TestContext.CancellationToken);
        return (process.ExitCode, await output, await error);
    }
}
