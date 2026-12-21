using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.TestSupport;

static class CancellationAssertions
{
    /// <summary>Awaits <paramref name="action" /> and requires an <see cref="OperationCanceledException" /> or a derived type.</summary>
    internal static async Task ThrowsCancellationAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            return;
        }

        Assert.Fail("Expected an OperationCanceledException (or a derived type such as TaskCanceledException).");
    }
}
