using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
[DoNotParallelize] // replaces the FileUtilities delegate seams and the native test hooks
public class DefaultElevatedEntryRunnerTests
{
    [TestCleanup]
    public async Task Cleanup()
    {
        await BrokerDiagnosticsTestSupport.DrainAsync();
        BrokerDiagnostics.Dependencies.ResetToDefaults();
        NativeTestHooks.NativeResetTestState();
        FileUtilities.Hooks.ResetToDefaults();
        JournalQueryFake.Reset();
    }

    [TestMethod]
    public void RunBroker_NullPipeName_ExitsWithCode1_WithoutConnecting()
    {
        var firstExits = new List<int>();
        var secondExits = new List<int>();
        var first = new DefaultElevatedEntryRunner(new FakeTimeProvider(), firstExits.Add, BrokerLiveness.ElevatedConnectTimeout);
        var second = new DefaultElevatedEntryRunner(new FakeTimeProvider(), secondExits.Add, BrokerLiveness.ElevatedConnectTimeout);
        first.RunBroker(null);
        second.RunBroker(null);
        first.RunBroker(null);
        Assert.AreSequenceEqual([1, 1], firstExits);
        Assert.AreSequenceEqual([1], secondExits);
    }

    [TestMethod]
    public async Task RunBroker_ValidControlPipe_ServesUntilControlCloses_ExitsWithCode0()
    {
        var pipeName = PipeNames.UniqueLocal("mftlib-runner-test");

        int? exitCode = null;

        var testToken = TestContext.CancellationToken;

        // RunBroker blocks synchronously (.GetAwaiter().GetResult()) for the whole session, so
        // root it from a background thread while this thread plays the non-elevated caller's
        // side of the real control pipe. Closing that end is the control EOF that ends the session.
        var server = BrokerPipeAccess.CreateServer(pipeName);
        var runTask = Task.Run(() => new DefaultElevatedEntryRunner(new FakeTimeProvider(), code => exitCode = code, BrokerLiveness.ElevatedConnectTimeout).RunBroker(pipeName), TestContext.CancellationToken);
        try
        {
            await server.WaitForConnectionAsync(testToken);
            await server.DisposeAsync();
            await runTask.WaitAsync(testToken);
        }
        finally
        {
            await EnsureRunnerLeavesAsync(runTask, server);
        }

        Assert.AreEqual(0, exitCode);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public async Task RunBroker_DefaultControlPipeSecurity_ExitsWithCode1WithoutServing()
    {
        var pipeName = PipeNames.UniqueLocal("mftlib-runner-test");
        var token = TestContext.CancellationToken;
        var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        int? exitCode = null;
        var runner = new DefaultElevatedEntryRunner(new FakeTimeProvider(), code => exitCode = code,
            BrokerLiveness.ElevatedConnectTimeout);
        var runTask = Task.Run(() => runner.RunBroker(pipeName), token);
        try
        {
            await server.WaitForConnectionAsync(token);
            // A served session sees normal EOF and exits with 0. Refusal must exit with 1 instead.
            await server.DisposeAsync();
            await runTask.WaitAsync(token);
        }
        finally
        {
            await EnsureRunnerLeavesAsync(runTask, server);
        }

        Assert.AreEqual(1, exitCode);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task RunBroker_ControlPipe_OffersOnlyIdentificationToTheServer()
    {
        var (control, volume, runTask) = StartRunnerWithVolumePipe(_ => { });
        try
        {
            // Windows exposes the client's token only after the server reads a reply.
            await AcceptVolumeChannelAsync(control, volume, TestContext.CancellationToken);
            var level = TokenImpersonationLevel.None;
            control.RunAsClient(() =>
            {
                using var identity = WindowsIdentity.GetCurrent(ifImpersonating: true);
                level = identity?.ImpersonationLevel ?? TokenImpersonationLevel.None;
            });

            Assert.AreEqual(TokenImpersonationLevel.Identification, level);
        }
        finally
        {
            await EnsureRunnerLeavesAsync(runTask, control, volume);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public async Task RunBroker_ClientDisconnectsDuringWatch_BrokenPipe_ExitsWithCode0(bool cancelBeforeFailure)
    {
        // RunBroker serves through JournalBrokerHost.CreateDefault(TimeProvider), so fake the volume handle and
        // serve the watch from an idle native pipe - the test process is not elevated (the same
        // technique as JournalBrokerHostRealSeamsTests).
        FileUtilities.Hooks._getVolumeHandle = _ => FakeVolumeHandle.Create();
        JournalQueryFake.Serve(journalIdentifier: 7, nextUsn: 200);

        // Failure classification runs after the native result is freed and the watch's cancellation
        // registration is disposed, but before its Error reply. Hold it to force failure-first cleanup.
        var failure = new TestGate();
        using var journal = JournalIsolation.OverrideJournalWindow(_ =>
        {
            failure.MarkEntered();
            failure.WaitForReleaseAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken).GetAwaiter().GetResult();
            return null;
        });
        if (cancelBeforeFailure)
        {
            failure.Release();
        }
        using var diagnosticsDirectory = new TempDirectory("broker-diagnostics");
        var diagnostics = new System.Collections.Concurrent.ConcurrentQueue<string>();
        BrokerDiagnostics.Enable("broker", diagnosticsDirectory.Path);
        BrokerDiagnostics.Dependencies.InstallWriter(new BrokerDiagnosticsWriter(diagnostics.Enqueue));
        try
        {
            using var idlePipe = await IdleUsnPipe.CreateAsync(gateReadNumber: 1);

            int? exitCode = null;

            var testToken = TestContext.CancellationToken;
            await using var timeoutRelease = testToken.Register(idlePipe.UnblockForCleanup); // never leak the parked read

            var (control, volume, runTask) = StartRunnerWithVolumePipe(code => exitCode = code);
            try
            {
                await AcceptVolumeChannelAsync(control, volume, testToken);

                // Arm the live watch with a cursor at the journal tip: the host reports CaughtUp
                // over the still-healthy pipe, then parks in the mocked kernel wait above.
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: volume,
                    frame: new StartWatchFrame(new UsnJournalCursor(7, 200)));
                var caughtUp = await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: volume);
                Assert.AreEqual(BrokerFrameKind.CaughtUp, caughtUp?.Kind);

                await IdleUsnPipe.AwaitSignalAsync(idlePipe.BeforeIssue, TestContext.CancellationToken);

                if (!cancelBeforeFailure)
                {
                    idlePipe.Break();
                    idlePipe.ContinueIssue.Set();
                    await failure.Entered.WaitAsync(testToken);
                }

                await volume.DisposeAsync();
                if (cancelBeforeFailure)
                {
                    // Prove the disconnect reached the live registration before failing the read.
                    await IdleUsnPipe.AwaitSignalAsync(idlePipe.CancelAttempted, TestContext.CancellationToken);
                }
                await control.DisposeAsync();
                idlePipe.Break();
                idlePipe.ContinueIssue.Set();
                failure.Release();

                await runTask.WaitAsync(testToken);
            }
            finally
            {
                failure.Release();
                idlePipe.UnblockForCleanup();
                await EnsureRunnerLeavesAsync(runTask, volume, control);
            }

            var calls = IdleUsnPipe.CallOrder();
            var context = $"cancelBeforeFailure={cancelBeforeFailure}; calls={calls}; diagnostics={string.Join(Environment.NewLine, diagnostics)}";
            Assert.AreEqual(0, exitCode, context);
            // A failed read frees its result and unregisters cancellation before failure classification.
            // Only a disconnect delivered before that cleanup must cancel the native handle.
            Assert.AreEqual(cancelBeforeFailure ? "CF" : "F", calls, context);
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
    public async Task RunBroker_ClientDisconnectsDuringArmAndScan_BrokenPipe_ExitsWithCode0()
    {
        // RunBroker serves through JournalBrokerHost.CreateDefault(TimeProvider), so mock the native seams
        // the scan's cursor arming uses - the test process is not elevated (the same technique
        // as the watch test above). The cursor query is where the host parks: it runs only
        // once the request frame has been read, and the armed-cursor reply is the next write.
        FileUtilities.Hooks._getVolumeHandle = _ => FakeVolumeHandle.Create();
        var cursorQueried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCursorQuery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        JournalQueryFake.Serve(() =>
        {
            cursorQueried.TrySetResult();
            releaseCursorQuery.Task.GetAwaiter().GetResult();
            return JournalQueryFake.Describe(journalIdentifier: 7, nextUsn: 200, maximumSize: 0, allocationDelta: 0);
        });

        int? exitCode = null;

        var testToken = TestContext.CancellationToken;
        await using var timeoutRelease = testToken.Register(() => releaseCursorQuery.TrySetResult());

        var (control, volume, runTask) = StartRunnerWithVolumePipe(code => exitCode = code);
        try
        {
            await AcceptVolumeChannelAsync(control, volume, testToken);
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: volume,
                frame: new ArmAndScanFrame(NamedBlockSection.BuildSectionName('C'), IncludeFreed: false, DeleteOnClose: false, ExpectedVolumeSerial: 0));

            // Reach the cursor query before taking the client ends away, so the reply that
            // follows is written to a pipe that is already broken for certain. A scan that has
            // not got there yet would answer over the healthy pipe and the disconnect would
            // land somewhere else.
            await cursorQueried.Task.WaitAsync(testToken);

            // The consumer's process has now closed its ends mid-scan, so the armed-cursor reply
            // fails on the broken pipe for real - the write that used to kill the child. The
            // native record scan itself never starts: the channel ends at that first reply.
            await volume.DisposeAsync();
            await control.DisposeAsync();
            releaseCursorQuery.TrySetResult();

            await runTask.WaitAsync(testToken);
        }
        finally
        {
            releaseCursorQuery.TrySetResult();
            await EnsureRunnerLeavesAsync(runTask, volume, control);
        }

        Assert.AreEqual(0, exitCode);
    }

    [TestMethod]
    public async Task RunBroker_SessionFails_FlushesDiagnosticsBeforeLeaving()
    {
        var pipeName = PipeNames.UniqueLocal("mftlib-runner-test");
        int? exitCode = null;

        // The first diagnostics line parks the log writer on a gate, so lines are still queued when
        // the session fails. The clock is never advanced, so the flush's bound cannot end the wait.
        using var diagnosticsDirectory = new TempDirectory("broker-diagnostics");
        var sink = new TestGate();
        var appended = new List<string>();
        BrokerDiagnostics.Enable("broker", diagnosticsDirectory.Path);
        var writer = new BrokerDiagnosticsWriter(line =>
        {
            sink.MarkEntered();
            sink.WaitForReleaseAsync(CancellationToken.None)
                .GetAwaiter().GetResult();
            lock (appended)
            {
                appended.Add(line);
            }
        });
        BrokerDiagnostics.Dependencies.InstallWriter(writer);
        var clock = new FlushBoundSignalingClock();

        var testToken = TestContext.CancellationToken;
        await using var server = BrokerPipeAccess.CreateServer(pipeName);
        var runTask = Task.Run(() => new DefaultElevatedEntryRunner(clock, code => exitCode = code, BrokerLiveness.ElevatedConnectTimeout).RunBroker(pipeName), TestContext.CancellationToken);
        try
        {
            await server.WaitForConnectionAsync(testToken);

            // A frame of no known kind ends the session with InvalidDataException.
            await server.WriteAsync(new byte[] { 1, 0, 0, 0, 200 }, testToken);
            await server.FlushAsync(testToken);
            await sink.Entered.WaitAsync(testToken);
            await clock.FlushBoundStarted.WaitAsync(testToken);

            Assert.IsFalse(runTask.IsCompleted, "The runner must wait for the queued lines while the sink is held.");
            sink.Release();
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => runTask.WaitAsync(testToken));
            Assert.IsNull(exitCode);
            lock (appended)
            {
                Assert.Contains(line => line.Contains("frame read kind=200", StringComparison.Ordinal), appended,
                    "The line logged as the session failed must reach the log before the runner leaves.");
                Assert.IsFalse(writer.TryEnqueue("after-broker-exit"),
                    "Final broker shutdown must complete diagnostics admission.");
            }
        }
        finally
        {
            // Release the sink on every exit before draining the runner.
            sink.Release();
            try
            {
                await EnsureRunnerLeavesAsync(runTask, server);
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
    }

    string _drivePipeName = string.Empty;

    // RunBroker blocks synchronously for the whole session, so it runs on a background thread
    // while this thread plays the non-elevated caller's side of the real control pipe and of one
    // real volume pipe, both created here the way the caller creates them.
    (NamedPipeServerStream Control, NamedPipeServerStream Volume, Task RunTask) StartRunnerWithVolumePipe(Action<int> exitProcess)
    {
        var controlName = PipeNames.UniqueLocal("mftlib-runner-test");
        _drivePipeName = PipeNames.UniqueBrokerFrame();
        var control = BrokerPipeAccess.CreateServer(controlName);
        var volume = BrokerPipeAccess.CreateServer(_drivePipeName);
        var runTask = Task.Run(() => new DefaultElevatedEntryRunner(new FakeTimeProvider(), exitProcess, BrokerLiveness.ElevatedConnectTimeout).RunBroker(controlName), TestContext.CancellationToken);
        return (control, volume, runTask);
    }

    // Connects the control pipe, asks the broker to open volume C's channel on the volume pipe, and
    // returns once the broker has connected the volume pipe and answered ChannelOpened.
    async Task AcceptVolumeChannelAsync(NamedPipeServerStream control, NamedPipeServerStream volume,
        CancellationToken cancellationToken)
    {
        await control.WaitForConnectionAsync(cancellationToken);
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: control,
            frame: new OpenChannelFrame(1, 'C', _drivePipeName));
        await volume.WaitForConnectionAsync(cancellationToken);
        var opened = await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: control);
        Assert.AreEqual(BrokerFrameKind.ChannelOpened, opened?.Kind);
    }

    static async Task EnsureRunnerLeavesAsync(Task runTask, params IAsyncDisposable[] pipes)
    {
        foreach (var pipe in pipes)
        {
            await pipe.DisposeAsync();
        }

        // The assertion token may already be cancelled. Do not reset the seams while the runner
        // is still using them; only the test host's hang collector may interrupt this drain.
        // The test body owns the runner's result, including any fault.
        await runTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    // A clock that is never advanced and signals when the runner starts its exit flush's bound,
    // the only timer the runner creates on it.
    sealed class FlushBoundSignalingClock : FakeTimeProvider
    {
        readonly TaskCompletionSource _flushBoundStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task FlushBoundStarted => _flushBoundStarted.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != BrokerLiveness.ElevatedConnectTimeout)
            {
                _flushBoundStarted.TrySetResult();
            }

            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    [TestMethod]
    public async Task EnsureRunnerLeavesAsync_ClosesPipesBeforeWaitingForRunner()
    {
        var runner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var root = new RecordingCleanupPipe();
        var control = new RecordingCleanupPipe();
        var drain = EnsureRunnerLeavesAsync(runner.Task, root, control);
        try
        {
            Assert.IsTrue(root.Disposed);
            Assert.IsTrue(control.Disposed);
            Assert.IsFalse(drain.IsCompleted, "Cleanup must wait for the runner to stop using the test seams.");
        }
        finally
        {
            runner.TrySetResult();
        }

        await drain.WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EnsureRunnerLeavesAsync_CompletedRunnerIsNotCleanupFailure(bool runnerFaulted)
    {
        var pipe = new RecordingCleanupPipe();
        var runner = runnerFaulted
            ? Task.FromException(new TimeoutException("runner body fault, not drain timeout"))
            : Task.CompletedTask;
        await EnsureRunnerLeavesAsync(runner, pipe);

        Assert.IsTrue(pipe.Disposed);
    }

    sealed class RecordingCleanupPipe : IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
