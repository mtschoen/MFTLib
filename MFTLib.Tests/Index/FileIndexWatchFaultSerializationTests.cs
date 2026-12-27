using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>One root's <see cref="FileIndex.WatchChanged" /> callbacks never overlap, even across a recovery.</summary>
[TestClass]
public class FileIndexWatchFaultSerializationTests
{
    public TestContext TestContext { get; set; } = null!;
    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task EventsAfterARecoveryFault_WaitForItsHandlerToReturn()
    {
        using var harness = await WatchHarness.StartedAsync('T', Token);
        // The volume reads ready, so the recovery re-attempts its failed scan once before it fails.
        harness.ScriptScans('T', new WatchHarnessScan(Failure: new IOException("the volume went away")),
            new WatchHarnessScan(Failure: new IOException("the volume is still away")));
        var index = harness.Index;
        var recoveryHandler = harness.TrackGate();
        var successorContended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        index.Hooks.WatchChangeDeliveryContended = () => successorContended.TrySetResult();
        index.OnWatchFault(fault =>
        {
            if (fault.Kind == WatchFaultKind.Recovery)
            {
                recoveryHandler.MarkEntered();
                recoveryHandler.WaitForRelease(Token);
            }
        });
        // Subscribed last, so it records an event only after the held handler returned for it.
        var recorder = new WatchStateRecorder(index);

        harness.Source.WatchFor('T').FailVolume(new IOException("T's journal wrapped"));
        await recoveryHandler.Entered.WaitAsync(Token);
        var start = index.StartWatchingAsync(Token);
        await successorContended.Task.WaitAsync(Token);

        Assert.IsFalse(start.IsCompleted, "the start delivers before it returns, so it waits behind the held handler");
        Assert.AreEqual(WatchFaultKind.Volume, recorder.StatesFor('T')[^1].Fault?.Kind);

        recoveryHandler.Release();
        await start.WaitAsync(Token);
        harness.Source.WatchFor('T').LoseChannel(new IOException("the successor's broker died"));
        await recorder.WaitForFaultAsync(WatchFaultKind.Channel, 'T');

        FileIndexWatchChangedTests.AssertHistory(recorder, 'T', "Recovering:2:Volume", "Faulted:3:Recovery",
            "CatchingUp:4", "Faulted:5:Channel");
    }
}
