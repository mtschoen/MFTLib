using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>The size asked of Windows is a whole number of MiB.</summary>
public partial class UsnJournalSyntheticTests
{
    const long OneMiB = 1024L * 1024;
    const long RecommendedCapBytes = 204 * OneMiB;
    const ulong VolumeBytesForRecommendedCap = 4_292_866_048UL;

    static UsnJournalGrowthResult GrowOnSmallVolume(
        long previousMaximumSize,
        long requestedMaximumSize,
        long keptMaximumSize,
        bool allowAboveMaximumRecommendedSize,
        List<long> askedOfWindows)
    {
        UseFakeHandle();
        UseDiskSpace(VolumeBytesForRecommendedCap);
        UseTwoQueriesAndCreate((ulong)previousMaximumSize, (ulong)keptMaximumSize,
            (maximum, _) => askedOfWindows.Add(maximum));

        using var volume = MftVolume.Open('C');
        return volume.Journal.GrowUsnJournal(requestedMaximumSize, 0x1000, allowAboveMaximumRecommendedSize);
    }

    [TestMethod]
    [DataRow((72 * OneMiB) + 1, false, 73 * OneMiB, UsnJournalGrowthOutcome.GrewAsRequested,
        DisplayName = "within the recommended cap")]
    [DataRow((73 * OneMiB) - 1, false, 73 * OneMiB, UsnJournalGrowthOutcome.GrewAsRequested,
        DisplayName = "one byte short of a whole MiB")]
    [DataRow(RecommendedCapBytes - 1, false, RecommendedCapBytes, UsnJournalGrowthOutcome.GrewAsRequested,
        DisplayName = "rounds up to the cap")]
    [DataRow((240 * OneMiB) + 1, false, RecommendedCapBytes, UsnJournalGrowthOutcome.GrewClampedToMaximumRecommended,
        DisplayName = "clamped to the cap, never past it")]
    [DataRow(RecommendedCapBytes + 1, false, RecommendedCapBytes, UsnJournalGrowthOutcome.GrewClampedToMaximumRecommended,
        DisplayName = "one byte above the cap")]
    [DataRow((240 * OneMiB) + 1, true, 241 * OneMiB, UsnJournalGrowthOutcome.GrewAboveMaximumRecommendedByOverride,
        DisplayName = "above the cap by override")]
    public void GrowUsnJournal_UnalignedRequest_AsksWindowsForTheNextWholeMiB(
        long requestedMaximumSize,
        bool allowAboveMaximumRecommendedSize,
        long expectedAsk,
        UsnJournalGrowthOutcome expectedOutcome)
    {
        var askedOfWindows = new List<long>();

        var result = GrowOnSmallVolume(64 * OneMiB, requestedMaximumSize, expectedAsk,
            allowAboveMaximumRecommendedSize, askedOfWindows);

        Assert.AreEqual(expectedAsk, askedOfWindows.Single());
        Assert.AreEqual(expectedOutcome, result.Outcome);
        Assert.AreEqual(requestedMaximumSize, result.RequestedMaximumSize);
        Assert.AreEqual(expectedAsk, result.JournalSettings.MaximumSize);
    }

    [TestMethod]
    public void GrowUsnJournal_ReadBackBetweenRequestAndAlignedAsk_ReportsGrewLessThanRequested()
    {
        var askedOfWindows = new List<long>();

        var result = GrowOnSmallVolume(64 * OneMiB, (72 * OneMiB) + 1, (72 * OneMiB) + (512 * 1024),
            allowAboveMaximumRecommendedSize: false, askedOfWindows);

        Assert.AreEqual(73 * OneMiB, askedOfWindows.Single());
        Assert.AreEqual(UsnJournalGrowthOutcome.GrewLessThanRequested, result.Outcome);
    }

    [TestMethod]
    [DataRow((100 * OneMiB) + (512 * 1024), (100 * OneMiB) + (512 * 1024), DisplayName = "unaligned size already held")]
    [DataRow(101 * OneMiB, (100 * OneMiB) + 1, DisplayName = "rounds up to the size held")]
    public void GrowUsnJournal_RequestAlreadyHeld_SendsNothing(long previousMaximumSize, long requestedMaximumSize)
    {
        var askedOfWindows = new List<long>();

        var result = GrowOnSmallVolume(previousMaximumSize, requestedMaximumSize, previousMaximumSize,
            allowAboveMaximumRecommendedSize: false, askedOfWindows);

        Assert.IsEmpty(askedOfWindows);
        Assert.AreEqual(UsnJournalGrowthOutcome.AlreadyAtOrAboveTarget, result.Outcome);
    }

    [TestMethod]
    public void GrowUsnJournal_OverrideAtTheLargestWholeMiB_IsSentUnchanged()
    {
        const long largestWholeMiB = long.MaxValue - (long.MaxValue % OneMiB);
        var askedOfWindows = new List<long>();

        GrowOnSmallVolume(64 * OneMiB, largestWholeMiB, largestWholeMiB,
            allowAboveMaximumRecommendedSize: true, askedOfWindows);

        Assert.AreEqual(largestWholeMiB, askedOfWindows.Single());
    }

    [TestMethod]
    [DataRow(long.MaxValue)]
    [DataRow(long.MaxValue - (long.MaxValue % OneMiB) + 1)]
    public void GrowUsnJournal_OverrideWithNoWholeMiBAbove_ThrowsAndSendsNothing(long requestedMaximumSize)
    {
        var askedOfWindows = new List<long>();

        var exception = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => GrowOnSmallVolume(
            64 * OneMiB, requestedMaximumSize, 64 * OneMiB, allowAboveMaximumRecommendedSize: true, askedOfWindows));

        Assert.AreEqual("maximumSize", exception.ParamName);
        Assert.IsEmpty(askedOfWindows);
    }
}
