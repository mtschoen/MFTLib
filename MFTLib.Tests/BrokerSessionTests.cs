using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     The session's launch, end and disposal rules. Every launch is a task completion source the test
///     completes, so nothing here waits for time to pass. No test launches a real broker: the launcher
///     constructor gets a launcher that declines.
/// </summary>
// The declined-prompt tests replace the BrokerLauncher process seams, which are process-global.
[TestClass]
[DoNotParallelize]
public partial class BrokerSessionTests
{
    [TestCleanup]
    public void Cleanup()
    {
        BrokerLauncher.Dependencies.ResetToDefaults();
    }

    [TestMethod]
    public async Task ConnectAsync_LaunchesLazilyOnceAndSharesTheProcessAcrossConcurrentCalls()
    {
        await using var handle = StartBroker();
        var brokerProcess = handle.Process;
        var launches = 0;
        await using var session = CreateSession(_ =>
        {
            Interlocked.Increment(ref launches);
            return Task.FromResult(brokerProcess);
        });
        Assert.AreEqual(0, launches);
        Assert.IsFalse(session.Ended.IsCompleted);

        var callers = new List<Task<BrokerProcess>>();
        for (var caller = 0; caller < 8; caller++)
        {
            callers.Add(session.ConnectAsync(CancellationToken.None));
        }

        var processes = await Task.WhenAll(callers).WaitAsync(TestContext.CancellationToken);

        Assert.IsTrue(processes.All(process => ReferenceEquals(process, brokerProcess)));
        Assert.AreEqual(1, launches);
        Assert.IsFalse(processes[0].Ended.IsCompleted);
        Assert.IsFalse(session.Ended.IsCompleted);
    }

    [TestMethod]
    public async Task ConnectAsync_AlreadyCancelledCallerNeverLaunches()
    {
        var launches = 0;
        await using var session = CreateSession(_ =>
        {
            Interlocked.Increment(ref launches);
            return new TaskCompletionSource<BrokerProcess>().Task;
        });
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            session.ConnectAsync(cancellation.Token));

        Assert.AreEqual(0, launches);
    }

    [TestMethod]
    public async Task ConnectAsync_CancelledCallerEndsOnlyItsOwnWaitAndALaterCallerSharesTheLaunch()
    {
        await using var handle = StartBroker();
        var brokerProcess = handle.Process;
        var launch = new LaunchGate();
        await using var session = CreateSession(launch.LaunchAsync);
        using var cancellation = new CancellationTokenSource();
        var cancelled = session.ConnectAsync(cancellation.Token);
        var patient = session.ConnectAsync(CancellationToken.None);
        await launch.Entered.WaitAsync(TestContext.CancellationToken);

        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled);
        Assert.IsFalse(launch.LaunchToken.IsCancellationRequested, "one caller's token must not reach the launch");
        Assert.IsFalse(patient.IsCompleted);

        launch.Complete(brokerProcess);
        var later = await session.ConnectAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        Assert.AreSame(brokerProcess, await patient.WaitAsync(TestContext.CancellationToken));
        Assert.AreSame(brokerProcess, later);
        Assert.AreEqual(1, launch.Count);
    }

    [TestMethod]
    public async Task ConnectAsync_FailedLaunchIsNotCachedAndTheNextUseLaunchesAgain()
    {
        await using var handle = StartBroker();
        var brokerProcess = handle.Process;
        var launches = 0;
        var connecting = 0;
        var connected = 0;
        await using var session = CreateSession(_ => Interlocked.Increment(ref launches) == 1
            ? Task.FromException<BrokerProcess>(new InvalidOperationException("the UAC prompt was declined"))
            : Task.FromResult(brokerProcess));
        session.Connecting += () => Interlocked.Increment(ref connecting);
        session.Connected += () => Interlocked.Increment(ref connected);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.ConnectAsync(CancellationToken.None));
        Assert.AreEqual("the UAC prompt was declined", failure.Message);
        Assert.IsFalse(session.Ended.IsCompleted, "a declined prompt does not end the session");
        Assert.AreEqual(1, connecting);
        Assert.AreEqual(0, connected);

        var process = await session.ConnectAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        Assert.AreSame(brokerProcess, process);
        Assert.AreEqual(2, launches);
        Assert.AreEqual(2, connecting);
        Assert.AreEqual(1, connected);
    }

    [TestMethod]
    public async Task ConnectAsync_ConcurrentCallersShareOneFailedLaunch()
    {
        var launch = new LaunchGate();
        await using var session = CreateSession(launch.LaunchAsync);
        var first = session.ConnectAsync(CancellationToken.None);
        var second = session.ConnectAsync(CancellationToken.None);
        await launch.Entered.WaitAsync(TestContext.CancellationToken);

        launch.Fail(new IOException("launch failed"));

        await Assert.ThrowsAsync<IOException>(() => first);
        await Assert.ThrowsAsync<IOException>(() => second);
        Assert.AreEqual(1, launch.Count);
    }

    [TestMethod]
    public async Task StatusReads_DoNotWaitForAnInFlightLaunch()
    {
        await using var handle = StartBroker();
        var brokerProcess = handle.Process;
        var launch = new LaunchGate();
        await using var session = CreateSession(launch.LaunchAsync);
        var connecting = session.ConnectAsync(CancellationToken.None);
        await launch.Entered.WaitAsync(TestContext.CancellationToken);

        Assert.IsFalse(session.Ended.IsCompleted);
        Assert.IsFalse(session.Ended.IsCompleted);
        Assert.IsFalse(connecting.IsCompleted);

        launch.Complete(brokerProcess);
        Assert.AreSame(brokerProcess, await connecting.WaitAsync(TestContext.CancellationToken));
    }

    static InProcessBrokerHandle StartBroker(Func<VolumeKey, UsnJournalSettings, bool, UsnJournalGrowthResult>? grow = null) =>
        BrokerTestHarness.StartInProcess(new ScriptedBrokerVolumes
        {
            QueryJournalCursor = _ => throw new NotSupportedException("no scan in this test"),
            GrowUsnJournal = grow
        }, new FakeTimeProvider());

    static BrokerSession CreateSession(Func<CancellationToken, Task<BrokerProcess>> launchAsync) =>
        new(launchAsync);

    /// <summary>A launcher the test holds open, finishes or fails, and whose token it can inspect.</summary>
    sealed class LaunchGate
    {
        readonly TaskCompletionSource<BrokerProcess> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _count;

        public int Count => Volatile.Read(ref _count);

        public Task Entered => _entered.Task;

        public Task StopRequested => _stopRequested.Task;

        public CancellationToken LaunchToken { get; private set; }

        public Task<BrokerProcess> LaunchAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            LaunchToken = cancellationToken;
            cancellationToken.Register(() => _stopRequested.TrySetResult());
            _entered.TrySetResult();
            return _result.Task;
        }

        public void Complete(BrokerProcess process) => _result.TrySetResult(process);

        public void Fail(Exception exception) => _result.TrySetException(exception);
    }

    public TestContext TestContext { get; set; } = null!;
}
