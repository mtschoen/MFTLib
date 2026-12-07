using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
public class DefaultElevatedEntryRunnerConnectTests
{
    [TestMethod]
    public async Task ConnectVolumePipeAsync_CancelledBeforeAnyServerListens_ThrowsOperationCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var pipeName = PipeNames.Unique("mftlib-connect-test");

        try
        {
            await DefaultElevatedEntryRunner.ConnectVolumePipeAsync(
                pipeName, BrokerLiveness.ElevatedConnectTimeout, new FakeTimeProvider(), cancellation.Token)
                .WaitAsync(HangGuard, TestContext.CancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        Assert.Fail("Expected the cancelled connect to throw.");
    }

    public TestContext TestContext { get; set; } = null!;
}
