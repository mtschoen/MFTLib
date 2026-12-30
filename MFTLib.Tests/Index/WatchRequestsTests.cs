using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     The watch request and fault bookkeeping on its own, one plain call at a time. The single test thread stands
///     in for the state lock its callers hold.
/// </summary>
[TestClass]
public sealed class WatchRequestsTests
{
    public TestContext TestContext { get; set; } = null!;
    CancellationToken Token => TestContext.CancellationToken;

    static readonly IOException FirstFailure = new("first");
    static readonly IOException SecondFailure = new("second");

    readonly WatchRequests _requests = new();
    readonly IndexView _view = NewView();
    readonly IndexView _sibling = NewView();

    // The bookkeeping reads only a view's own records, never its index.
    static IndexView NewView() => new(null!, new ResolvedRoot
    {
        Root = new VolumeKey('T'),
        RootDirectory = TestRootDirectory.For('T'),
        Kind = RootKind.DirectoryWalk
    });

    // The bookkeeping compares generations only, never the block the watch was armed on.
    static WatchInstance NewInstance(long generation) =>
        new(new VolumeKey('T'), generation, null!, null, CancellationToken.None);

    static WatchFault Fault(Exception exception, WatchFaultKind kind = WatchFaultKind.Volume) =>
        new(kind, new VolumeKey('T'), exception);

    (WatchRequest Request, PendingStart Pending) AdmitPending(IndexView view, CancellationToken cancellationToken)
    {
        var request = _requests.AdmitLocked(view);
        var start = _requests.JoinOrOpenAttemptLocked(out _);
        return (request, WatchRequests.AddPendingStartLocked(request, start, cancellationToken));
    }

    [TestMethod]
    public void Admit_JoinsTheCurrentRequest_AndAdmitsANewOneAfterAWithdrawal()
    {
        Assert.IsFalse(_requests.AnyLocked);
        WatchRequests.RecordWithdrawalDrainLocked(_view, Task.CompletedTask);

        var first = _requests.AdmitLocked(_view);

        Assert.AreSame(first, _requests.AdmitLocked(_view));
        Assert.IsTrue(_requests.AnyLocked);
        Assert.IsTrue(_requests.IsRequestedLocked(_view));
        Assert.IsFalse(_requests.IsRequestedLocked(_sibling));
        Assert.IsNull(_view.WithdrawalDrain, "a requesting view has no earlier withdrawal to follow");

        Assert.IsTrue(_requests.WithdrawLocked(_view, out _));
        Assert.AreNotSame(first, _requests.AdmitLocked(_view));
    }

    [TestMethod]
    public void Admit_ADisposedView_ThrowsAndRecordsNothing()
    {
        _view.MarkDisposedLocked();

        Assert.ThrowsExactly<OperationCanceledException>(() => _requests.AdmitLocked(_view));

        Assert.IsFalse(_requests.AnyLocked);
    }

    [TestMethod]
    public void JoinOrOpenAttempt_JoinsUntilTheAttemptIsDetached()
    {
        _requests.AdmitLocked(_view);
        Assert.IsNull(_requests.AttemptLocked);

        var first = _requests.JoinOrOpenAttemptLocked(out var opened);
        Assert.IsTrue(opened);
        Assert.AreSame(first, _requests.JoinOrOpenAttemptLocked(out opened));
        Assert.IsFalse(opened);
        Assert.AreSame(first, _requests.AttemptLocked);

        _requests.DetachAttemptLocked(null);
        _requests.DetachAttemptLocked(new ConsumerStart());
        Assert.IsTrue(_requests.IsCurrentAttemptLocked(first), "only the attempt itself detaches it");

        _requests.DetachAttemptLocked(first);
        Assert.IsFalse(_requests.IsCurrentAttemptLocked(first));
        Assert.AreNotSame(first, _requests.JoinOrOpenAttemptLocked(out opened));
        Assert.IsTrue(opened);
    }

    [TestMethod]
    public void IsCurrentAttempt_NeedsARequest()
    {
        var start = _requests.JoinOrOpenAttemptLocked(out _);
        Assert.IsFalse(_requests.IsCurrentAttemptLocked(start));

        _requests.AdmitLocked(_view);

        Assert.IsTrue(_requests.IsCurrentAttemptLocked(start));
        Assert.IsFalse(_requests.IsCurrentAttemptLocked(null));
    }

    [TestMethod]
    public void IsAwaited_ReadsEachCallersTokenAndItsViewsDisposal()
    {
        using var cancellation = new CancellationTokenSource();
        var (_, pending) = AdmitPending(_view, cancellation.Token);
        AdmitPending(_sibling, Token);
        var start = pending.Attempt;
        Assert.IsFalse(_requests.IsAwaitedLocked(new ConsumerStart()));

        cancellation.Cancel();
        Assert.IsTrue(_requests.IsAwaitedLocked(start), "the sibling still waits");

        _sibling.MarkDisposedLocked();
        Assert.IsFalse(_requests.IsAwaitedLocked(start), "no cleanup has run, and nobody waits");
    }

    [TestMethod]
    public void SettleReadyStart_MarksOnlyTheRequestThatIsStillCurrent()
    {
        var (request, pending) = AdmitPending(_view, Token);
        Assert.IsTrue(_requests.SettleReadyStartLocked(_view, request, pending));
        Assert.IsTrue(request.HasSettledStart);
        Assert.IsEmpty(request.PendingStarts);

        _requests.WithdrawLocked(_view, out _);
        var (withdrawn, late) = AdmitPending(_view, Token);
        _requests.WithdrawLocked(_view, out _);
        Assert.IsFalse(_requests.SettleReadyStartLocked(_view, withdrawn, late), "withdrawn");
        _requests.AdmitLocked(_view);
        Assert.IsFalse(_requests.SettleReadyStartLocked(_view, withdrawn, late), "replaced");
        Assert.IsFalse(withdrawn.HasSettledStart);

        var (disposed, last) = AdmitPending(_sibling, Token);
        _sibling.MarkDisposedLocked();
        Assert.IsFalse(_requests.SettleReadyStartLocked(_sibling, disposed, last), "disposed");
        Assert.IsEmpty(disposed.PendingStarts);
    }

    [TestMethod]
    public void WithdrawCancelledStart_GoesOnOnlyForTheLastPendingStartOfAnUnsettledRequest()
    {
        var (request, first) = AdmitPending(_view, new CancellationToken(canceled: true));
        var (_, second) = AdmitPending(_view, Token);

        Assert.IsFalse(_requests.WithdrawCancelledStartLocked(_view, request, first), "a sibling start remains");
        Assert.HasCount(1, request.PendingStarts);
        Assert.IsTrue(_requests.WithdrawCancelledStartLocked(_view, request, second));
        Assert.IsTrue(_requests.IsRequestedLocked(_view), "the withdrawal itself is the caller's next step");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void WithdrawCancelledStart_AfterAnyStartSettled_KeepsTheRequestUnlessTheViewIsDisposed(bool disposed)
    {
        var (request, failed) = AdmitPending(_view, Token);
        WatchRequests.SettleStartLocked(request, failed);
        Assert.IsTrue(request.HasSettledStart);
        Assert.IsEmpty(request.PendingStarts);
        var (_, cancelled) = AdmitPending(_view, Token);
        if (disposed)
        {
            _view.MarkDisposedLocked();
        }

        Assert.AreEqual(disposed, _requests.WithdrawCancelledStartLocked(_view, request, cancelled));
    }

    [TestMethod]
    public void WithdrawCancelledStart_OfAnOlderRequest_LeavesItsReplacementAndFollowsAnEarlierWithdrawal()
    {
        var (older, pending) = AdmitPending(_view, Token);
        _requests.WithdrawLocked(_view, out _);
        Assert.IsTrue(_requests.WithdrawCancelledStartLocked(_view, older, pending), "already withdrawn");

        _requests.AdmitLocked(_view);
        _view.MarkDisposedLocked();
        Assert.IsFalse(_requests.WithdrawCancelledStartLocked(_view, older, pending),
            "a replacement stays, even on a disposed view");
    }

    [TestMethod]
    public void Withdraw_TakesTheFaultAndForgetsTheDrainOnlyWhenItLeavesOtherRequests()
    {
        _requests.AdmitLocked(_view);
        _requests.AdmitLocked(_sibling);
        _requests.RecordFaultLocked(Fault(FirstFailure), NewInstance(1));
        WatchRequests.RecordWithdrawalDrainLocked(_view, Task.CompletedTask);

        Assert.IsTrue(_requests.WithdrawLocked(_view, out var taken));
        Assert.AreSame(FirstFailure, taken);
        Assert.IsNull(_view.OutstandingFault);
        Assert.IsNull(_view.WithdrawalDrain);
        Assert.AreSame(FirstFailure, _sibling.OutstandingFault, "the other view keeps its own copy");

        var drain = new TaskCompletionSource().Task;
        WatchRequests.RecordWithdrawalDrainLocked(_view, drain);
        Assert.IsFalse(_requests.WithdrawLocked(_view, out taken), "a second withdrawal finds no request");
        Assert.IsNull(taken);
        Assert.AreSame(drain, _view.WithdrawalDrain, "it follows the earlier withdrawal's drain");
    }

    [TestMethod]
    public void Clear_KeepsTheAttempt_AndWithdrawEveryClosesIt()
    {
        var start = AdmitPending(_view, Token).Pending.Attempt;

        _requests.ClearLocked();
        Assert.IsFalse(_requests.AnyLocked);
        Assert.AreSame(start, _requests.AttemptLocked);

        _requests.AdmitLocked(_view);
        _requests.WithdrawEveryLocked();
        Assert.IsFalse(_requests.AnyLocked);
        Assert.IsNull(_requests.AttemptLocked);
    }

    [TestMethod]
    public void RecordFault_KeepsTheFirstFaultOfAGeneration_AndALaterGenerationReplacesIt()
    {
        _requests.AdmitLocked(_view);
        _requests.RecordFaultLocked(Fault(FirstFailure), NewInstance(1));
        _requests.RecordFaultLocked(Fault(SecondFailure), NewInstance(1));
        Assert.AreSame(FirstFailure, _view.OutstandingFault);
        _requests.RecordFaultLocked(Fault(SecondFailure), null);
        Assert.AreSame(FirstFailure, _view.OutstandingFault, "a fault with no watch does not replace one");

        _requests.RecordFaultLocked(Fault(SecondFailure), NewInstance(2));
        Assert.AreSame(SecondFailure, _view.OutstandingFault);
        _requests.RecordFaultLocked(Fault(FirstFailure, WatchFaultKind.RescanRestart), NewInstance(2));
        Assert.AreSame(FirstFailure, _view.OutstandingFault, "a failed rescan restart always replaces");
        Assert.IsNull(_sibling.OutstandingFault, "only a requesting view records the fault");
    }

    [TestMethod]
    public void RecordSubscriberFault_IsFirstOncePerGeneration_AndKeptWhileRequestedOrDraining()
    {
        var instance = NewInstance(1);
        Assert.IsTrue(_requests.RecordSubscriberFaultLocked(_view, instance, FirstFailure));
        Assert.IsNull(_view.OutstandingFault, "nothing would return it");

        _requests.AdmitLocked(_view);
        Assert.IsFalse(_requests.RecordSubscriberFaultLocked(_view, instance, SecondFailure));
        Assert.AreSame(SecondFailure, _view.OutstandingFault);
        Assert.IsTrue(_requests.RecordSubscriberFaultLocked(_view, NewInstance(2), FirstFailure));

        _requests.WithdrawLocked(_view, out _);
        WatchRequests.RecordStopDrainGenerationLocked(_view, 2);
        Assert.IsTrue(_requests.RecordSubscriberFaultLocked(_view, NewInstance(3), FirstFailure));
        Assert.IsNull(_view.OutstandingFault, "the stop drains another watch");
        _requests.RecordSubscriberFaultLocked(_view, NewInstance(2), SecondFailure);
        Assert.AreSame(SecondFailure, WatchRequests.TakeFaultLocked(_view));
        Assert.IsNull(WatchRequests.TakeFaultLocked(_view));
    }

    [TestMethod]
    public void ResolveRecoveredFault_LeavesOtherFaults_AndClearFaultsLeavesNone()
    {
        _requests.AdmitLocked(_view);
        _requests.RecordFaultLocked(Fault(FirstFailure), NewInstance(1));
        _requests.AdmitLocked(_sibling);
        _requests.RecordSubscriberFaultLocked(_sibling, NewInstance(1), SecondFailure);
        IndexView[] views = [_view, _sibling];

        WatchRequests.ResolveRecoveredFaultLocked(views, FirstFailure);
        Assert.IsNull(_view.OutstandingFault);
        Assert.AreSame(SecondFailure, _sibling.OutstandingFault);

        WatchRequests.ClearFaultsLocked(views);
        Assert.IsNull(_sibling.OutstandingFault);
    }
}
