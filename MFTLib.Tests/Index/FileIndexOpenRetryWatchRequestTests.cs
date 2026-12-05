using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.CatchUpLossTestSupport;

namespace MFTLib.Tests.Index;

/// <summary>
///     A second index on a volume scan whose first index opened with no block can request a watch while
///     the second index's own open is retrying a lost catch-up. When the retry holds, the root is no
///     longer retrying: it must not read <see cref="WatchState.Recovering" />. The requester receives each
///     loss proven after its request, behind the state change it caused, and the retry ends on every exit.
/// </summary>
[TestClass]
public sealed class FileIndexOpenRetryWatchRequestTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task Open_WatchRequestedByASiblingDuringALostCatchUpRetry_RootIsNotLeftRecovering()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        var production = 0;
        Func<TestGate> holdProduction = fixture.HoldProduction;
        var thirdEntered = new TaskCompletionSource<TestGate>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BeforeProduction = () =>
        {
            production++;
            if (production == 1)
            {
                throw new IOException("first open produced no block");
            }

            if (production == 3)
            {
                thirdEntered.SetResult(holdProduction());
            }
        };
        fixture.CatchUpLoss = () => production is 2 or 3 ? StandardCatchUpLoss('T') : null;

        await using var blockless = await fixture.OpenAsync(fixture.Volume, Token);
        Assert.AreEqual(RootState.Failed, blockless.Status.State);
        var recorder = new WatchStateRecorder(blockless);

        var opening = fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), Token);
        FileIndex? opened = null;
        TestGate? third = null;
        try
        {
            third = await thirdEntered.Task.WaitAsync(HangGuard, Token);
            await third.Entered.WaitAsync(HangGuard, Token);
            var start = blockless.StartWatchingAsync(Token);
            third.Release();
            opened = await opening.WaitAsync(HangGuard, Token);
            Assert.AreEqual(RootOperationOutcome.Succeeded, (await start.WaitAsync(HangGuard, Token)).Outcome);

            Assert.AreEqual(4, production);
            Assert.AreNotEqual(WatchState.Recovering, blockless.Status.Watch.State,
                "no scan is retrying once the open settled");
            Assert.AreEqual(RootOperationOutcome.Succeeded,
                (await blockless.WaitForCatchUpAsync(Token).WaitAsync(HangGuard, Token)).Outcome);
            AssertOnlyTheSecondLossReachedTheRequester(recorder);
        }
        finally
        {
            third?.Release();
            if (opened is not null)
            {
                await opened.DisposeAsync();
            }
        }
    }

    /// <summary>
    ///     The retry that follows the requester's loss ends without publishing: its producer returns no block,
    ///     or its publish throws. Either way the scan operation is over, so the root no longer reads
    ///     <see cref="WatchState.Recovering" />, and a catch-up wait follows the refused start rather than the
    ///     retried loss.
    /// </summary>
    [TestMethod]
    [DataRow(false, DisplayName = "the producer returns no block")]
    [DataRow(true, DisplayName = "the publish throws")]
    public async Task Open_SiblingRequestsDuringARetryThatEndsWithoutPublishing_RetryEnds(bool publishThrows)
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        var production = 0;
        Func<TestGate> holdProduction = fixture.HoldProduction;
        var thirdEntered = new TaskCompletionSource<TestGate>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BeforeProduction = () =>
        {
            production++;
            switch (production)
            {
                case 1:
                    throw new IOException("first open produced no block");
                case 3:
                    thirdEntered.SetResult(holdProduction());
                    break;
                case 4 when !publishThrows:
                    throw new IOException("the last retry produced no block");
            }
        };
        fixture.CatchUpLoss = () => production is 2 or 3 ? StandardCatchUpLoss('T') : null;

        await using var blockless = await fixture.OpenAsync(fixture.Volume, Token);
        Assert.AreEqual(RootState.Failed, blockless.Status.State);
        var publishes = 0;
        blockless.Hooks.PublishInsideWriteGate = () =>
        {
            if (++publishes == 3 && publishThrows)
            {
                throw new IOException("the last retry's publish failed");
            }
        };
        var recorder = new WatchStateRecorder(blockless);

        var opening = fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), Token);
        FileIndex? opened = null;
        TestGate? third = null;
        try
        {
            third = await thirdEntered.Task.WaitAsync(HangGuard, Token);
            await third.Entered.WaitAsync(HangGuard, Token);
            var start = blockless.StartWatchingAsync(Token);
            third.Release();
            if (publishThrows)
            {
                await Assert.ThrowsExactlyAsync<IOException>(() => opening.WaitAsync(HangGuard, Token));
            }
            else
            {
                opened = await opening.WaitAsync(HangGuard, Token);
            }

            var started = await start.WaitAsync(HangGuard, Token);

            Assert.AreEqual(4, production);
            Assert.AreEqual(RootOperationOutcome.Failed, started.Outcome, "the lost block in place cannot be resumed");
            Assert.AreNotEqual(WatchState.Recovering, blockless.Status.Watch.State,
                "no scan is retrying once the open's scan operation ended");
            var wait = await blockless.WaitForCatchUpAsync(Token).WaitAsync(HangGuard, Token);
            Assert.AreEqual(RootOperationOutcome.Failed, wait.Outcome);
            Assert.IsNotInstanceOfType<JournalCatchUpLostException>(wait.Failure,
                "the wait follows the refused start, not the retried loss");
            AssertOnlyTheSecondLossReachedTheRequester(recorder);
        }
        finally
        {
            third?.Release();
            if (opened is not null)
            {
                await opened.DisposeAsync();
            }
        }
    }

    /// <summary>
    ///     The first loss was proven before the sibling requested the watch, so only the second reaches it,
    ///     and the state change that loss caused is delivered before the fault.
    /// </summary>
    static void AssertOnlyTheSecondLossReachedTheRequester(WatchStateRecorder recorder)
    {
        var events = recorder.EventsFor('T');
        var losses = events.OfType<WatchFault>().Where(fault => fault.Kind == WatchFaultKind.CatchUpLost).ToList();
        Assert.HasCount(1, losses, "only the loss proven after the request reaches the requester");
        var loss = (JournalCatchUpLostException)losses[0].Exception;
        Assert.IsFalse(loss.IsRecoveryStopped);
        Assert.Contains("(2 in a row)", loss.Message);
        var faultAt = events.ToList().IndexOf(losses[0]);
        var stateAt = events.ToList().FindIndex(item =>
            item is WatchStateChange { Watch.State: WatchState.Recovering } change &&
            ReferenceEquals(change.Fault?.Exception, loss));
        Assert.IsGreaterThanOrEqualTo(0, stateAt, "the loss moved the requester's root to Recovering");
        Assert.IsLessThan(faultAt, stateAt, "the state change is delivered before the fault");
    }
}
