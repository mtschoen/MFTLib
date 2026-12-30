namespace MFTLib.Tests.TestSupport;

/// <summary>
///     Tells a test that asynchronous work has run to its first suspension, for ordering two operations that queue on
///     a gate the test holds. The marked value flows with the work, and the runtime reports its removal from the
///     thread when the work leaves it, so nothing is polled or timed. The work must have nothing to suspend on
///     before the held gate.
/// </summary>
sealed class SuspensionSignal
{
    readonly TaskCompletionSource _suspended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly AsyncLocal<bool> _marked;

    public SuspensionSignal() => _marked = new AsyncLocal<bool>(change =>
    {
        // An assignment is not a suspension; only the runtime changing the thread's context is.
        if (change is { ThreadContextChanged: true, PreviousValue: true, CurrentValue: false })
        {
            _suspended.TrySetResult();
        }
    });

    /// <summary>Completes once the marked work has suspended.</summary>
    public Task Suspended => _suspended.Task;

    /// <summary>Marks the asynchronous method that is running now, from a hook it calls synchronously.</summary>
    public void MarkCurrentWork() => _marked.Value = true;

    /// <summary>Marks the thread-pool work that <paramref name="start" /> queues, and not the caller.</summary>
    public T MarkQueuedWork<T>(Func<T> start)
    {
        _marked.Value = true;
        try
        {
            return start();
        }
        finally
        {
            _marked.Value = false;
        }
    }
}
