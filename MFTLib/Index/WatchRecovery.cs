namespace MFTLib.Index;

/// <summary>Where a root stands in its automatic recovery.</summary>
internal enum RecoveryState
{
    /// <summary>No recovery is queued, running, or waiting for its restarted watch.</summary>
    None,

    /// <summary>
    ///     A recovery is queued or running for the root's faulted watch; the root reads
    ///     <see cref="WatchState.Recovering" />.
    /// </summary>
    Recovering,

    /// <summary>
    ///     A recovery restarted the root's watch, which has not reached
    ///     <see cref="WatchState.CaughtUp" /> yet. A fault of that watch now ends the
    ///     recovery with <see cref="WatchFaultKind.Recovery" /> instead of queuing another.
    /// </summary>
    RecoveredAwaitingCatchUp
}

/// <summary>
///     Runs at most one automatic recovery of one scan's watch, with its retry pauses and its revival by a volume
///     arrival.
/// </summary>
/// <remarks>
///     It takes the lifecycle gate for each recovery attempt, and never the write gate. The rescan an attempt runs
///     is the scan's own, handed over as a delegate that expects the lifecycle gate to be held. The caller of a
///     member whose name ends in <c>Locked</c> holds <see cref="ScanContext.StateLock" />; every other member is
///     called without it.
/// </remarks>
internal sealed partial class WatchRecovery(
    ScanContext context, VolumeScan watch, Func<RecoveryTicket, CancellationToken, Task> rescanWithGateHeld)
{
    readonly VolumeScan _watch = watch;
    readonly Func<RecoveryTicket, CancellationToken, Task> _rescanWithGateHeld = rescanWithGateHeld;

    ScanContext Context { get; } = context;

    /// <summary>
    ///     The root's queued or running recovery, or none. A manual rescan, a fresh watch start, a
    ///     stop, or disposal clears it; a recovery acts only while it is still this ticket.
    /// </summary>
    RecoveryTicket? _recovery;

    /// <summary>
    ///     Where the root stands in its automatic recovery. This is a phase, not the ticket's lifetime:
    ///     <see cref="RecoveryState.RecoveredAwaitingCatchUp" /> starts when a recovery's restart registers
    ///     and deliberately survives the ticket's removal until that watch catches up, faults, or is
    ///     superseded.
    /// </summary>
    RecoveryState _recoveryPhase;

    /// <summary>
    ///     The completion of every recovery that has been queued and has not ended, including one
    ///     whose ticket a stop, start, or rescan has since cleared. Guarded by
    ///     <see cref="ScanContext.StateLock" />; the last view's disposal waits for all of them.
    /// </summary>
    readonly HashSet<Task> _recoveryCompletions = [];

    /// <summary>Whether a recovery is queued or running, or one that gave up on an absent volume can be revived.</summary>
    internal bool IsPendingLocked => _recovery is not null || _absentRecovery is not null;

    /// <summary>Whether a recovery is queued or running and has not restarted the watch yet.</summary>
    internal bool IsRecoveringLocked => _recoveryPhase == RecoveryState.Recovering;

    /// <summary>Completes once every recovery queued until now has ended; the scan's teardown waits for it.</summary>
    internal Task CompletionsLocked => Task.WhenAll(_recoveryCompletions);

    /// <summary>The root's queued or running recovery, or none, for the test seam that observes its completion.</summary>
    internal RecoveryTicket? TicketLocked => _recovery;

    /// <summary>Whether <paramref name="ticket" /> is still the root's recovery, which nothing has superseded.</summary>
    internal bool IsCurrentLocked(RecoveryTicket ticket) => ReferenceEquals(_recovery, ticket);

    /// <summary>
    ///     Clears the root's recovery ticket, which a manual rescan, a fresh watch start, a stop, or
    ///     disposal supersedes, and any recovery that gave up on an absent volume, which an arrival
    ///     would otherwise revive. A recovery already past its revalidation keeps running, and its
    ///     failure is then no longer reported, since the ticket is not the root's any more. The
    ///     caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    internal void ClearLocked()
    {
        _recovery?.MarkSuperseded();
        _recovery = null;
        _recoveryPhase = RecoveryState.None;
        _absentRecovery = null;
        ReleaseArrivalSubscriptionLocked();
    }

    /// <summary>
    ///     The eligibility the revalidation and the revival of a recovery share: the index is not closing, the
    ///     watch is still requested, <paramref name="instance" /> is still the root's current watch and its
    ///     catch-up slot faulted, and <paramref name="block" />, the block the recovery owns, which its own
    ///     publication retargets, is still the root's MFT-backed block. Each caller adds its own guards. A
    ///     fault settlement needs no such check: it runs over the current watch and the block it was armed on.
    ///     The caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    bool IsRecoveryEligibleLocked(WatchInstance instance, RootBlock block) =>
        !Context.IsClosing && _watch.IsFaultedOverLocked(instance, block);

    /// <summary>
    ///     Installs a fresh ticket for <paramref name="instance" /> over <paramref name="block" />, which makes the
    ///     root read <see cref="WatchState.Recovering" />, and counts its completion among those disposal waits
    ///     for. The caller holds <see cref="ScanContext.StateLock" />, notes the change in the same section, and starts
    ///     the recovery once it has released the lock.
    /// </summary>
    internal RecoveryTicket InstallLocked(WatchInstance instance, RootBlock block)
    {
        var ticket = new RecoveryTicket(instance, block, Context.ClosingToken);
        _recovery = ticket;
        _recoveryPhase = RecoveryState.Recovering;
        _recoveryCompletions.Add(ticket.Completion);
        return ticket;
    }

    /// <summary>
    ///     A watch start registered its instance: the restart of <paramref name="currentRecovery" /> awaits its
    ///     first catch-up from here, and any other start, which passes null, leaves the root in no recovery.
    /// </summary>
    internal void RestartRegisteredLocked(RecoveryTicket? currentRecovery) =>
        _recoveryPhase = currentRecovery is not null
            ? RecoveryState.RecoveredAwaitingCatchUp
            : RecoveryState.None;

    /// <summary>The running watch caught up; true when it is the one a recovery restarted, which ends that recovery.</summary>
    internal bool CaughtUpLocked() => EndAwaitedCatchUpLocked();

    /// <summary>
    ///     The running watch faulted; true when it is one a recovery restarted that had not caught up yet, whose
    ///     fault ends that recovery instead of queuing another.
    /// </summary>
    internal bool RestartedWatchFaultedLocked() => EndAwaitedCatchUpLocked();

    bool EndAwaitedCatchUpLocked()
    {
        if (_recoveryPhase != RecoveryState.RecoveredAwaitingCatchUp)
        {
            return false;
        }

        _recoveryPhase = RecoveryState.None;
        return true;
    }

    /// <summary>
    ///     A lost catch-up reached the limit, so the root stops reading <see cref="WatchState.Recovering" /> now
    ///     rather than when the recovery returns. The ticket stays until then.
    /// </summary>
    internal void StopAtLimitLocked()
    {
        if (_recoveryPhase == RecoveryState.Recovering)
        {
            _recoveryPhase = RecoveryState.None;
        }
    }
}
