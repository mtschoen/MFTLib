using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
public sealed partial class WallClockBanTests
{
    [ThreadStatic]
    static bool _insideCancel;

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task CancellationWait_ParkedAwaiterResumesOutsideCancelStack()
    {
        using var source = new CancellationTokenSource();
        var token = source.Token;
        var observation = ObserveCancellationAsync(token);
        Assert.IsFalse(observation.IsCompleted, "The awaiter should park before cancellation.");

        await Task.Run(() =>
        {
            _insideCancel = true;
            try
            {
#pragma warning disable MA0042 // the test is about the synchronous Cancel() stack: callbacks must not unwind on it
                source.Cancel();
#pragma warning restore MA0042
            }
            finally
            {
                _insideCancel = false;
            }
        }, TestContext.CancellationToken);

        var (ranInsideCancel, observedToken) = await observation.WaitAsync(TestContext.CancellationToken);
        Assert.IsFalse(ranInsideCancel, "A parked awaiter must not unwind on the Cancel() stack.");
        Assert.AreEqual(token, observedToken);

        static async Task<(bool RanInsideCancel, CancellationToken Token)> ObserveCancellationAsync(CancellationToken token)
        {
            try
            {
                await CancellationWaits.UntilCancelledAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception)
            {
                return (_insideCancel, exception.CancellationToken);
            }

            throw new AssertFailedException("The wait completed without cancellation.");
        }
    }

    [TestMethod]
    [DataRow("MFTLib.Tests/MFTLib.Tests.csproj")]
    [DataRow("MFTLibTestExtensions/MFTLibTestExtensions.csproj")]
    public async Task ProjectCompile_RejectsBannedWallClockSymbolsWithErrorRS0030(string projectRelativePath)
    {
        var projectPath = Path.Combine(RepositoryFiles.Root, projectRelativePath);
        var scratchRoot = Path.Combine(Path.GetTempPath(), $"mftlib-wallclock-ban-{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratchRoot);

        try
        {
            var probePath = Path.Combine(scratchRoot, "WallClockBanProbe.cs");
            var probeSource = """
                using System;
                using System.Threading;
                using System.Threading.Tasks;

                namespace WallClockBanProbe;

                static class Probe
                {
                    internal static long ReadTickCount() => Environment.TickCount64;
                    internal static Task WaitTask(TimeProvider clock) => Task.CompletedTask.WaitAsync(TimeSpan.FromSeconds(1), clock);
                    internal static Task<int> WaitGenericTask(TimeProvider clock) => Task.FromResult(1).WaitAsync(TimeSpan.FromSeconds(1), clock);
                    internal static Task<int> WaitGenericTaskWithToken(TimeProvider clock, CancellationToken token) => Task.FromResult(1).WaitAsync(TimeSpan.FromSeconds(1), clock, token);
                    internal static TimeProvider ReadSystemClock() => TimeProvider.System;
                    internal static bool WaitForHandle(WaitHandle handle) => handle.WaitOne(1);
                }
                """;
            await File.WriteAllTextAsync(probePath, probeSource, TestContext.CancellationToken);

            var targetsPath = Path.Combine(scratchRoot, "InjectProbe.targets");
            var targetsXml = """
                <Project>
                  <ItemGroup>
                    <Compile Include="$(MSBuildThisFileDirectory)WallClockBanProbe.cs" />
                  </ItemGroup>
                </Project>
                """;
            await File.WriteAllTextAsync(targetsPath, targetsXml, TestContext.CancellationToken);

            var assembly = typeof(WallClockBanTests).Assembly;
            var configuration = assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
            var platform = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .Single(attribute => attribute.Key == "MFTLib.TestPlatform").Value;
            var startInfo = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = RepositoryFiles.Root,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("build");
            startInfo.ArgumentList.Add(projectPath);
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(configuration);
            startInfo.ArgumentList.Add($"-p:Platform={platform}");
            startInfo.ArgumentList.Add("-t:Compile");
            startInfo.ArgumentList.Add("--no-restore");
            startInfo.ArgumentList.Add("--disable-build-servers");
            startInfo.ArgumentList.Add("-p:BuildProjectReferences=false");
            startInfo.ArgumentList.Add($"-p:CustomAfterMicrosoftCommonTargets={targetsPath}");
            RemoveAmbientCoverageEnvironment(startInfo.Environment);

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Could not start dotnet build.");
            var standardOutputTask = process.StandardOutput.ReadToEndAsync(TestContext.CancellationToken);
            var standardErrorTask = process.StandardError.ReadToEndAsync(TestContext.CancellationToken);
            await process.WaitForExitAsync(TestContext.CancellationToken);
            var combinedOutput = await standardOutputTask + Environment.NewLine + await standardErrorTask;

            Assert.AreNotEqual(0, process.ExitCode,
                $"Expected dotnet build to fail with RS0030 for {projectRelativePath}.{Environment.NewLine}{combinedOutput}");

            // Each method is a single call site; MSBuild can repeat diagnostics in its summary.
            var rejectedLines = ProbeRs0030ErrorRegex().Matches(combinedOutput)
                .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture))
                .Distinct().ToArray();
            CollectionAssert.AreEquivalent(new[] { 9, 10, 11, 12, 13, 14 }, rejectedLines,
                $"Expected RS0030 at each probe call in {projectRelativePath}.{Environment.NewLine}{combinedOutput}");
        }
        finally
        {
            if (Directory.Exists(scratchRoot))
            {
                Directory.Delete(scratchRoot, recursive: true);
            }
        }
    }

    [TestMethod]
    public void RemoveAmbientCoverageEnvironment_StripsProfilerAndCoverageVariablesOnly()
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["COR_ENABLE_PROFILING"] = "1",
            ["cor_profiler"] = "{guid}",
            ["COR_PROFILER_PATH_32"] = @"C:\cov\x86.dll",
            ["COR_PROFILER_PATH_64"] = @"C:\cov\x64.dll",
            ["CORECLR_ENABLE_PROFILING"] = "1",
            ["CoreClr_Profiler"] = "{guid}",
            ["CORECLR_PROFILER_PATH_ARM64"] = @"C:\cov\arm64.dll",
            ["CODE_COVERAGE_SESSION_NAME"] = "session",
            ["code_coverage_pipe_name"] = "pipe",
            ["MicrosoftInstrumentationEngine_LogLevel"] = "Info",
            ["microsoftinstrumentationengine_configpath64_vanguard"] = "config.xml",
            ["PATH"] = @"C:\Windows\System32",
            ["DOTNET_ROOT"] = @"C:\Program Files\dotnet",
            ["TEMP"] = @"C:\Temp",
        };

        RemoveAmbientCoverageEnvironment(environment);

        CollectionAssert.AreEquivalent(new[] { "PATH", "DOTNET_ROOT", "TEMP" }, environment.Keys.ToArray());
        Assert.AreEqual(@"C:\Windows\System32", environment["PATH"]);
        Assert.AreEqual(@"C:\Program Files\dotnet", environment["DOTNET_ROOT"]);
        Assert.AreEqual(@"C:\Temp", environment["TEMP"]);
    }

    private static void RemoveAmbientCoverageEnvironment(IDictionary<string, string?> environment)
    {
        var keysToRemove = environment.Keys.Where(IsAmbientCoverageVariable).ToArray();
        foreach (var key in keysToRemove)
        {
            environment.Remove(key);
        }
    }

    private static bool IsAmbientCoverageVariable(string name) =>
        name.Equals("COR_ENABLE_PROFILING", StringComparison.OrdinalIgnoreCase)
        || name.Equals("COR_PROFILER", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("COR_PROFILER_PATH", StringComparison.OrdinalIgnoreCase)
        || name.Equals("CORECLR_ENABLE_PROFILING", StringComparison.OrdinalIgnoreCase)
        || name.Equals("CORECLR_PROFILER", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("CORECLR_PROFILER_PATH", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("CODE_COVERAGE_", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("MicrosoftInstrumentationEngine_", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"WallClockBanProbe\.cs\((\d+),\d+\):\s*error RS0030:", RegexOptions.CultureInvariant)]
    private static partial Regex ProbeRs0030ErrorRegex();
}
