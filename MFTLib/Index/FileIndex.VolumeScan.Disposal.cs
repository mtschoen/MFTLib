namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class VolumeScan
    {
        readonly List<RootBlockRelease> _retiredBlocks = [];

        /// <summary>
        ///     Withdraws <paramref name="view" />'s watch request. A cancelled start passes the
        ///     <paramref name="request" /> and <paramref name="start" /> it joined, decrementing its
        ///     pending-start count and withdrawing only when that request is still current and no
        ///     sibling start remains on it or settled without cancelling. Disposal passes none.
        /// </summary>
        internal Task WithdrawViewForDisposalAsync(IndexView view, WatchRequest? request = null,
            ConsumerStart? start = null)
        {
            WatchHandoff handoff;
            lock (StateLock)
            {
                // A different request present on the view replaced this one and keeps its own fault; an absent
                // one was already withdrawn, so this still takes the view's fault and follows that withdrawal.
                if (request is not null)
                {
                    request.PendingStarts--;
                    if (_requests.TryGetValue(view, out var present))
                    {
                        if (!ReferenceEquals(present, request))
                        {
                            return Task.CompletedTask;
                        }

                        if (!view.IsDisposed &&
                            (request.PendingStarts > 0 ||
                             (start is not null && ReferenceEquals(request.RetainedStart, start))))
                        {
                            return Task.CompletedTask;
                        }
                    }
                }

                var removed = _requests.Remove(view);
                _ = TakeOutstandingFaultLocked(view);
                if (!removed)
                {
                    return view.WithdrawalDrain ?? Task.CompletedTask;
                }
                if (AnyRequestLocked)
                {
                    view.WithdrawalDrain = null;
                    return Task.CompletedTask;
                }
                handoff = WithdrawEveryRequestLocked();
                view.WithdrawalDrain = handoff.Drained;
            }
            RaiseWatchStateChanged();
            return handoff.DrainAsync();
        }

        /// <summary>
        ///     Keeps the release state of every mapping of a replaced lineage until its release
        ///     completes, so disposal can release them even after their last handle was collected.
        ///     Sealing the lineage refuses any later replacement, so the list is complete. The caller
        ///     holds <see cref="StateLock" />.
        /// </summary>
        void RetireBlockLocked(RootBlock replaced)
        {
            _retiredBlocks.RemoveAll(retired => retired.IsReleaseComplete);
            _retiredBlocks.AddRange(replaced.Mapped.Seal());
        }

        /// <summary>
        ///     Leaves the watch unwanted: cancels any pending restart waiter, supersedes active recovery and
        ///     retires the current instance, returning the watch's drain. A superseded recovery can still be
        ///     scanning, uncancelled, for the views that stay, so only the scan's own teardown waits for it. The
        ///     caller holds <see cref="StateLock" />.
        /// </summary>
        WatchHandoff WithdrawEveryRequestLocked()
        {
            _consumerStart = null;
            _requests.Clear();
            _refusedStartFault = null;
            CancelRestartPendingWaiterLocked();
            ClearRecoveryLocked();
            var retired = RetireCurrentLocked();
            var drain = (retired ?? _retiring)?.Drained ?? Task.CompletedTask;
            NoteWatchStateLocked();
            return new WatchHandoff(retired, drain);
        }

        /// <summary>
        ///     Releases all retired blocks that were replaced during rescans.
        /// </summary>
        async Task ReleaseRetiredBlocksAsync()
        {
            RootBlockRelease[] retired;
            lock (StateLock)
            {
                retired = [.. _retiredBlocks];
                _retiredBlocks.Clear();
            }

            foreach (var release in retired)
            {
                await release.DrainAndReleaseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        ///     Detaches and returns the current block and clears its published facts. The caller holds
        ///     <see cref="StateLock" />.
        /// </summary>
        RootBlock? DetachCurrentBlockLocked()
        {
            var current = Block;
            _published = null;
            foreach (var view in _views)
            {
                view.Block = null;
            }
            return current;
        }

    }
}
