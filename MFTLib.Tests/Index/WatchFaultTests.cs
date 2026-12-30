using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public class WatchFaultTests
{
    [TestMethod]
    [DataRow(WatchFaultKind.Volume, true)]
    [DataRow(WatchFaultKind.Apply, true)]
    [DataRow(WatchFaultKind.CatchUpLost, false)]
    [DataRow(WatchFaultKind.Subscriber, false)]
    [DataRow(WatchFaultKind.Channel, false)]
    [DataRow(WatchFaultKind.Recovery, false)]
    [DataRow(WatchFaultKind.RescanRestart, false)]
    public void IsRecovering_ClassifiesFaultBoundary(WatchFaultKind kind, bool expected)
    {
        var fault = new WatchFault(kind, new VolumeKey('T'), new IOException("watch failure"));

        Assert.AreEqual(expected, fault.IsRecovering);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void IsRecovering_CatchUpLossUsesTheReportedRecoveryDecision(bool isRetried)
    {
        var fault = WatchFault.ForLostCatchUp(new VolumeKey('T'), new JournalCatchUpLostException("lost scan catch-up"), isRetried);

        Assert.AreEqual(WatchFaultKind.CatchUpLost, fault.Kind);
        Assert.AreEqual(isRetried, fault.IsRecovering);
    }

    [TestMethod]
    [DataRow(WatchFaultKind.Subscriber)]
    [DataRow(WatchFaultKind.Channel)]
    [DataRow(WatchFaultKind.Recovery)]
    [DataRow(WatchFaultKind.RescanRestart)]
    public void IsRecovering_ContinuingCatchUpExceptionDoesNotChangeAnotherBoundary(WatchFaultKind kind)
    {
        var lost = WatchFault.ForLostCatchUp(new VolumeKey('T'), new JournalCatchUpLostException("lost scan catch-up"), isRetried: true);

        var fault = lost with { Kind = kind };

        Assert.IsFalse(fault.IsRecovering);
    }

    [TestMethod]
    public void IsRecovering_RetriedLossDoesNotCarryOverToAnotherException()
    {
        var lost = WatchFault.ForLostCatchUp(new VolumeKey('T'), new JournalCatchUpLostException("lost scan catch-up"), isRetried: true);

        var fault = lost with { Exception = new IOException("another failure") };

        Assert.IsFalse(fault.IsRecovering);
    }
}
