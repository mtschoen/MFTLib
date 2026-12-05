namespace MFTLib.Tests.TestSupport;

static class Polling
{
    /// <summary>Polls a condition another thread makes true, bounded by <paramref name="hangGuard" />.</summary>
    public static async Task UntilAsync(Func<bool> condition, TimeSpan hangGuard)
    {
        using var guard = new CancellationTokenSource(hangGuard);
        while (!condition())
        {
            await Task.Delay(1, guard.Token);
        }
    }
}
