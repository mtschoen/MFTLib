using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
public partial class BrokerProcessTests
{
    internal static readonly UsnJournalCursor Armed = new(7, 1000);
    static readonly NtfsVolumeInformation Volume = new(1024 * 1000, 1024);
    [TestMethod]
    public async Task QueryVolume_ReturnsVolumeInformation()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryVolumeInformation = volume =>
            {
                Assert.AreEqual(new VolumeKey('D'), volume);
                return Volume;
            }
        }));

        var volume = await broker.Process.QueryVolumeAsync('d', CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual(Volume.MftValidDataLength, volume.MftValidDataLength);
        Assert.AreEqual(Volume.BytesPerFileRecordSegment, volume.BytesPerFileRecordSegment);
        Assert.AreEqual(Volume.MftRecordCount, volume.MftRecordCount);
    }

    [TestMethod]
    public async Task GrowUsnJournal_ReturnsSettings()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            GrowUsnJournal = (volume, maximumSize, allocationDelta, allowAboveMaximumRecommendedSize) =>
            {
                Assert.AreEqual(new VolumeKey('E'), volume);
                Assert.IsFalse(allowAboveMaximumRecommendedSize);
                return new UsnJournalGrowthResult
                {
                    Outcome = UsnJournalGrowthOutcome.GrewAsRequested,
                    RequestedMaximumSize = maximumSize,
                    MaximumRecommendedSize = 8L * 1024 * 1024 * 1024,
                    JournalSettings = new UsnJournalSettings { MaximumSize = maximumSize * 2, AllocationDelta = allocationDelta }
                };
            }
        }));

        var growth = await broker.Process.GrowUsnJournalAsync('E', new UsnJournalSettings { MaximumSize = 65536, AllocationDelta = 4096 }, false, CancellationToken.None)
            .WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual(UsnJournalGrowthOutcome.GrewAsRequested, growth.Outcome);
        Assert.AreEqual(65536L, growth.RequestedMaximumSize);
        Assert.AreEqual(8L * 1024 * 1024 * 1024, growth.MaximumRecommendedSize);
        Assert.AreEqual(131072L, growth.JournalSettings.MaximumSize);
        Assert.AreEqual(4096L, growth.JournalSettings.AllocationDelta);
    }

    [TestMethod]
    public async Task QueryVolume_HostError_ThrowsInvalidOperationWithMessage()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryVolumeInformation = _ => throw new UnauthorizedAccessException("access denied")
        }));

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            broker.Process.QueryVolumeAsync('C', CancellationToken.None).WaitAsync(TestContext.CancellationToken));

        Assert.AreEqual("access denied", exception.Message);
    }

    [TestMethod]
    public async Task ControlRequestIds_CancelledWaitDropsLateReply_NextRequestSucceeds()
    {
        var gate = new TestGate();
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryVolumeInformation = volume =>
            {
                if (volume != 'C')
                {
                    return Volume with { MftValidDataLength = 2048 * 1000 };
                }

                gate.MarkEntered();
                gate.WaitForRelease(TestContext.CancellationToken);
                return Volume;
            }
        }));
        using var cancellation = new CancellationTokenSource();

        var first = broker.Process.QueryVolumeAsync('C', cancellation.Token);
        await gate.Entered.WaitAsync(TestContext.CancellationToken);
        await cancellation.CancelAsync();
        await AssertCancelledAsync(first);
        gate.Release();
        var second = await broker.Process.QueryVolumeAsync('D', CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual(2048L * 1000, second.MftValidDataLength, "The late reply to C must not answer D.");
        Assert.IsFalse(broker.Process.Ended.IsCompleted);
    }

    [TestMethod]
    public async Task HarnessHoldWrites_HoldsHostControlReplyUntilReleased()
    {
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(), new BrokerTestHarnessOptions
        {
            TimeProvider = new FakeTimeProvider(),
            HoldWrites = pipeName =>
            {
                if (pipeName != "control")
                {
                    return Task.CompletedTask;
                }

                attempted.TrySetResult();
                return release.Task;
            }
        });

        var query = broker.Process.QueryVolumeAsync('C', CancellationToken.None);
        await attempted.Task.WaitAsync(TestContext.CancellationToken);
        Assert.IsFalse(query.IsCompleted, "The host's reply is held.");
        release.SetResult();

        Assert.AreEqual(Volume.MftRecordCount, (await query.WaitAsync(TestContext.CancellationToken)).MftRecordCount);
    }

    [TestMethod]
    public async Task RequestIds_ReleasedOnProcessEnd()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var first = broker.Process.QueryVolumeAsync('C', CancellationToken.None);
        await broker.ReadRequestAsync();
        using var cancellation = new CancellationTokenSource();
        var abandoned = broker.Process.QueryVolumeAsync('D', cancellation.Token);
        await broker.ReadRequestAsync();
        await cancellation.CancelAsync();
        await AssertCancelledAsync(abandoned);
        Assert.AreEqual(2, broker.Process.Hooks.PendingRequestCount, "A cancelled wait keeps its id until its reply.");

        await broker.CloseControlAsync();
        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => first.WaitAsync(TestContext.CancellationToken));

        Assert.IsNull(lost.Volume);
        Assert.AreEqual(0, broker.Process.Hooks.PendingRequestCount);
    }

    [TestMethod]
    public async Task ControlWrite_CancelledMidFrame_FinishesFrame_NextRequestSucceeds()
    {
        var control = new SplitFrameWrite(splitWriteNumber: 1);
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new() { QueryVolumeInformation = _ => Volume }),
            wrapClientStream: (name, stream) => name == "control" ? control.Wrap(stream) : stream);
        using var cancellation = new CancellationTokenSource();

        var held = broker.Process.QueryVolumeAsync('C', cancellation.Token);
        await control.Gate.Entered.WaitAsync(TestContext.CancellationToken);
        await cancellation.CancelAsync();
        control.Gate.Release();
        await AssertCancelledAsync(held);
        var next = await broker.Process.QueryVolumeAsync('D', CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual(Volume.MftRecordCount, next.MftRecordCount);
        Assert.IsFalse(broker.Process.Ended.IsCompleted, "A frame finished after its caller cancelled leaves the pipe usable.");
    }

    [TestMethod]
    public async Task ControlWrite_FailsMidFrame_EndsProcessLoudly()
    {
        var gate = new TestGate();
        var control = new SplitFrameWrite(splitWriteNumber: 2, failAfterPrefix: true);
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryVolumeInformation = _ =>
            {
                gate.MarkEntered();
                gate.WaitForRelease(TestContext.CancellationToken);
                return Volume;
            }
        }),
            wrapClientStream: (name, stream) => name == "control" ? control.Wrap(stream) : stream);
        try
        {
            var pending = broker.Process.QueryVolumeAsync('C', CancellationToken.None);
            await gate.Entered.WaitAsync(TestContext.CancellationToken);
            var failing = broker.Process.QueryVolumeAsync('D', CancellationToken.None);

            await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => failing.WaitAsync(TestContext.CancellationToken));
            await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => pending.WaitAsync(TestContext.CancellationToken));
            Assert.IsTrue(control.Gate.Entered.IsCompleted);
            await broker.Process.Ended.WaitAsync(TestContext.CancellationToken);
            Assert.Contains("could not be written", await broker.Process.Ended.WaitAsync(TestContext.CancellationToken));
        }
        finally
        {
            gate.Release();
        }

        // The host read the prefix of a frame whose rest never came, which fails its session; like a
        // broker process that exits, that reaches the client only as closed pipes, never as a throw.
        await broker.Process.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task Dispose_EndsHost()
    {
        var watchCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watching = new TestGate();
        var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            WatchVolume = (_, _, _, cancellationToken) =>
                WatchUntilCancelledAsync(watching, watchCancelled, cancellationToken, TestContext.CancellationToken)
        }));
        try
        {
            await using var channel = await broker.Process.OpenChannelAsync('C',
                    BrokerFrame.StartWatch(Armed), CancellationToken.None)
                .WaitAsync(TestContext.CancellationToken);
            await watching.Entered.WaitAsync(TestContext.CancellationToken);
        }
        finally
        {
            await broker.DisposeAsync();
        }

        Assert.IsTrue(watchCancelled.Task.IsCompleted, "Disposal returns only after the host ended its channels.");
        await broker.Process.Ended.WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task LaunchAsync_LaunchDeclined_Throws()
    {
        PipeNames.InconclusiveWhenBrokerFrameNameExceedsBudget();
        var exception = await Assert.ThrowsExactlyAsync<BrokerLaunchDeclinedException>(() =>
            BrokerProcess.LaunchAsync(_ => false, null, NoScanBlockSections.Factory, CancellationToken.None));

        Assert.Contains("declined", exception.Message);
    }

    [TestMethod]
    public async Task OpenChannelAsync_TwoSameVolumeChannels_ProduceDistinctValidHexPipeNames()
    {
        var connectedPipes = new List<string>();
        await using var broker = new InProcessBroker(
            BrokerHostFactory.Create(new()
            {
                WatchVolume = (_, _, _, _) => AsyncEnumerable.Empty<(UsnJournalEntry[], UsnJournalCursor)>()
            }),
            wrapConnector: inner => (pipeName, cancellationToken) =>
            {
                lock (connectedPipes)
                {
                    connectedPipes.Add(pipeName);
                }

                return inner(pipeName, cancellationToken);
            });

        await using var first = await broker.Process.OpenChannelAsync('C',
                BrokerFrame.StartWatch(Armed), CancellationToken.None)
            .WaitAsync(TestContext.CancellationToken);
        await using var second = await broker.Process.OpenChannelAsync('C',
                BrokerFrame.StartWatch(Armed), CancellationToken.None)
            .WaitAsync(TestContext.CancellationToken);

        Assert.HasCount(2, connectedPipes);
        Assert.AreNotEqual(connectedPipes[0], connectedPipes[1]);
        foreach (var pipeName in connectedPipes)
        {
            Assert.AreEqual(pipeName, BrokerFrame.OpenChannel(1, 'C', pipeName).RequirePipeName());
        }
    }

    // A cancelled wait may surface as OperationCanceledException or its TaskCanceledException subtype.
    async Task AssertCancelledAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TestContext.CancellationToken);
        }
        catch (OperationCanceledException) when (!TestContext.CancellationToken.IsCancellationRequested)
        {
            return;
        }

        Assert.Fail("Expected the task to be cancelled.");
    }

    static async IAsyncEnumerable<(UsnJournalEntry[] Entries, UsnJournalCursor Cursor)> WatchUntilCancelledAsync(
        TestGate watching, TaskCompletionSource cancelled,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken,
        CancellationToken testToken)
    {
        watching.MarkEntered();
        try
        {
            await CancellationWaits.UntilCancelledAsync(cancellationToken).WaitAsync(testToken);
        }
        finally
        {
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled.TrySetResult();
            }
        }

        yield break;
    }
}
