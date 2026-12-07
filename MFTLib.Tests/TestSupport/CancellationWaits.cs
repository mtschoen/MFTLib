namespace MFTLib.Tests.TestSupport;

static class CancellationWaits
{
    /// <summary>
    ///     Completes as cancelled once <paramref name="cancellationToken" /> is cancelled and never completes otherwise:
    ///     a double that parks until its operation is cancelled, without a real-time delay.
    /// </summary>
    public static Task UntilCancelledAsync(CancellationToken cancellationToken) =>
        new TaskCompletionSource().Task.WaitAsync(cancellationToken);
}
