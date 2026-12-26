using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
[DoNotParallelize]
public sealed class WalkLimitTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestCleanup]
    public void Cleanup() => WalkLimit.Hooks.ResetToDefaults();

    [TestMethod]
    public async Task EnterAsync_WhenEveryPermitIsHeld_WaitsUntilOneIsReturned()
    {
        var reservation = await WalkTestSupport.ReserveSlotsAsync(0, TestContext.CancellationToken);
        try
        {
            var entering = WalkLimit.EnterAsync(CancellationToken.None).AsTask();

            Assert.IsFalse(entering.IsCompleted);
            reservation.Dispose();
            using var lease = await entering.WaitAsync(TestContext.CancellationToken);
            Assert.IsNotNull(lease);
        }
        finally
        {
            reservation.Dispose();
        }
    }

    [TestMethod]
    public async Task EnterAsync_CancelledWhileQueued_ThrowsCancellationAndTakesNoPermit()
    {
        using var cancellation = new CancellationTokenSource();
        WalkLimit.Hooks._walkQueued = cancellation.Cancel;
        using (await WalkTestSupport.ReserveSlotsAsync(0, TestContext.CancellationToken))
        {
            var thrown = await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
                await WalkLimit.EnterAsync(cancellation.Token));

            Assert.AreEqual(cancellation.Token, thrown.CancellationToken);
        }

        using var everyPermit = await WalkTestSupport.ReserveSlotsAsync(0, TestContext.CancellationToken);
    }
}
