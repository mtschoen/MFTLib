using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Version ordering of a consumer-read state, and how handlers are run: outside the state lock,
///     isolated from each other and raised once more at disposal.
/// </summary>
public partial class FileIndexWatchStateChangedTests
{
    /// <summary>
    ///     Item 11 of MFTLib#330: a consumer that decided a root was ready from a status it read,
    ///     tagged with that status's version, cannot publish that decision over a fault that landed
    ///     after the read, whatever order the two reach it in, and the events converge on the same
    ///     state when they arrive in any order.
    /// </summary>
    [TestMethod]
    public async Task ReadinessTaggedWithAVersion_IsSupersededByAFaultThatLandsAfterIt()
    {
        using var harness = new WatchHarness('T');
        var recorder = new WatchStateRecorder(harness.Index);
        await harness.IndexFor('T').StartWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());
        var readiness = harness.RootFor('T');
        Assert.AreEqual(WatchState.CaughtUp, readiness.Watch.State);
        var recoveryScan = harness.HoldNextProduction('T');

        harness.Source.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        await harness.WaitForFaultAsync(WatchFaultKind.Volume, 'T');

        var inOrder = new VersionedRootState();
        foreach (var state in recorder.StatesFor('T'))
        {
            inOrder.Apply(state.Watch.State, state.Watch.StateVersion);
        }

        inOrder.Apply(readiness.Watch.State, readiness.Watch.StateVersion);
        Assert.AreEqual(WatchState.Recovering, inOrder.State, "the stale readiness lost to the later fault");

        var reversed = new VersionedRootState();
        reversed.Apply(readiness.Watch.State, readiness.Watch.StateVersion);
        foreach (var state in recorder.StatesFor('T').Reverse())
        {
            reversed.Apply(state.Watch.State, state.Watch.StateVersion);
        }

        Assert.AreEqual(inOrder.State, reversed.State);
        Assert.AreEqual(inOrder.Version, reversed.Version);
        recoveryScan.Release();
        await harness.WaitForRecoveryAsync('T');
        await harness.IndexFor('T').StopWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);
    }

    /// <summary>
    ///     A handler runs after its change is visible, with the state lock free, and a lifecycle
    ///     call from it is rejected, as from a WatchFaulted handler.
    /// </summary>
    [TestMethod]
    public async Task Handler_RunsWithoutTheStateLock_SeesItsChange_AndCannotCallLifecycleMethods()
    {
        using var harness = new WatchHarness('T');
        var index = harness.Index;
        var gates = new[] { harness.TrackGate(), harness.TrackGate() };
        var entered = Enumerable.Range(0, 2).Select(_ =>
            new TaskCompletionSource<(WatchStateChange Change, long VisibleVersion,
                Task RejectedStop)>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var exited = Enumerable.Range(0, 2).Select(_ =>
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();

        void Observe(WatchStateChange change)
        {
            var position = change.Watch.State switch
            {
                WatchState.CatchingUp => 0,
                WatchState.CaughtUp => 1,
                _ => -1
            };
            if (position < 0)
            {
                return;
            }

            var visible = index.Status;
            var rejected = index.StopWatchingAsync(CancellationToken.None);
            entered[position].TrySetResult((change, visible.Watch.StateVersion, rejected));
            try
            {
                gates[position].MarkEntered();
                gates[position].WaitForRelease(TestContext.CancellationToken);
            }
            finally
            {
                exited[position].TrySetResult();
            }
        }

        async Task VerifyDeliveryAsync(int position, Task operation)
        {
            Task<RootStatus>? reader = null;
            try
            {
                var observation = await entered[position].Task.WaitAsync(TestContext.CancellationToken);
                await gates[position].Entered.WaitAsync(TestContext.CancellationToken);
                reader = Task.Factory.StartNew(
                    () => index.Status,
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                var read = await reader.WaitAsync(TestContext.CancellationToken);
                Assert.IsFalse(exited[position].Task.IsCompleted,
                    "the second-thread read completed while the subscriber was held");
                Assert.IsGreaterThanOrEqualTo(observation.Change.Watch.StateVersion, observation.VisibleVersion);
                Assert.IsGreaterThanOrEqualTo(observation.Change.Watch.StateVersion, read.Watch.StateVersion);
                var rejection = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => observation.RejectedStop.WaitAsync(TestContext.CancellationToken));
                Assert.Contains("WatchStateChanged", rejection.Message);
            }
            finally
            {
                gates[position].Release();
                if (reader is not null)
                {
                    await reader.WaitAsync(TestContext.CancellationToken);
                }
                await operation.WaitAsync(TestContext.CancellationToken);
            }
        }

        index.WatchStateChanged += Observe;
        try
        {
            var start = Task.Run(() => index.StartWatchingAsync(Token), Token);
            await VerifyDeliveryAsync(0, start);
            var catchUp = harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());
            await VerifyDeliveryAsync(1, catchUp);
            Assert.AreEqual(WatchState.CaughtUp, harness.RootFor('T').Watch.State);
        }
        finally
        {
            foreach (var gate in gates)
            {
                gate.Release();
            }
            index.WatchStateChanged -= Observe;
        }
        await index.StopWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task ThrowingHandler_DoesNotKeepChangesFromOtherHandlersOrStopTheWatch()
    {
        using var harness = new WatchHarness('T');
        var index = harness.Index;
        index.WatchStateChanged += _ => throw new InvalidOperationException("a broken subscriber");
        var recorder = new WatchStateRecorder(index);

        await index.StartWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());
        await index.StopWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);

        AssertHistory(recorder, 'T', "CatchingUp:1", "CaughtUp:2", "NotStarted:3");
        Assert.IsEmpty(harness.Faults);
    }

    [TestMethod]
    public async Task Disposal_RaisesEachWatchedRootsLastChangeBeforeItReturns()
    {
        var harness = new WatchHarness('T', 'U');
        var recorder = new WatchStateRecorder(harness.Indices);
        await harness.IndexFor('T').StartWatchingAsync(Token).WaitAsync(TestContext.CancellationToken);
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());

        harness.Dispose();

        AssertHistory(recorder, 'T', "CatchingUp:1", "CaughtUp:2", "NotStarted:3");
        AssertHistory(recorder, 'U');
    }

    /// <summary>A consumer's view of one root that applies only states newer than the one it holds.</summary>
    sealed class VersionedRootState
    {
        public WatchState State { get; private set; }

        public long Version { get; private set; }

        public void Apply(WatchState state, long version)
        {
            if (version <= Version)
            {
                return;
            }

            State = state;
            Version = version;
        }
    }
}
