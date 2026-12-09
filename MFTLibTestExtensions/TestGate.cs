namespace MFTLibTestExtensions;

/// <summary>
///     One held step in a fake: <see cref="Entered" /> completes when the step reaches the gate,
///     and the step stays parked until <see cref="Release" />. A test uses the pair to order
///     another thread's work against the held step without sleeping.
/// </summary>
sealed class TestGate
{
    readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the held step has reached the gate.</summary>
    public Task Entered => _entered.Task;

    public void Release() => _released.TrySetResult();

    internal bool IsReleased => _released.Task.IsCompleted;

    internal void MarkEntered() => _entered.TrySetResult();

    internal Task WaitForReleaseAsync(CancellationToken cancellationToken)
    {
        return _released.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    ///     The blocking counterpart for a step that runs inside a synchronous callback. Ends with
    ///     <see cref="OperationCanceledException" /> when <paramref name="cancellationToken" /> is cancelled,
    ///     so a test that never releases the gate fails instead of wedging the thread that entered it.
    /// </summary>
    internal void WaitForRelease(CancellationToken cancellationToken)
    {
        WaitSynchronously(_released.Task, cancellationToken);
    }

    internal static void WaitSynchronously(Task task, CancellationToken cancellationToken)
    {
        task.Wait(cancellationToken);
    }
}
