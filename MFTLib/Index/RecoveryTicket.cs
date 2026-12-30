using System.Threading.Channels;

namespace MFTLib.Index;

/// <summary>
///     One queued recovery of a root: the faulted instance and the block it was
///     armed from, which the recovery revalidates once it holds the root's lifecycle gate, and
///     a cancellation source that the index's disposal cancels. Its completion never faults and
///     completes its continuations asynchronously, so no waiter's code runs on the recovery's
///     stack.
/// </summary>
internal sealed class RecoveryTicket
{
    readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly CancellationTokenRegistration _disposalLink;

    public RecoveryTicket(WatchInstance failedInstance, RootBlock failedBlock, CancellationToken disposalToken)
    {
        FailedInstance = failedInstance;
        FailedBlock = failedBlock;

        // Linked by hand, as WatchInstance links its start: the link is removed when the
        // recovery ends without disposing the source, which disposal may still be cancelling.
        _disposalLink = disposalToken.UnsafeRegister(
            static state => (state as CancellationTokenSource)?.Cancel(), Cancellation);
    }

    public WatchInstance FailedInstance { get; }

    /// <summary>
    ///     The root block this recovery owns: the one its instance was armed from, replaced by
    ///     each block the recovery's own scans publish, so revalidation tells its own
    ///     publication from external activity. Written under the state lock.
    /// </summary>
    public RootBlock FailedBlock { get; private set; }

    /// <summary>Points the ticket at the block this recovery just published. Called under the state lock.</summary>
    public void RetargetLocked(RootBlock published) => FailedBlock = published;

    /// <summary>Cancelled by the index's disposal; never disposed.</summary>
    public CancellationTokenSource Cancellation { get; } = new();

    public Task Completion => _completion.Task;

    readonly TaskCompletionSource _superseded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when a stop, fresh watch start, rescan or disposal clears this ticket from its root.</summary>
    public Task Superseded => _superseded.Task;

    public void MarkSuperseded() => _superseded.TrySetResult();

    /// <summary>
    ///     Holds at most one volume arrival the recovery has not consumed yet, so an arrival during
    ///     a rescan attempt is seen by the pause that follows and a storm of arrivals coalesces.
    /// </summary>
    readonly Channel<bool> _arrivals = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    public void SignalArrival() => _arrivals.Writer.TryWrite(true);

    /// <summary>Consumes an arrival the recovery has not seen yet; true when there was one.</summary>
    public bool TryTakeArrival() => _arrivals.Reader.TryRead(out _);

    /// <summary>Completes, consuming it, with the next arrival; cancellation leaves a pending arrival in place.</summary>
    public Task WaitForArrivalAsync(CancellationToken cancellationToken) =>
        _arrivals.Reader.ReadAsync(cancellationToken).AsTask();

    /// <summary>Whether the latest rescan attempt of this recovery failed in the producer, publishing nothing.</summary>
    public bool RescanProducerFailed { get; set; }

    /// <summary>
    ///     The failure of the watch restart this recovery made, once its settlement noted the
    ///     <see cref="WatchFaultKind.Recovery" /> event, so the recovery's end does not report it again.
    ///     Written and read under the state lock.
    /// </summary>
    public Exception? ReportedRestartFailure { get; private set; }

    /// <summary>
    ///     Records that this recovery's failed restart was already reported. Called under the state lock, in the
    ///     section that notes its event.
    /// </summary>
    public void MarkRestartFailureReportedLocked(Exception failure) => ReportedRestartFailure = failure;

    public void Complete()
    {
        _disposalLink.Dispose();
        _completion.TrySetResult();
    }
}
