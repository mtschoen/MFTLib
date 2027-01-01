namespace MFTLib.Index;

public sealed partial class FileIndex
{
    /// <summary>
    ///     Starts the root's watch from its block's journal cursor, returning when the channel
    ///     is connected and the start request is written. An already running watch remains running.
    ///     A source without a watch or a root without an MFT-backed block is NotApplicable and
    ///     records no request. A refused or failed start is Failed and retains the watch request
    ///     for rescan recovery. Cancelling a start ends only that call; it withdraws the request when no
    ///     other start on it is pending or has ever ended without being cancelled.
    /// </summary>
    /// <remarks>
    ///     A start refused because the published checkpoint cannot be resumed returns a
    ///     <see cref="JournalCheckpointUnresumableException" /> in <see cref="RootOperationResult.Exception" />.
    ///     If the watch is <see cref="WatchState.Recovering" />, let recovery replace the block.
    ///     <see cref="RootWatchStatus.CheckpointLoss" /> can describe an earlier loss even after recovery.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The index has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was cancelled.</exception>
    /// <exception cref="InvalidOperationException">The call was made from inside a Changed or WatchChanged handler of any index.</exception>
    public Task<RootOperationResult> StartWatchingAsync(CancellationToken cancellationToken)
    {
        if (RejectedTask<RootOperationResult>(nameof(StartWatchingAsync)) is { } rejected)
        {
            return rejected;
        }

        return RunLifecycleOperationAsync(HasWatchableBlock,
            async () =>
            {
                await _view.Scan.Watch.StartAsync(_view, cancellationToken).ConfigureAwait(false);
                return true;
            }, cancellationToken);
    }

    /// <summary>
    ///     Stops the root's watch and drains its teardown. An outstanding watch or subscriber
    ///     fault is returned once as Failed. A root with no requested, current or retiring watch
    ///     is NotApplicable. Stop wins over a concurrent rescan or recovery and prevents its restart.
    ///     Cancellation bounds the teardown wait, while teardown continues independently.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The index has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was cancelled.</exception>
    /// <exception cref="InvalidOperationException">The call was made from inside a Changed or WatchChanged handler of any index.</exception>
    public Task<RootOperationResult> StopWatchingAsync(CancellationToken cancellationToken)
    {
        if (RejectedTask<RootOperationResult>(nameof(StopWatchingAsync)) is { } rejected)
        {
            return rejected;
        }

        return RunLifecycleOperationAsync(applicable: null,
            () => _view.Scan.Watch.StopAsync(_view, cancellationToken), cancellationToken);
    }

    /// <summary>
    ///     Rebuilds the root and publishes its replacement block. Calls joining the same pending
    ///     request coalesce; calls arriving after it starts queue a later scan. Failed production
    ///     retains its block and healthy watch and is reported as Failed. Publication retires the
    ///     old watch and restarts it only while requested. A replacement watch start failure raises
    ///     RescanRestart while the successful scan is reported as Succeeded. Exhausted catch-up
    ///     recovery returns Failed with JournalCatchUpLostException and keeps the last block.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The index has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was cancelled.</exception>
    /// <exception cref="InvalidOperationException">The call was made from inside a Changed or WatchChanged handler of any index.</exception>
    public Task<RootOperationResult> RescanAsync(CancellationToken cancellationToken)
    {
        if (RejectedTask<RootOperationResult>(nameof(RescanAsync)) is { } rejected)
        {
            return rejected;
        }

        return RunLifecycleOperationAsync(applicable: null,
            async () =>
            {
                await _view.Scan.RescanAsync(_view, cancellationToken).ConfigureAwait(false);
                lock (StateLock)
                {
                    _view.OpenFailure = null;
                }

                return true;
            }, cancellationToken);
    }

    /// <summary>
    ///     Follows the root's current catch-up instance, or its pending replacement. A faulted
    ///     or superseded instance is Failed; an unwatched root is NotApplicable. A healthy watch
    ///     survives failed rescan production; replacement publication retires its wait. Caller
    ///     cancellation and index disposal cancel this wait without stopping the watch.
    ///     An unsettled wait rejects callback reentrancy; settled waits remain readable.
    /// </summary>
    /// <remarks>
    ///     A result with <see cref="RootOperationOutcome.Succeeded" /> confirms replay reached the journal
    ///     position sampled when the watch started, not that metadata is an atomic snapshot.
    ///     A file held open by a writer can change size and last-write time with no further journal record until
    ///     close, so a watched row and a fresh scan can each hold a different known size or time, and a watched
    ///     directory keeps its last-write time and known flag when a child is created, renamed or deleted without
    ///     a journal record for the parent. Take a fresh file system observation or
    ///     rescan after writers close when current metadata is required.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The index has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was cancelled.</exception>
    /// <exception cref="InvalidOperationException">A wait that is not yet settled was requested from inside a Changed or WatchChanged handler of any index.</exception>
    public Task<RootOperationResult> WaitForCatchUpAsync(CancellationToken cancellationToken)
    {
        Task? wait;
        CancellationToken disposalToken;
        try
        {
            ThrowIfDisposed();
            lock (StateLock)
            {
                wait = _view.Scan.Watch.GetCatchUpWaitLocked();
            }

            disposalToken = DisposalToken;
        }
        catch (ObjectDisposedException) when (RejectInsideHandler(nameof(WaitForCatchUpAsync)) is { } rejection)
        {
            return Task.FromException<RootOperationResult>(rejection);
        }

        if (!cancellationToken.IsCancellationRequested && wait is { IsCompleted: false } &&
            RejectedTask<RootOperationResult>(nameof(WaitForCatchUpAsync)) is { } rejected)
        {
            return rejected;
        }

        return new CatchUpWait(_view.Root, wait, cancellationToken, disposalToken).Completion;
    }

    bool HasWatchableBlock()
    {
        lock (StateLock)
        {
            return _view.OpenFailure is null && _view.Scan.Watch.HasWatchableBlockLocked();
        }
    }

    async Task<RootOperationResult> RunLifecycleOperationAsync(Func<bool>? applicable,
        Func<Task<bool>> operation, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        RootOperationResult result;
        try
        {
            if (applicable is not null && !applicable())
            {
                result = new RootOperationResult(_view.Root, RootOperationOutcome.NotApplicable, null);
            }
            else
            {
                var performed = await operation().ConfigureAwait(false);
                result = new RootOperationResult(_view.Root,
                    performed ? RootOperationOutcome.Succeeded : RootOperationOutcome.NotApplicable, null);
            }
        }
        catch (Exception failure)
        {
            result = new RootOperationResult(_view.Root, RootOperationOutcome.Failed, failure);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    // No caller token: a direct apply has no stop of its own, and the index's disposal token would
    // let disposal turn a batch already queued for the gate into a cancellation instead of the
    // ObjectDisposedException a disposed index reports.
#pragma warning disable AsyncFixer01 // Validation failures must fault the returned task, not throw at invocation.
    internal async Task<IReadOnlyList<FileChange>> ApplyJournalEntriesAsync(VolumeKey root,
        IReadOnlyList<UsnJournalEntry> entries, UsnJournalCursor cursor)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(entries);
        if (!_view.Scan.Context.ServesVolume(root) && _view.Root != root)
        {
            throw new ArgumentException($"Root {root} is not part of this index.", nameof(root));
        }

        return await ApplyJournalEntriesAsync(entries, cursor).ConfigureAwait(false);
    }
#pragma warning restore AsyncFixer01

    internal async Task<IReadOnlyList<FileChange>> ApplyJournalEntriesAsync(
        IReadOnlyList<UsnJournalEntry> entries, UsnJournalCursor cursor)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(entries);
        var runtime = _view.Scan;
        var delivered = new List<FileChange>();
        void DeliverRouted(IReadOnlyList<ScanBlock.RoutedChanges> routed)
        {
            runtime.Watch.DeliverChanges(routed, null);
            delivered.AddRange(routed.FirstOrDefault(route => ReferenceEquals(route.View, _view)).Changes ?? []);
        }

        // A direct apply has no pump, so a skipped record flags the block without a notification.
        DeliverRouted((await runtime.Block.ApplyBatchAsync(new JournalBatch(entries, cursor),
            isStillRunning: null, DeliverRouted, CancellationToken.None).ConfigureAwait(false)).Routed);
        return delivered;
    }
}
