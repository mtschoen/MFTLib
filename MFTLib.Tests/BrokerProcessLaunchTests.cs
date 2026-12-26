using System.IO.Pipes;
using System.Runtime.Versioning;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The tests change process-wide diagnostics settings and broker connection timeout seams.
[TestClass]
[DoNotParallelize]
public class BrokerProcessLaunchTests
{
    [TestCleanup]
    public void Cleanup()
    {
        BrokerProcess.ResetToDefaults();
    }

    [TestMethod]
    public async Task LaunchAsync_DiagEnvVarSet_AppendsDiagFlag()
    {
        PipeNames.RequireBrokerFrameWithinBudget();
        Environment.SetEnvironmentVariable("MFTLIB_BROKER_DIAG", "1");
        try
        {
            var arguments = await CaptureDeclinedLaunchArgumentsAsync();

            Assert.Contains(" --diag ", arguments);
            Assert.Contains($" --diag-log \"{BrokerDiagnostics.LogPath}\"", arguments);
            Assert.DoesNotContain("--diag-include-self", arguments);
        }
        finally
        {
            try
            {
                await BrokerDiagnosticsTestSupport.DrainAsync();
            }
            finally
            {
                Environment.SetEnvironmentVariable("MFTLIB_BROKER_DIAG", null);
            }
        }
    }

    [TestMethod]
    public async Task LaunchAsync_BrokerDiagnosticsEnabledProgrammatically_AppendsDiagFlag()
    {
        PipeNames.RequireBrokerFrameWithinBudget();
        // Programmatic enablement activates diagnostics without setting
        // MFTLIB_BROKER_DIAG; LaunchAsync must forward --diag and --diag-log for it as well.
        using var diagnosticsDirectory = new TempDirectory("client logs", create: false);
        BrokerDiagnostics.Enable("client", diagnosticsDirectory.Path);
        try
        {
            var arguments = await CaptureDeclinedLaunchArgumentsAsync();

            Assert.Contains(" --diag ", arguments);
            Assert.Contains($" --diag-log \"{BrokerDiagnostics.LogPath}\"", arguments);
            Assert.DoesNotContain("--diag-include-self", arguments);
        }
        finally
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
    }

    [TestMethod]
    public async Task LaunchAsync_RelativeLogDirectory_ForwardsResolvedFullPath()
    {
        PipeNames.RequireBrokerFrameWithinBudget();
        BrokerDiagnostics.Enable("client", "relative-logs");
        try
        {
            var arguments = await CaptureDeclinedLaunchArgumentsAsync();

            var expectedPath = BrokerDiagnostics.LogPath;
            Assert.IsTrue(Path.IsPathRooted(expectedPath));
            Assert.Contains($" --diag-log \"{expectedPath}\"", arguments);
        }
        finally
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
    }

    [TestMethod]
    public async Task LaunchAsync_IncludeSelfEnvVarSet_AppendsIncludeSelfFlag()
    {
        PipeNames.RequireBrokerFrameWithinBudget();
        Environment.SetEnvironmentVariable("MFTLIB_BROKER_DIAG", "1");
        Environment.SetEnvironmentVariable("MFTLIB_BROKER_DIAG_INCLUDE_SELF", "1");
        try
        {
            Assert.EndsWith("--diag-include-self", await CaptureDeclinedLaunchArgumentsAsync());
        }
        finally
        {
            try
            {
                await BrokerDiagnosticsTestSupport.DrainAsync();
            }
            finally
            {
                Environment.SetEnvironmentVariable("MFTLIB_BROKER_DIAG", null);
                Environment.SetEnvironmentVariable("MFTLIB_BROKER_DIAG_INCLUDE_SELF", null);
            }
        }
    }

    [TestMethod]
    [DataRow(@"\\server\share\logs")]
    [DataRow(@"\\.\NUL\logs")]
    [DataRow(@"\\?\UNC\server\share\logs")]
    public async Task LaunchAsync_DiagnosticsLogOnNonLocalRoot_ThrowsBeforeLaunchingAnything(string logDirectory)
    {
        PipeNames.RequireBrokerFrameWithinBudget();
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The drive-letter rule applies on Windows only.");
        }

        BrokerDiagnostics.Enable("client", logDirectory);
        try
        {
            var launches = 0;
            var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                BrokerProcess.LaunchAsync(_ =>
                {
                    launches++;
                    return true;
                }, null, NoScanBlockSections.Factory, CancellationToken.None));

            Assert.AreEqual(0, launches);
            Assert.Contains("local drive", exception.Message);
        }
        finally
        {
            BrokerDiagnostics.Dependencies.ResetToDefaults();
        }
    }

    [TestMethod]
    public async Task LaunchAsync_DiagnosticsOff_IsUnaffectedByTheRootRule()
    {
        PipeNames.RequireBrokerFrameWithinBudget();
        Assert.DoesNotContain("--diag", await CaptureDeclinedLaunchArgumentsAsync());
    }

    [TestMethod]
    public async Task LaunchAsync_IncludeSelfSetProgrammatically_AppendsIncludeSelfFlag()
    {
        PipeNames.RequireBrokerFrameWithinBudget();
        using var diagnosticsDirectory = new TempDirectory("broker-diagnostics");
        BrokerDiagnostics.Enable("client", diagnosticsDirectory.Path);
        BrokerDiagnostics.IncludeSelfEntries = true;
        try
        {
            Assert.EndsWith("--diag-include-self", await CaptureDeclinedLaunchArgumentsAsync());
        }
        finally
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
    }

    [TestMethod]
    public async Task LaunchAsync_DiagEnvVarUnset_OmitsAllDiagnosticsFlags()
    {
        PipeNames.RequireBrokerFrameWithinBudget();
        Environment.SetEnvironmentVariable("MFTLIB_BROKER_DIAG", null);
        Environment.SetEnvironmentVariable("MFTLIB_BROKER_DIAG_INCLUDE_SELF", null);

        Assert.DoesNotContain("--diag", await CaptureDeclinedLaunchArgumentsAsync());
    }

    // Genuinely Windows-only: the client creates a real named block section, which only Windows supports.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    [DataRow(true, DisplayName = "uncached block")]
    [DataRow(false, DisplayName = "cached block")]
    public async Task LaunchAsync_EndToEnd_UsesRealPipeAndRealBlockSeams(bool deleteOnClose)
    {
        using var directory = new TempDirectory("mftlib-broker-launch");
        FlushRecorder? clientFlushes = null;
        Task? brokerTask = null;
        var token = TestContext.CancellationToken;
        var launchBroker = new Func<string, bool>(arguments =>
        {
            var parts = arguments.Split(' ');
            var pipeName = parts[Array.IndexOf(parts, "--pipe") + 1];
            brokerTask = Task.Run(async () =>
            {
                await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                    PipeOptions.Asynchronous);
                await pipe.ConnectAsync(token);

                // A minimal fake host over the real control pipe, real volume pipes and the
                // client-created named block section.
                var host = new JournalBrokerHost(new ScriptedVolumeAccess
                {
                    CursorQuery = _ => new UsnJournalCursor(7UL, 0L),
                    RecordBatches = (_, _, _, _, _, _) => [[new MftRecord(5, 5, new MftRecordFields(3), ".")]],
                    JournalRead = (_, cursor, _) => ([], cursor),
                    VolumeInformation = _ => new NtfsVolumeInformation(1024 * 1000, 1024)
                }, new FakeTimeProvider());
                await host.ServeAsync(pipe, (driveName, volumeToken) => DefaultElevatedEntryRunner.ConnectVolumePipeAsync(
                driveName, BrokerLiveness.ElevatedConnectTimeout, new FakeTimeProvider(), volumeToken),
                    new RealBlockSectionWriter(new FakeTimeProvider()), CancellationToken.None);
            }, TestContext.CancellationToken);
            return true;
        });

        var process = await BrokerProcess.LaunchAsync(launchBroker, null, (volume, options) =>
        {
            var section = BrokerProcess.CreateRealVolumeBlockSection(volume, options);
            clientFlushes = FlushRecorder.Attach(section.Block);
            return section;
        }, token);
        try
        {
            var result = await process.ScanVolumeAsync(
                TestBlockSections.Target() with
                {
                    Store = MFTLib.Index.FileBlockStore.Instance,
                    BlockPath = Path.Combine(directory.Path, "block.mlix"),
                    DeleteOnClose = deleteOnClose
                }, new MftScanOptions(),
                null, token);
            // The real section factory built this block; a block returned from a scan is the caller's.
            using var block = result.Block;

            Assert.AreEqual(new UsnJournalCursor(7UL, 0L), result.ArmedCursor);
            Assert.IsGreaterThan(0u, block.Header.RowCount);
            Assert.IsTrue(block.Header.IsComplete);
            // The host flushed the data through its own view; the client commits the file, then marks the block.
            FlushRecorder.Flush[] expected = deleteOnClose
                ? []
                : [FlushRecorder.Flush.OfFile(flagSet: false), FlushRecorder.Flush.OfCompleteHeader];
            Assert.AreSequenceEqual(expected, clientFlushes!.Flushes);
        }
        finally
        {
            await process.DisposeAsync();
        }

        await brokerTask!.WaitAsync(token);
    }

    [TestMethod]
    public async Task LaunchAsync_NullLaunchBroker_ThrowsArgumentNull()
    {
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(() =>
            BrokerProcess.LaunchAsync(null!, null, NoScanBlockSections.Factory, CancellationToken.None));
    }

    [TestMethod]
    public async Task LaunchAsync_NegativeTimeout_ThrowsArgumentOutOfRange()
    {
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            BrokerProcess.LaunchAsync(_ => true, TimeSpan.FromSeconds(-5), NoScanBlockSections.Factory,
                CancellationToken.None));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LaunchAsync_NeverConnects_TimesOut(bool explicitTimeout)
    {
        PipeNames.RequireBrokerFrameWithinBudget();
        var clock = new TimerSignalingClock();
        var duration = TimeSpan.FromMilliseconds(50);
        using var cancellation = new CancellationTokenSource();
        if (!explicitTimeout)
        {
            BrokerProcess._connectTimeout = duration;
        }

        BrokerProcess._connectTimeProvider = clock;
        try
        {
            var launch = explicitTimeout
                ? BrokerProcess.LaunchAsync(_ => true, duration, NoScanBlockSections.Factory, cancellation.Token)
                : BrokerProcess.LaunchAsync(_ => true, null, NoScanBlockSections.Factory, cancellation.Token);
            var registration = clock.TimerCreated(duration);
            Assert.IsTrue(registration.IsCompletedSuccessfully,
                "The connection deadline must be registered on the injected clock.");
            var timer = await registration;

            clock.Advance(duration - TimeSpan.FromTicks(1));
            Assert.IsFalse(timer.Fired);
            Assert.IsFalse(launch.IsCompleted);

            clock.Advance(TimeSpan.FromTicks(1));
            Assert.IsTrue(timer.Fired);
            var exception = await Assert.ThrowsExactlyAsync<TimeoutException>(() => launch);

            Assert.Contains("Timed out waiting 50ms", exception.Message);
            Assert.Contains(BrokerFrame.PipeNamePrefix, exception.Message);
            Assert.Contains("launched, but never connected", exception.Message);
        }
        finally
        {
            await cancellation.CancelAsync();
            BrokerProcess.ResetToDefaults();
        }
    }

    [TestMethod]
    public async Task LaunchAsync_CallerCancellationRequested_ThrowsOperationCanceled()
    {
        PipeNames.RequireBrokerFrameWithinBudget();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        try
        {
            await BrokerProcess.LaunchAsync(_ => true, TimeSpan.FromSeconds(30), NoScanBlockSections.Factory, cancellation.Token);
            Assert.Fail("Expected an OperationCanceledException");
        }
        catch (OperationCanceledException)
        {
            // Expected.
        }
    }

    [TestMethod]
    public async Task DisposeAsync_ControlPipeAlreadyClosed_DoesNotThrow()
    {
        var (clientSide, _) = new InMemoryPipePair();
        var process = CreateProcess(clientSide);
        await clientSide.DisposeAsync();

        await process.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken);
    }

    // No scan runs on these processes, so their section factory is never called.
    static BrokerProcess CreateProcess(Stream control)
    {
        return new BrokerProcess(control, new NamedPipeBrokerPipeFactory(), NoScanBlockSections.Factory,
            new FakeTimeProvider());
    }

    // Declines the launch at once; the tests only read the command line it was given.
    static async Task<string> CaptureDeclinedLaunchArgumentsAsync()
    {
        string? captured = null;
        await Assert.ThrowsExactlyAsync<BrokerLaunchDeclinedException>(() =>
            BrokerProcess.LaunchAsync(arguments =>
            {
                captured = arguments;
                return false;
            }, null, NoScanBlockSections.Factory, CancellationToken.None));

        Assert.IsNotNull(captured);
        return captured;
    }

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task LaunchAsync_BrokerNeverConnectsWithinWholeSeconds_ReportsTheLimitInSeconds()
    {
        PipeNames.RequireBrokerFrameWithinBudget();
        var clock = new TimerSignalingClock();
        var duration = TimeSpan.FromSeconds(2);
        using var cancellation = new CancellationTokenSource();
        BrokerProcess._connectTimeProvider = clock;
        try
        {
            var launch = BrokerProcess.LaunchAsync(_ => true, duration, NoScanBlockSections.Factory, cancellation.Token);
            var timer = await clock.TimerCreated(duration);

            clock.Advance(duration);
            Assert.IsTrue(timer.Fired);
            var exception = await Assert.ThrowsExactlyAsync<TimeoutException>(() => launch);

            Assert.Contains("Timed out waiting 2s for the elevated broker", exception.Message);
        }
        finally
        {
            await cancellation.CancelAsync();
            BrokerProcess.ResetToDefaults();
        }
    }

    // The broker side here is a client of the same user in this process: no elevated process is started.
    [TestMethod]
    public async Task LaunchAsync_WhenTheBrokerConnects_ReturnsAProcessOverThatPipeThatEndsWhenTheBrokerCloses()
    {
        PipeNames.RequireBrokerFrameWithinBudget();
        var token = TestContext.CancellationToken;
        Task<NamedPipeClientStream>? connecting = null;
        string? launchArguments = null;

        await using var process = await BrokerProcess.LaunchAsync(arguments =>
        {
            launchArguments = arguments;
            var parts = arguments.Split(' ');
            var pipeName = parts[Array.IndexOf(parts, "--pipe") + 1];
            connecting = Task.Run(async () =>
            {
                var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                    BrokerPipeAccess.ClientOptions);
                await client.ConnectAsync(token);
                return client;
            }, token);
            return true;
        }, null, NoScanBlockSections.Factory, token);
        var broker = await connecting!.WaitAsync(token);

        Assert.StartsWith("--broker --pipe ", launchArguments);
        Assert.IsFalse(process.Ended.IsCompleted);
        try
        {
            await broker.DisposeAsync();
            Assert.AreEqual("The broker closed its control pipe.", await process.Ended.WaitAsync(token));
        }
        finally
        {
            await broker.DisposeAsync();
        }
    }
}
