namespace MFTLib.Tests.TestSupport;

static class CancellationWaits
{
    /// <summary>
    ///     Completes as cancelled once <paramref name="cancellationToken" /> is cancelled and never completes otherwise:
    ///     a double that parks until its operation is cancelled, without a real-time delay.
    /// </summary>
    public static async Task UntilCancelledAsync(CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = cancellationToken.Register(
            static (state, token) => ((TaskCompletionSource)state!).TrySetCanceled(token),
            completion);
        await completion.Task.ConfigureAwait(false);
    }
}
