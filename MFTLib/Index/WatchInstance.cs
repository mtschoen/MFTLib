namespace MFTLib.Index;

/// <summary>
///     <c>Starting</c>: the source has been invoked and has not
///     returned a handle yet. <c>Running</c>: the handle is published
///     and the pump is scheduled. A fault is not a lifecycle state: the
///     instance's catch-up slot is its one record
///     (<see cref="WatchInstance.IsFaulted" />).
/// </summary>
internal enum WatchInstanceState
{
    Starting,
    Running,

    /// <summary>Stopped or superseded; teardown is in progress.</summary>
    Retiring
}

/// <summary>
///     One start of one root's watch, with its own identity: the object reference, plus
///     <see cref="Generation" /> for diagnostics. Every effect its pump has is conditioned on
///     the instance still being its root's <see cref="ScanWatch.Current" />, so a retiring
///     pump never touches its successor's block or state.
/// </summary>
internal sealed class WatchInstance
{
    readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly CancellationTokenRegistration _disposalLink;

    public WatchInstance(RootKey root, long generation, RootBlock armedBlock,
        TaskCompletionSource? catchUpWaiter, CancellationToken disposalToken)
    {
        Root = root;
        Generation = generation;
        ArmedBlock = armedBlock;
        CatchUp = new WatchCatchUpSlot(catchUpWaiter);

        // Linked by hand rather than through CreateLinkedTokenSource, so the link can be
        // removed when the instance drains without disposing the source: a stop that decided
        // to cancel this instance under the state lock cancels it after releasing that lock,
        // and a disposed source would answer it with an exception.
        _disposalLink = disposalToken.UnsafeRegister(
            static state => (state as CancellationTokenSource)?.Cancel(), StartCancellation);
    }

    public RootKey Root { get; }

    public long Generation { get; }

    /// <summary>The block the watch was started from. A batch applies only while it is still published.</summary>
    public RootBlock ArmedBlock { get; }

    /// <summary>Cancels the source's start. Cancelled by the index's disposal as well.</summary>
    public CancellationTokenSource StartCancellation { get; } = new();

    /// <summary>Ends the pump's read, which is how a stop ends a running watch.</summary>
    public CancellationTokenSource PumpStop { get; } = new();

    public WatchInstanceState State = WatchInstanceState.Starting;

    /// <summary>
    ///     The fault that ended this instance's pump, set under the state lock at settlement. A
    ///     recovery that restarts the root resolves it once the restarted watch catches up.
    /// </summary>
    public Exception? Fault { get; set; }

    /// <summary>
    ///     The faulted predecessor's <see cref="Fault" /> when an automatic recovery started this
    ///     instance; reaching <see cref="WatchState.CaughtUp" /> resolves it on every view.
    /// </summary>
    public Exception? RecoveredFault { get; init; }

    public WatchCatchUpSlot CatchUp { get; }

    /// <summary>The most recent replay sample for this instance, read and written under the state lock.</summary>
    public double? CatchUpFraction { get; set; }

    /// <summary>
    ///     The catch-up slot is the one record of the instance's fault: a pump fault marks it, and so does a
    ///     manual rescan's failed restart and a failed start. Read under the state lock.
    /// </summary>
    public bool IsFaulted => CatchUp.State == WatchState.Faulted;

    /// <summary>
    ///     Set under the state lock when the pump read the fault that ends it, before the journal check that
    ///     precedes the fault's settlement, so a start in between does not join a watch that is already over.
    /// </summary>
    public bool HasPumpEnded { get; set; }

    /// <summary>A running instance whose pump has not ended. Read under the state lock.</summary>
    /// <remarks>
    ///     A running, unfaulted instance is its root's <see cref="ScanWatch.Current" /> one, and the block it was
    ///     armed on is the published one, so no caller checks either beside this. Only the current instance starts
    ///     running, retiring it leaves this state, and a commit retires it in the state-lock section that replaces
    ///     the block. Between the end of its pump and the settlement of its fault the same holds while the
    ///     instance is still current.
    /// </remarks>
    public bool IsHealthyRunning => State == WatchInstanceState.Running && !IsFaulted && !HasPumpEnded;

    /// <summary>
    ///     Completes when teardown has finished: the source's start has returned, any handle
    ///     is disposed, and the pump has returned. It never faults.
    /// </summary>
    public Task Drained => _drained.Task;

    /// <summary>
    ///     Cancels the start and the pump. Neither source is ever disposed, so this is safe
    ///     from any thread at any point in the instance's life. Called outside the state lock,
    ///     because cancelling runs the source's callbacks.
    /// </summary>
    public void RequestStop()
    {
        StartCancellation.Cancel();
        PumpStop.Cancel();
    }

    public void CompleteDrain()
    {
        _disposalLink.Dispose();
        _drained.TrySetResult();
    }
}
