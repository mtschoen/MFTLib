using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
[DoNotParallelize]
public sealed class EnumerationWalkLimitTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestCleanup]
    public void Cleanup() => EnumerationWalkLimit.Hooks.ResetToDefaults();

    [TestMethod]
    public async Task EnterAsync_WhenEveryPermitIsHeld_WaitsUntilOneIsReturned()
    {
        var reservation = await EnumerationWalkTestSupport.ReserveSlotsAsync(0, TestContext.CancellationToken);
        try
        {
            var entering = EnumerationWalkLimit.EnterAsync(CancellationToken.None).AsTask();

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
        EnumerationWalkLimit.Hooks._walkQueued = cancellation.Cancel;
        using (await EnumerationWalkTestSupport.ReserveSlotsAsync(0, TestContext.CancellationToken))
        {
            var thrown = await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
                await EnumerationWalkLimit.EnterAsync(cancellation.Token));

            Assert.AreEqual(cancellation.Token, thrown.CancellationToken);
        }

        using var everyPermit = await EnumerationWalkTestSupport.ReserveSlotsAsync(0, TestContext.CancellationToken);
    }
}
