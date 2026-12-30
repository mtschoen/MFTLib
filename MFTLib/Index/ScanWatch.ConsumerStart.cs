namespace MFTLib.Index;

internal sealed partial class ScanWatch
{
    /// <summary>Starts this root for an admitted consumer request; readiness is handle publication.</summary>
    public Task StartAsync(IndexView view, CancellationToken cancellationToken)
    {
        if (FileIndex.RejectedTask(nameof(FileIndex.StartWatchingAsync)) is { } rejected)
        {
            return rejected;
        }

        ObjectDisposedException.ThrowIf(Context.IsClosing, typeof(FileIndex));
        cancellationToken.ThrowIfCancellationRequested();
        PendingStart pending;
        WatchRequest request;
        lock (Context.StateLock)
        {
            request = _watchRequests.AdmitLocked(view);
            if (Current is { IsHealthyRunning: true })
            {
                WatchRequests.SettleStartLocked(request);
                return Task.CompletedTask;
            }

            var start = _watchRequests.JoinOrOpenAttemptLocked(out var opened);
            if (opened)
            {
                _ = Task.Run(() => CompleteConsumerStartAsync(start), CancellationToken.None);
            }

            pending = WatchRequests.AddPendingStartLocked(request, start, cancellationToken);
        }
        return AwaitConsumerStartAsync(view, request, pending);
    }

    async Task CompleteConsumerStartAsync(ConsumerStart start)
    {
        try
        {
            await StartConsumerWatchingAsync(start, Context.ClosingToken).ConfigureAwait(false);
            start.Complete();
        }
        catch (Exception exception)
        {
            // An independent source cancellation is a fault, preserving its original exception.
            start.Fail(exception);
        }
    }

    async Task AwaitConsumerStartAsync(IndexView view, WatchRequest request, PendingStart pending)
    {
        var cancellationToken = pending.CancellationToken;
        CancellationTokenSource? wait = null;
        var released = false;
        try
        {
            wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, view.DisposalToken);
            await FileIndex.AwaitQueuedAsync(pending.Attempt.Task, wait.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            wait.Token.ThrowIfCancellationRequested();
            lock (Context.StateLock)
            {
                released = true;
                if (!_watchRequests.SettleReadyStartLocked(view, request, pending))
                {
                    throw new OperationCanceledException("The watch request was withdrawn while it was starting.");
                }
            }
        }
        catch (OperationCanceledException) when (
            (cancellationToken.IsCancellationRequested || view.IsDisposed || wait is { IsCancellationRequested: true }) &&
            !Context.IsClosing)
        {
            released = true;
            await WithdrawViewAsync(view, request, pending).ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (!released)
            {
                // The attempt itself failed.
                lock (Context.StateLock)
                {
                    WatchRequests.SettleStartLocked(request, pending);
                }
            }

            wait?.Dispose();
        }
    }

    async Task StartConsumerWatchingAsync(ConsumerStart start, CancellationToken cancellationToken)
    {
        if (Context.Hooks.ConsumerStartBeforeLifecycleGate is { } beforeGate)
        {
            await beforeGate(cancellationToken).ConfigureAwait(false);
        }

        await Context.LifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StartWatchingWithGateHeldAsync(restart: false, recovery: null, cancellationToken, start)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (Context.StateLock)
            {
                _watchRequests.DetachAttemptLocked(start);
            }
            Context.LifecycleGate.Release();
        }
    }
}
