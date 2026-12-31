namespace MFTLib.Index;

internal sealed partial class ScanWatch
{
    /// <summary>
    ///     The root's <see cref="RootWatchStatus.State" />, from its watch records:
    ///     <see cref="WatchState.Recovering" /> while a recovery of the root is queued or
    ///     running or a scan of the watched root retries after a lost catch-up, the current
    ///     instance's slot while it runs,
    ///     <see cref="WatchState.Faulted" /> for a faulted instance or a failed or refused
    ///     start, <see cref="WatchState.CatchingUp" /> while the watch is requested and its
    ///     replacement has not registered yet, and <see cref="WatchState.NotStarted" />
    ///     otherwise. The caller holds <see cref="FileIndex.StateLock" />.
    /// </summary>
    WatchState GetWatchStateLocked()
    {
        if (_watchCatchUp.IsRetryingLostCatchUpLocked || _watchRecovery.IsRecoveringLocked)
        {
            return WatchState.Recovering;
        }

        if (Current is { } instance)
        {
            return instance.CatchUp.State;
        }

        if (_watchCatchUp.HasRefusedStartLocked)
        {
            return WatchState.Faulted;
        }

        return _watchRequests.AnyLocked ? WatchState.CatchingUp : WatchState.NotStarted;
    }

    double? GetCatchUpFractionLocked(WatchState state) =>
        state == WatchState.CatchingUp ? Current?.CatchUpFraction : null;

    /// <summary>
    ///     The one builder of a root's <see cref="RootWatchStatus" />, shared by
    ///     <see cref="FileIndex.Status" /> and the events <see cref="FileIndex.WatchChanged" /> delivers. An event is
    ///     only ever noted for a root with a block: a watch is requested only against a block,
    ///     and blocks are never removed. The caller holds <see cref="FileIndex.StateLock" />.
    /// </summary>
    internal RootWatchStatus DescribeLocked(IndexView view)
    {
        var state = GetWatchStateLocked();
        return new RootWatchStatus
        {
            IsSupported = HasWatchableBlockLocked(),
            IsRequested = _watchRequests.IsRequestedLocked(view),
            State = state,
            CatchUpFraction = GetCatchUpFractionLocked(state),
            Version = _watchVersion,
            FailureMessage = _watchFailureMessage,
            ConsecutiveLostCatchUps = Block.ConsecutiveLostCatchUpsLocked,
            IsRecoveryStopped = _watchCatchUp.IsRecoveryStoppedLocked,
            CheckpointLoss = Block.CheckpointLossLocked
        };
    }

    public bool HasWatchableBlockLocked() =>
        Context.WatchSourceOrNull is not null && Block.WatchableLocked is not null;

    /// <summary>The task a catch-up wait on the root follows, or null when the root has none.</summary>
    public Task? GetCatchUpWaitLocked() => _watchCatchUp.GetWaitLocked(Current, _watchRequests.AnyLocked);

    bool IsWatchingLocked(IndexView view) => _watchRequests.IsRequestedLocked(view) ||
        (!_watchRequests.AnyLocked && _retiring is not null);
}
