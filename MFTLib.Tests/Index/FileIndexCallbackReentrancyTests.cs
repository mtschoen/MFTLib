using System.Reflection;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A <see cref="FileIndex.Changed" /> or <see cref="FileIndex.WatchFaulted" /> handler runs on a
///     root's pump, or on the scan operation that raised a lost catch-up, so a lifecycle call it
///     blocks on can wait for a pump that is itself blocked in a handler. Every such
///     call is rejected at entry whichever index it names. Each handler here catches the outcome
///     of its blocking call inside a bounded wait and reports it through a signal, so a regression
///     shows as a timeout and never as a hung suite. Ordering comes from <see cref="TestGate" />
///     signals; no clock, no sleeps.
/// </summary>
[TestClass]
public partial class FileIndexCallbackReentrancyTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task ChangedHandlerOnX_CallsStopOnY_ThrowsImmediately_YKeepsWatching()
    {
        using var harness = new WatchHarness('T', 'U');
        var index = harness.IndexFor('U');
        var outcome = NewSignal<Exception?>();
        OnChanged(harness, "t.txt", () => outcome.TrySetResult(BlockOn(() => index.StopWatchingAsync(CancellationToken.None))));
        await StartBothAsync(harness).WaitAsync(TestContext.CancellationToken);

        var consumed = harness.Source.WatchFor('T').Queue(WatchHarness.Batch(9, "t.txt", nextUsn: 300));
        var failure = await outcome.Task.WaitAsync(TestContext.CancellationToken);
        await consumed.WaitAsync(TestContext.CancellationToken);

        AssertRejected(failure, "StopWatchingAsync");
        Assert.AreEqual(0, harness.Source.WatchFor('U').DisposeCount, "Y's watch was not stopped");
        await harness.Source.WatchFor('U').Queue(WatchHarness.Batch(10, "u.txt", nextUsn: 300));
        Assert.Contains(change => change.Entry.Name == "u.txt", harness.Changes, "Y still applies batches");
        Assert.AreEqual(WatchState.CatchingUp, harness.RootFor('U').Watch.State);
    }

    [TestMethod]
    public async Task ChangedHandlerOnX_CallsStopOnItsOwnRoot_Throws()
    {
        using var harness = new WatchHarness('T', 'U');
        var index = harness.Index;
        var outcome = NewSignal<Exception?>();
        OnChanged(harness, "t.txt", () => outcome.TrySetResult(BlockOn(() => index.StopWatchingAsync(CancellationToken.None))));
        await StartBothAsync(harness).WaitAsync(TestContext.CancellationToken);

        var consumed = harness.Source.WatchFor('T').Queue(WatchHarness.Batch(9, "t.txt", nextUsn: 300));
        var failure = await outcome.Task.WaitAsync(TestContext.CancellationToken);
        await consumed.WaitAsync(TestContext.CancellationToken);

        AssertRejected(failure, "StopWatchingAsync");
        await harness.Source.WatchFor('T').Queue(WatchHarness.Batch(10, "t2.txt", nextUsn: 400));
        Assert.Contains(change => change.Entry.Name == "t2.txt", harness.Changes, "X's pump is still running");
    }

    [TestMethod]
    public async Task TwoHandlerCycle_EachStopsTheOtherIndex_BothRejected_NeitherWatchStopped()
    {
        using var harness = new WatchHarness('T', 'U');
        var indexT = harness.IndexFor('T');
        var indexU = harness.IndexFor('U');
        var tGate = harness.TrackGate();
        var uGate = harness.TrackGate();
        var tOutcome = NewSignal<Exception?>();
        var uOutcome = NewSignal<Exception?>();
        indexT.Changed += change =>
        {
            if (change.Entry.Name == "t.txt")
            {
                tGate.MarkEntered();
                tGate.WaitForRelease(TestContext.CancellationToken);
                tOutcome.TrySetResult(BlockOn(() => indexU.StopWatchingAsync(CancellationToken.None)));
            }
        };
        indexU.Changed += change =>
        {
            if (change.Entry.Name == "u.txt")
            {
                uGate.MarkEntered();
                uGate.WaitForRelease(TestContext.CancellationToken);
                uOutcome.TrySetResult(BlockOn(() => indexT.StopWatchingAsync(CancellationToken.None)));
            }
        };
        await StartBothAsync(harness).WaitAsync(TestContext.CancellationToken);
        var tConsumed = harness.Source.WatchFor('T').Queue(WatchHarness.Batch(9, "t.txt", nextUsn: 300));
        var uConsumed = harness.Source.WatchFor('U').Queue(WatchHarness.Batch(10, "u.txt", nextUsn: 300));
        await tGate.Entered.WaitAsync(TestContext.CancellationToken);
        await uGate.Entered.WaitAsync(TestContext.CancellationToken);

        tGate.Release();
        uGate.Release();

        AssertRejected(await tOutcome.Task.WaitAsync(TestContext.CancellationToken), "StopWatchingAsync");
        AssertRejected(await uOutcome.Task.WaitAsync(TestContext.CancellationToken), "StopWatchingAsync");
        await tConsumed.WaitAsync(TestContext.CancellationToken);
        await uConsumed.WaitAsync(TestContext.CancellationToken);
        await harness.Source.WatchFor('T').Queue(WatchHarness.Batch(11, "t2.txt", nextUsn: 400));
        await harness.Source.WatchFor('U').Queue(WatchHarness.Batch(12, "u2.txt", nextUsn: 400));
        Assert.Contains(change => change.Entry.Name == "t2.txt", harness.Changes, "both pumps continue");
        Assert.Contains(change => change.Entry.Name == "u2.txt", harness.Changes, "both pumps continue");
        Assert.AreEqual(0, harness.Source.WatchFor('T').DisposeCount, "T's watch was not stopped");
        Assert.AreEqual(0, harness.Source.WatchFor('U').DisposeCount, "U's watch was not stopped");
    }

    [TestMethod]
    [DataRow(nameof(FileIndex.RescanAsync), false, DisplayName = "WatchFaultedHandler_CallsRescanOfAnotherIndex_Throws")]
    [DataRow(nameof(FileIndex.StartWatchingAsync), true, DisplayName = "WatchFaultedHandler_CallsStartOfAnotherIndex_Throws")]
    public async Task WatchFaultedHandler_CallsALifecycleVerbOfAnotherIndex_Throws(string operation, bool callsStart)
    {
        using var harness = new WatchHarness('T', 'U');
        harness.HoldEveryRecovery();
        var index = harness.IndexFor('U');
        var outcome = NewSignal<Exception?>();
        OnRootFault(harness, () => outcome.TrySetResult(BlockOn(() => operation == nameof(FileIndex.RescanAsync)
            ? index.RescanAsync(CancellationToken.None)
            : index.StartWatchingAsync(CancellationToken.None))));
        await (callsStart
            ? harness.IndexFor('T').StartWatchingAsync(Token)
            : StartBothAsync(harness)).WaitAsync(TestContext.CancellationToken);

        harness.Source.WatchFor('T').FailVolume(new IOException("the volume went away"));

        AssertRejected(await outcome.Task.WaitAsync(TestContext.CancellationToken), operation);
        if (callsStart)
        {
            Assert.IsEmpty(harness.Source.TargetsFor('U'), "the rejected start never reached the source");
        }
    }

    [TestMethod]
    public async Task ChangedHandler_CallsDispose_Throws()
    {
        using var harness = new WatchHarness('T', 'U');
        var index = harness.Index;
        var outcome = NewSignal<Exception?>();
        OnChanged(harness, "t.txt", () => outcome.TrySetResult(BlockOn(() => index.DisposeAsync().AsTask())));
        await StartBothAsync(harness).WaitAsync(TestContext.CancellationToken);

        var consumed = harness.Source.WatchFor('T').Queue(WatchHarness.Batch(9, "t.txt", nextUsn: 300));

        AssertRejected(await outcome.Task.WaitAsync(TestContext.CancellationToken), "DisposeAsync");
        await consumed.WaitAsync(TestContext.CancellationToken);
        await harness.Source.WatchFor('U').Queue(WatchHarness.Batch(10, "u.txt", nextUsn: 300));
        Assert.Contains(change => change.Entry.Name == "u.txt", harness.Changes, "the index was not disposed");
    }

    [TestMethod]
    public async Task ChangedHandler_CallsUnsettledWaitForCatchUp_Throws()
    {
        using var harness = new WatchHarness('T', 'U');
        var index = harness.Index;
        var outcome = NewSignal<Exception?>();
        OnChanged(harness, "t.txt", () => outcome.TrySetResult(BlockOn(() => index.WaitForCatchUpAsync(CancellationToken.None))));
        await StartBothAsync(harness).WaitAsync(TestContext.CancellationToken);

        _ = harness.Source.WatchFor('T').Queue(WatchHarness.Batch(9, "t.txt", nextUsn: 300));

        AssertRejected(await outcome.Task.WaitAsync(TestContext.CancellationToken), "WaitForCatchUpAsync");
    }

    [TestMethod]
    public async Task ChangedHandler_CallsSettledWaitForCatchUp_ReturnsItsResult()
    {
        using var harness = new WatchHarness('T', 'U');
        var index = harness.Index;
        var outcome = NewSignal<(bool Settled, Exception? SingleFailure, Exception? BatchedFailure)>();
        OnChanged(harness, "t.txt", () =>
        {
            var single = index.WaitForCatchUpAsync(CancellationToken.None);
            var batched = index.WaitForCatchUpAsync(CancellationToken.None);
            outcome.TrySetResult((single.IsCompleted, BlockOn(() => single), BlockOn(() => batched)));
        });
        await StartBothAsync(harness).WaitAsync(TestContext.CancellationToken);
        await harness.Source.WatchFor('T').Queue(new VolumeCaughtUp());
        await index.WaitForCatchUpAsync(Token).WaitAsync(TestContext.CancellationToken);

        _ = harness.Source.WatchFor('T').Queue(WatchHarness.Batch(9, "t.txt", nextUsn: 300));

        var result = await outcome.Task.WaitAsync(TestContext.CancellationToken);
        Assert.IsTrue(result.Settled, "the wait was already settled when the handler asked");
        Assert.IsNull(result.SingleFailure);
        Assert.IsNull(result.BatchedFailure);
    }

    [TestMethod]
    public async Task ChangedHandler_EveryLifecycleEntryPoint_IsRejectedNamingItself()
    {
        using var harness = new WatchHarness('T', 'U');
        var index = harness.Index;
        var token = CancellationToken.None;
        // The scan's own start and stop reject a handler's call too, for a caller that reaches them past the index.
        var view = (FileIndex.IndexView)typeof(FileIndex)
            .GetField("_view", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(index)!;
        var scan = view.Scan;
        var calls = new (string Operation, Func<Task> Call)[]
        {
            ("StartWatchingAsync", () => index.StartWatchingAsync(token)),
            ("StopWatchingAsync", () => index.StopWatchingAsync(token)),
            ("RescanAsync", () => index.RescanAsync(token)),
            ("WaitForCatchUpAsync", () => index.WaitForCatchUpAsync(token)),
            ("DisposeAsync", () => index.DisposeAsync().AsTask()),
            ("StartWatchingAsync", () => scan.StartRootWatchingAsync(view, token)),
            ("StopWatchingAsync", () => scan.StopRootWatchingAsync(view, token))
        };
        var outcome = NewSignal<Exception?[]>();
        OnChanged(harness, "t.txt", () => outcome.TrySetResult([.. calls.Select(call => BlockOn(call.Call))]));
        await StartBothAsync(harness).WaitAsync(TestContext.CancellationToken);

        _ = harness.Source.WatchFor('T').Queue(WatchHarness.Batch(9, "t.txt", nextUsn: 300));

        var failures = await outcome.Task.WaitAsync(TestContext.CancellationToken);
        for (var position = 0; position < calls.Length; position++)
        {
            AssertRejected(failures[position], calls[position].Operation);
        }

        Assert.IsTrue(index.Status.Watch.IsRequested, "no rejected call withdrew the watch");
        Assert.AreEqual(1, harness.Source.TargetsFor('T').Count, "no rejected call started another watch");
    }

    [TestMethod]
    [DataRow(false, DisplayName = "CatchUpLostHandler_CallsRescanOfItsOwnIndex_Throws")]
    [DataRow(true, DisplayName = "CatchUpLostHandler_CallsRescanOfAnotherIndex_Throws")]
    public async Task CatchUpLostHandler_CallsRescan_Throws(bool ofAnotherIndex)
    {
        using var harness = new WatchHarness('T', 'U');
        var index = harness.Index;
        await index.StartWatchingAsync(Token);
        var target = ofAnotherIndex ? harness.IndexFor('U') : index;
        harness.ScriptScans('T', new WatchHarnessScan(CatchUpLoss: CatchUpLossTestSupport.StandardCatchUpLoss('T')));
        var outcome = NewSignal<Exception?>();
        index.WatchFaulted += fault =>
        {
            if (fault.Kind == WatchFaultKind.CatchUpLost)
            {
                outcome.TrySetResult(BlockOn(() => target.RescanAsync(CancellationToken.None)));
            }
        };

        await index.RescanAsync(Token).WaitAsync(TestContext.CancellationToken);

        AssertRejected(await outcome.Task.WaitAsync(TestContext.CancellationToken), "RescanAsync");
    }

    [TestMethod]
    public async Task MarkerSurvivesAwaitInsideHandler_StopStillRejected()
    {
        using var harness = new WatchHarness('T', 'U');
        var index = harness.Index;
        var completedGate = harness.TrackGate();
        completedGate.MarkEntered();
        var outcome = NewSignal<Exception?>();
        OnChanged(harness, "t.txt", () => outcome.TrySetResult(BlockOn(async () =>
        {
            await Task.Run(() => completedGate.Entered, TestContext.CancellationToken)
                .WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
            await index.StopWatchingAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        })));
        await StartBothAsync(harness).WaitAsync(TestContext.CancellationToken);

        _ = harness.Source.WatchFor('T').Queue(WatchHarness.Batch(9, "t.txt", nextUsn: 300));

        AssertRejected(await outcome.Task.WaitAsync(TestContext.CancellationToken), "StopWatchingAsync");
        Assert.AreEqual(0, harness.Source.WatchFor('U').DisposeCount);
    }

    [TestMethod]
    public async Task ChangedHandler_CallsWaitWhileDisposalBegins_GetsTheGuardException()
    {
        using var harness = new WatchHarness('T', 'U');
        var index = harness.Index;
        var materializing = harness.TrackGate();
        var outcome = NewSignal<Exception?>();
        Task? disposal = null;

        OnChanged(harness, "t.txt", () =>
        {
            materializing.MarkEntered();
            materializing.WaitForRelease(TestContext.CancellationToken);
            outcome.TrySetResult(BlockOn(() => index.WaitForCatchUpAsync(CancellationToken.None)));
        });
        await StartBothAsync(harness).WaitAsync(TestContext.CancellationToken);
        var consumed = harness.Source.WatchFor('T').Queue(
            WatchHarness.Batch(9, "t.txt", nextUsn: 300));
        try
        {
            await materializing.Entered.WaitAsync(TestContext.CancellationToken);
            disposal = index.DisposeAsync().AsTask();
            Assert.ThrowsExactly<ObjectDisposedException>(() => index.Status);
            Assert.IsFalse(disposal.IsCompleted, "disposal still waits for the held handler's pump");
            materializing.Release();
            AssertRejected(await outcome.Task.WaitAsync(TestContext.CancellationToken), "WaitForCatchUpAsync");
        }
        finally
        {
            materializing.Release();
            await consumed.WaitAsync(TestContext.CancellationToken);
            await (disposal ?? index.DisposeAsync().AsTask()).WaitAsync(TestContext.CancellationToken);
        }
    }

    [TestMethod]
    public async Task NestedDeliveryOnAnotherIndex_StillRejectsACallOnTheOuterIndex()
    {
        using var outer = new WatchHarness('T', 'U');
        using var inner = new WatchHarness('T', 'U');
        var outerIndex = outer.Index;
        var outcome = NewSignal<Exception?>();
        inner.Index.Changed += change =>
        {
            if (change.Entry.Name == "inner.txt")
            {
                outcome.TrySetResult(BlockOn(() => outerIndex.StopWatchingAsync(CancellationToken.None)));
            }
        };
        var innerIndex = inner.Index;
        OnChanged(outer, "t.txt", () =>
        {
            if (BlockOn(() => innerIndex.ApplyJournalEntriesAsync('T', [WatchHarness.Create(20, "inner.txt")],
                    new UsnJournalCursor(WatchHarness.JournalIdentifier, 500))) is { } failure)
            {
                outcome.TrySetException(failure);
            }
        });
        await StartBothAsync(outer).WaitAsync(TestContext.CancellationToken);

        _ = outer.Source.WatchFor('T').Queue(WatchHarness.Batch(9, "t.txt", nextUsn: 300));

        AssertRejected(await outcome.Task.WaitAsync(TestContext.CancellationToken), "StopWatchingAsync");
        Assert.AreEqual(0, outer.Source.WatchFor('U').DisposeCount);
    }

    [TestMethod]
    public async Task ChangedHandler_CallsLifecycleMethodsWhileTheIndexIsDisposing_GetsTheGuardException()
    {
        using var harness = new WatchHarness('T', 'U');
        var index = harness.Index;
        var gate = harness.TrackGate();
        var outcome = NewSignal<Exception?[]>();
        OnChanged(harness, "t.txt", () =>
        {
            gate.MarkEntered();
            gate.WaitForRelease(TestContext.CancellationToken);
            outcome.TrySetResult([
                BlockOn(() => index.WaitForCatchUpAsync(CancellationToken.None)),
                BlockOn(() => index.StartWatchingAsync(CancellationToken.None)),
                BlockOn(() => index.StopWatchingAsync(CancellationToken.None))
            ]);
        });
        await StartBothAsync(harness).WaitAsync(TestContext.CancellationToken);
        _ = harness.Source.WatchFor('T').Queue(WatchHarness.Batch(9, "t.txt", nextUsn: 300));
        await gate.Entered.WaitAsync(TestContext.CancellationToken);
        var disposal = index.DisposeAsync().AsTask();

        gate.Release();

        var failures = await outcome.Task.WaitAsync(TestContext.CancellationToken);
        AssertRejected(failures[0], "WaitForCatchUpAsync");
        AssertRejected(failures[1], "StartWatchingAsync");
        AssertRejected(failures[2], "StopWatchingAsync");
        await disposal.WaitAsync(TestContext.CancellationToken);
    }

    static TaskCompletionSource<T> NewSignal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    static async Task StartBothAsync(WatchHarness harness)
    {
        await harness.IndexFor('T').StartWatchingAsync(CancellationToken.None);
        await harness.IndexFor('U').StartWatchingAsync(CancellationToken.None);
    }

    static void OnChanged(WatchHarness harness, string fileName, Action handler)
    {
        harness.Index.Changed += change =>
        {
            if (change.Entry.Name == fileName)
            {
                handler();
            }
        };
    }

    static void OnRootFault(WatchHarness harness, Action handler)
    {
        harness.Index.WatchFaulted += fault =>
        {
            if (fault.Kind == WatchFaultKind.Volume && fault.Volume == new VolumeKey('T'))
            {
                handler();
            }
        };
    }

    /// <summary>
    ///     Runs the call the way a blocking handler would: waits for its task on the test token, and reports
    ///     the failure it ended with (including the test's cancellation when it never ended), or
    ///     null when it completed.
    /// </summary>
    Exception? BlockOn(Func<Task> call)
    {
        try
        {
            call().Wait(Token);
            return null;
        }
        catch (AggregateException failure)
        {
            return failure.InnerException;
        }
        catch (Exception failure)
        {
            return failure;
        }
    }

    static void AssertRejected(Exception? failure, string operation)
    {
        Assert.IsInstanceOfType<InvalidOperationException>(failure, $"{operation} was not rejected: {failure}");
        Assert.AreEqual(
            $"FileIndex.{operation} was called from inside a Changed, WatchFaulted or WatchStateChanged handler; it " +
            "can wait for a watch pump that is blocked in a handler. Queue the call to run after the handler " +
            "returns, for example with Task.Run.",
            failure.Message);
    }

}
