namespace MFTLib.Index;

/// <summary>
///     One watch instance's catch-up. Every member is read and written under
///     <see cref="FileIndex.StateLock" />.
/// </summary>
internal sealed class WatchCatchUpSlot
{
    /// <summary>The fault <see cref="MarkFaulted" /> recorded, which a cancellation reports instead.</summary>
    Exception? _fault;

    /// <summary>
    ///     <paramref name="waiter" /> is a wait issued while the root's watch was requested
    ///     and no instance was current, which this instance's catch-up now settles.
    /// </summary>
    public WatchCatchUpSlot(TaskCompletionSource? waiter)
    {
        Waiter = waiter ?? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public WatchState State { get; private set; } = WatchState.CatchingUp;

    /// <summary>
    ///     Completes once per instance: with the catch-up, with the root's watch failure, or
    ///     cancelled with the instance that owned it (stopped, superseded, or disposed). Its
    ///     continuations run asynchronously, so a pump settling it never runs a waiter's code
    ///     on its own stack.
    /// </summary>
    public TaskCompletionSource Waiter { get; private set; }

    public void Complete()
    {
        if (State != WatchState.CatchingUp)
        {
            return;
        }

        State = WatchState.CaughtUp;
        Waiter.TrySetResult();
    }

    /// <summary>
    ///     Cancels the waiter, unless the slot already faulted: a faulted slot's waiter reports
    ///     that fault, the outcome of the watch it followed, and whoever marked the fault
    ///     releases it once the root's status reflects it.
    /// </summary>
    public void Cancel()
    {
        if (_fault is null)
        {
            Waiter.TrySetCanceled();
        }
    }

    /// <summary>Faults the slot and its waiter at once.</summary>
    public void Fault(Exception exception) => ReleaseFault(MarkFaulted(exception), exception);

    /// <summary>
    ///     Faults the slot without settling its waiter, and returns the waiter for the caller
    ///     to fault through <see cref="ReleaseFault" /> once the root's status reflects
    ///     everything the fault leads to. A slot that already caught up gets a fresh waiter, so
    ///     a wait issued after the fault reports it rather than the earlier catch-up.
    /// </summary>
    public TaskCompletionSource MarkFaulted(Exception exception)
    {
        State = WatchState.Faulted;
        _fault = exception;
        if (Waiter.Task.IsCompleted)
        {
            Waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return Waiter;
    }

    /// <summary>
    ///     Faults a waiter <see cref="MarkFaulted" /> returned. Safe with or without
    ///     <see cref="FileIndex.StateLock" /> held, since its continuations run asynchronously.
    /// </summary>
    public static void ReleaseFault(TaskCompletionSource waiter, Exception exception)
    {
        waiter.TrySetException(exception);

        // The slot owns the fault even when no caller ever waits on it.
        _ = waiter.Task.Exception;
    }
}
