namespace MFTLib.Index;

/// <summary>
///     One admitted watch request, stored in its scan's <see cref="WatchRequests" /> and compared by reference
///     only: each admission after a withdrawal is a new object, so a start's cancellation cleanup withdraws the
///     view's request only while it is still the one that start admitted, no sibling start remains on it and none
///     has settled on it.
/// </summary>
internal sealed class WatchRequest
{
    /// <summary>
    ///     The attempt and caller token each start still pending on this request waits with, one entry per start.
    /// </summary>
    internal List<PendingStart> PendingStarts { get; } = [];

    /// <summary>
    ///     Whether any start on this request ended other than by cancellation, a failed or refused one included.
    ///     Never cleared: from then on a cancelled start leaves the request alone, and only a stop, the view's
    ///     disposal or a rescan that publishes a block that cannot be watched withdraws it.
    /// </summary>
    internal bool HasSettledStart { get; set; }
}

/// <summary>One consumer start attempt, whose task every start that joined it waits for.</summary>
internal sealed class ConsumerStart
{
    readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Task => _completion.Task;
    public void Complete() => _completion.TrySetResult();
    public void Fail(Exception exception) => _completion.TrySetException(exception);
}

/// <summary>One caller's start that still waits for <paramref name="Attempt" />.</summary>
internal readonly record struct PendingStart(ConsumerStart Attempt, CancellationToken CancellationToken);
