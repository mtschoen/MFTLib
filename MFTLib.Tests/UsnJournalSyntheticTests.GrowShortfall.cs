using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>A journal that grew, but to less than Windows was asked for.</summary>
public partial class UsnJournalSyntheticTests
{
    const long OneGiB = 1024L * 1024 * 1024;

    [TestMethod]
    [DataRow(3 * OneGiB, false, 3 * OneGiB, 2 * OneGiB, DisplayName = "within the recommended cap")]
    [DataRow(10 * OneGiB, false, 4 * OneGiB, 2 * OneGiB, DisplayName = "clamped to the recommended cap")]
    [DataRow(10 * OneGiB, true, 10 * OneGiB, 4 * OneGiB, DisplayName = "above the cap by override")]
    public void GrowUsnJournal_ReadBackLargerThanBeforeButBelowAsked_ReportsGrewLessThanRequested(
        long requestedMaximumSize,
        bool allowAboveMaximumRecommendedSize,
        long askedOfWindows,
        long keptByWindows)
    {
        UseFakeHandle();
        UseDiskSpace(160UL * OneGiB); // 5 percent is 8 GiB, so the cap is 4 GiB
        long capturedMaximum = 0;
        UseTwoQueriesAndCreate(OneGiB, (ulong)keptByWindows, (maximum, _) => capturedMaximum = maximum, 0x4000000);

        using var volume = MftVolume.Open('C');
        var result = volume.Journal.GrowUsnJournal(requestedMaximumSize, 0x4000000, allowAboveMaximumRecommendedSize);

        Assert.AreEqual(askedOfWindows, capturedMaximum);
        Assert.AreEqual(UsnJournalGrowthOutcome.GrewLessThanRequested, result.Outcome);
        Assert.AreEqual(requestedMaximumSize, result.RequestedMaximumSize);
        Assert.AreEqual(4 * OneGiB, result.MaximumRecommendedSize);
        Assert.AreEqual(keptByWindows, result.JournalSettings.MaximumSize);
    }

    [TestMethod]
    [DataRow(72L * 1024 * 1024, false)]
    [DataRow(240L * 1024 * 1024, false)]
    [DataRow(240L * 1024 * 1024, true)]
    public void GrowUsnJournal_ReadBackRoundedDown_ReportsGrewLessThanRequestedAndStoredSize(
        long requestedMaximumSize,
        bool allowAboveMaximumRecommendedSize)
    {
        UseFakeHandle();
        UseDiskSpace(4_292_866_048UL); // 204 MiB recommended cap
        const long recommendedBytes = 204L * 1024 * 1024;
        const ulong preCallMaximumBytes = 64UL * 1024 * 1024;
        var effectiveTarget = allowAboveMaximumRecommendedSize
            ? requestedMaximumSize
            : Math.Min(requestedMaximumSize, recommendedBytes);
        var roundedReadBackBytes = effectiveTarget - (512L * 1024);
        long capturedMaximum = 0;
        UseTwoQueriesAndCreate(preCallMaximumBytes, (ulong)roundedReadBackBytes, (maximum, _) => capturedMaximum = maximum, 0x800000);

        using var volume = MftVolume.Open('C');
        var result = volume.Journal.GrowUsnJournal(requestedMaximumSize, 0x800000, allowAboveMaximumRecommendedSize);

        Assert.AreEqual(effectiveTarget, capturedMaximum);
        Assert.AreEqual(UsnJournalGrowthOutcome.GrewLessThanRequested, result.Outcome);
        Assert.AreEqual(requestedMaximumSize, result.RequestedMaximumSize);
        Assert.AreEqual(recommendedBytes, result.MaximumRecommendedSize);
        Assert.AreEqual(roundedReadBackBytes, result.JournalSettings.MaximumSize);
        Assert.AreEqual(0x800000L, result.JournalSettings.AllocationDelta);
    }
}
