using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A failed outcome always reports why: its factory requires the message, so status projects it as the root's
///     failure, and the MFT reason travels only with the kind it explains.
/// </summary>
[TestClass]
public class ScanOutcomeTests
{
    [TestMethod]
    public void Failed_ProjectsItsMessageAsTheRootFailure()
    {
        var outcome = FileIndex.ScanOutcome.Failed(RootFailureKind.ProducerFailed, "elevation declined");

        Assert.AreEqual("elevation declined", outcome.Failure?.Failure.Message);
        Assert.AreEqual(RootFailureKind.ProducerFailed, outcome.Failure?.Failure.Kind);
        Assert.IsNull(outcome.Produced);
    }

    [TestMethod]
    [DataRow(RootFailureKind.MftUnavailable, MftUnavailableReason.ElevationDeclined)]
    [DataRow(RootFailureKind.ProducerFailed, null)]
    public void Failed_KeepsTheMftReasonOnlyForMftUnavailable(RootFailureKind kind, MftUnavailableReason? expected)
    {
        var outcome = FileIndex.ScanOutcome.Failed(kind, "the MFT could not serve the root",
            MftUnavailableReason.ElevationDeclined);

        Assert.AreEqual(expected, outcome.Failure?.MftUnavailable);
    }
}
