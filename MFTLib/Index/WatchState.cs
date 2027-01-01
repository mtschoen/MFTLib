namespace MFTLib.Index;

/// <summary>
///     Where one root's live watch stands. It is derived in this order:
///     <see cref="Recovering" /> while the index rebuilds a watched root's block; otherwise the
///     current watch's own state; otherwise <see cref="Faulted" /> when the root's last start or
///     restart failed or was refused; otherwise <see cref="CatchingUp" /> while the watch is
///     requested and its replacement has not started yet (a rescan retired the old one); otherwise
///     <see cref="NotStarted" />.
/// </summary>
public enum WatchState
{
    /// <summary>
    ///     The root's watch is not requested and no start of it failed: it was never started, or
    ///     it has been stopped. Also the state of a root that cannot be watched at all. A root
    ///     whose start or automatic restart failed reads <see cref="Faulted" /> instead, even though
    ///     it has no watch running.
    /// </summary>
    NotStarted,

    /// <summary>
    ///     Entries through the journal tip captured at start have not all been applied yet. Also
    ///     read while a rescan has retired the root's requested watch and not yet started its
    ///     replacement.
    /// </summary>
    CatchingUp,

    /// <summary>
    ///     The backlog present at start has been applied; every batch the root applies now is a
    ///     live entry. Reaching this state marks a journal position, not an atomic metadata
    ///     snapshot: a file held open by a writer can change size and last-write time with no
    ///     further journal record until close, and a directory keeps the last observation of its
    ///     own record when a child changes without a parent record.
    /// </summary>
    CaughtUp,

    /// <summary>
    ///     The root's watch is requested and the index is rebuilding its block: a recovery is
    ///     queued or running after a <see cref="WatchFaultKind.Volume" /> or
    ///     <see cref="WatchFaultKind.Apply" /> fault, or a scan is retrying after a lost journal
    ///     catch-up (<see cref="WatchFaultKind.CatchUpLost" />). The watch starts again from the
    ///     new block's cursor once a scan's catch-up holds.
    /// </summary>
    Recovering,

    /// <summary>
    ///     The root's watch failed, its start or automatic restart failed, or its start was
    ///     refused, with detail in <see cref="RootWatchStatus.FailureMessage" />. A failed
    ///     automatic recovery also leaves the root here. Cleared by the root's next start, by a
    ///     rescan that starts it again, or by a stop.
    /// </summary>
    Faulted
}
