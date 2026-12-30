namespace MFTLib.Index;

internal sealed partial class VolumeScan
{
    // I10 Rescans: StateLock protects the pending slot and waiter count. Taking LifecycleGate
    // and marking Started detach the slot in one state-lock section; later calls queue a new run.
    RescanRequest? _pendingRescan;
    RescanRequest? _runningRescan;
    readonly HashSet<Task> _rescanDrains = [];

    sealed class RescanRequest : IDisposable
    {
        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationTokenSource Abandoned { get; } = new();
        internal int Waiters { get; set; }
        internal int CleanupWaiters { get; set; }
        internal bool IsAbandoned { get; set; }
        readonly List<(CancellationToken Token, IndexView View)> _callers = [];

        /// <summary>Records an admitted caller. The caller holds the scan's state lock.</summary>
        internal void AddCallerLocked(IndexView view, CancellationToken token) => _callers.Add((token, view));

        /// <summary>
        ///     Whether no caller still wants the result, read from each caller's own token and its
        ///     view's disposed flag rather than from cancellation callbacks, which can run late. The
        ///     caller holds the scan's state lock, under which views are marked disposed.
        /// </summary>
        internal bool IsAbandonedByEveryCallerLocked() =>
            _callers.TrueForAll(caller => caller.Token.IsCancellationRequested || caller.View.IsDisposed);

        public void Dispose() => Abandoned.Dispose();
    }

    sealed class RescanWaiter(VolumeScan scan, RescanRequest request)
    {
        int _released;

        internal void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                scan.ReleaseRescanWaiter(request);
            }
        }
    }

    void ReleaseRescanWaiter(RescanRequest request)
    {
        var cancelAbandoned = false;
        lock (Context.StateLock)
        {
            request.Waiters--;
            if (request.Waiters == 0 && !request.Completion.Task.IsCompleted)
            {
                if (ReferenceEquals(_pendingRescan, request))
                {
                    _pendingRescan = null;
                }
                request.IsAbandoned = true;
                cancelAbandoned = true;
            }
        }
        if (cancelAbandoned)
        {
            request.Abandoned.Cancel();
        }
    }

    internal async Task RescanAsync(IndexView view, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RescanRequest request;
        lock (Context.StateLock)
        {
            Context.ThrowIfClosing(cancellationToken);
            if (view.IsDisposed)
            {
                throw new OperationCanceledException("The view is being disposed.", view.DisposalToken);
            }
            if (_pendingRescan is null)
            {
                _pendingRescan = new RescanRequest();
                _rescanDrains.Add(_pendingRescan.Completion.Task);
                var created = _pendingRescan;
                _ = Task.Run(() => RunRescanAsync(created), CancellationToken.None);
            }
            request = _pendingRescan;
            request.Waiters++;
            request.CleanupWaiters++;
            request.AddCallerLocked(view, cancellationToken);
        }

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, view.DisposalToken);
        var waiter = new RescanWaiter(this, request);
        try
        {
            await using var registration = wait.Token.Register(waiter.Release);
            await FileIndex.AwaitQueuedAsync(request.Completion.Task, wait.Token).ConfigureAwait(false);
            wait.Token.ThrowIfCancellationRequested();
        }
        finally
        {
            waiter.Release();
            bool lastCleanup;
            bool waitForDrain;
            lock (Context.StateLock)
            {
                request.CleanupWaiters--;
                lastCleanup = request.CleanupWaiters == 0;
                waitForDrain = lastCleanup || request.IsAbandoned;
            }
            if (waitForDrain)
            {
                // The final caller owns cancellation cleanup. Other callers end their own waits
                // independently; the final one observes canonical restoration and post-commit restart.
                // A failure reaches a caller through its own wait above, never through this one.
                await request.Completion.Task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            if (lastCleanup)
            {
                request.Dispose();
            }
        }
    }

    async Task RunRescanAsync(RescanRequest request)
    {
        Exception? failure = null;
        using (var production =
            CancellationTokenSource.CreateLinkedTokenSource(Context.ClosingToken, request.Abandoned.Token))
        {
            try
            {
                await Context.LifecycleGate.WaitAsync(production.Token).ConfigureAwait(false);
                try
                {
                    lock (Context.StateLock)
                    {
                        production.Token.ThrowIfCancellationRequested();
                        _runningRescan = request;
                        if (ReferenceEquals(_pendingRescan, request))
                        {
                            _pendingRescan = null;
                        }
                    }
                    await RescanWithGateHeldAsync(recovery: null, production.Token).ConfigureAwait(false);
                }
                finally
                {
                    lock (Context.StateLock)
                    {
                        _runningRescan = null;
                    }
                    Context.LifecycleGate.Release();
                }
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        }

        lock (Context.StateLock)
        {
            _rescanDrains.Remove(request.Completion.Task);
            if (failure is null)
            {
                request.Completion.TrySetResult();
            }
            else
            {
                request.Completion.TrySetException(failure);
            }
        }
    }

    /// <summary>Ends when every admitted rescan has; it faults with a failed one, which is its callers' to report.</summary>
    Task DrainRescansAsync()
    {
        lock (Context.StateLock)
        {
            return Task.WhenAll(_rescanDrains);
        }
    }

    /// <summary>
    /// Runs one admitted rescan under this root's lifecycle gate. Production keeps the current
    /// watch; publication commits its replacement and hands off teardown before an eligible restart.
    /// A scan operation stopped by its lost catch-ups throws that loss, which the operation has
    /// already raised, before any restart.
    /// See docs/watch-lifetime.md for publication, stop-wins and cancellation ordering.
    /// </summary>
    async Task RescanWithGateHeldAsync(RecoveryTicket? recovery, CancellationToken cancellationToken)
    {
        if (recovery is null)
        {
            lock (Context.StateLock)
            {
                Watch.SupersedeRecoveryLocked();
                Watch.NoteChangeLocked();
            }

            Watch.RaiseChanges();
        }

        ScanAttempt outcome;
        try
        {
            Context.ThrowIfClosing(cancellationToken);
            AdmitRescan();
            outcome = await RunScanOperationAsync(ForRescan(recovery), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Watch.RefuseOverUnresumableBlock();
            throw;
        }

        if (outcome.StoppedLoss is { } stoppedLoss)
        {
            throw stoppedLoss;
        }

        if (outcome.Published)
        {
            Watch.ClearRefusedStartAfterReplacement();
            await Watch.RestartRequestedAsync(recovery).ConfigureAwait(false);
            return;
        }

        Watch.RefuseOverUnresumableBlock();
        if (recovery is not null)
        {
            recovery.RescanProducerFailed = true;
        }

        throw new InvalidOperationException(
            $"Root {Context.Root} was not rescanned: {outcome.ProducerFailureMessage}", outcome.ProducerFailure);
    }

    /// <summary>
    ///     Rescan admission, with the lifecycle gate held: a root with a block, or one whose open or
    ///     an earlier rescan failed to produce one, can be rescanned. An offline root cannot.
    /// </summary>
    void AdmitRescan()
    {
        lock (Context.StateLock)
        {
            if (Block.CurrentLocked is null && Block.BlocklessStateLocked != RootState.Failed)
            {
                // ReSharper disable once NotResolvedInText
                throw new ArgumentException($"Root {Context.Root} has no block.", "root");
            }
        }
    }
}
