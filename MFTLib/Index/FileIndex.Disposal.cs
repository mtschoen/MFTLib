using System.Runtime.ExceptionServices;

namespace MFTLib.Index;

public sealed partial class FileIndex
{
    TaskCompletionSource? _disposalCompletion;
    /// <summary>
    ///     Closes this view, cancels its queries and waits, and drains its own borrows. The last view stops
    ///     the shared watch and recovery, releases current and retired mappings, and releases canonical ownership.
    ///     Watch faults are reported through WatchChanged rather than thrown by disposal.
    /// </summary>
    /// <remarks>
    ///     Suspended enumerators retain borrows: dispose them promptly. Active queries observe cancellation at
    ///     most every 4096 rows. Children uses only its caller's token, so disposal waits for that listing.
    ///     Finish or stop everything that reads this index's <see cref="FileEntry" /> values before calling this.
    ///     Disposal does not wait for <see cref="FileEntry" /> property reads or <see cref="FileEntry.ToString" />.
    ///     After disposal, a release-checked property read throws <see cref="ObjectDisposedException" /> and
    ///     <see cref="FileEntry.ToString" /> returns <c>&lt;disposed FileEntry&gt;</c>, but either call still running
    ///     when the last index sharing the scan unmaps it can end the process with an access violation, which
    ///     cannot be caught. Queries, enumerations and this index's own event handlers are waited for.
    /// </remarks>
    public ValueTask DisposeAsync()
    {
        if (RejectInsideHandler(nameof(DisposeAsync)) is { } rejection)
        {
            return ValueTask.FromException(rejection);
        }
        IndexView view;
        TaskCompletionSource completion;
        lock (StateLock)
        {
            if (_disposalCompletion is { } existing)
            {
                return new ValueTask(existing.Task);
            }
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposalCompletion = completion;
            view = _view;
            view.MarkDisposedLocked();
        }
        _ = CompleteDisposalAsync(view, completion);
        return new ValueTask(completion.Task);
    }

    async Task CompleteDisposalAsync(IndexView view, TaskCompletionSource completion)
    {
        try
        {
            await DisposeViewAsync(view).ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
    }

    async Task DisposeViewAsync(IndexView view)
    {
        var scan = view.Scan;
        var last = view.DetachRegistry();
        if (last)
        {
            lock (StateLock)
            {
                scan.Context.MarkClosingLocked();
            }
        }
        Hooks.DisposedFlagSet?.Invoke();
        ExceptionDispatchInfo? failure = null;
        try
        {
            await _disposalCancellation.CancelAsync().ConfigureAwait(false);
        }
        catch (AggregateException exception)
        {
            failure = ExceptionDispatchInfo.Capture(exception);
        }
        try
        {
            if (last)
            {
                await scan.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                await view.Borrows.CloseAndDrainAsync().ConfigureAwait(false);
                await scan.WithdrawViewForDisposalAsync(view).ConfigureAwait(false);
            }
        }
        catch (Exception releaseFailure) when (failure is not null)
        {
            throw new AggregateException(failure.SourceException, releaseFailure);
        }
        finally
        {
            // An earlier stop or cancelled start can have noted an event its own delivery has not reached this view
            // with. Disposal delivers it before the gate closes; off this thread, since a handler can still be running.
            await Task.Run(view.RaiseWatchChanges, CancellationToken.None).ConfigureAwait(false);
            await view.CloseDeliveriesAsync().ConfigureAwait(false);
            scan.Context.RemoveView(view);
        }
        failure?.Throw();
    }
}
