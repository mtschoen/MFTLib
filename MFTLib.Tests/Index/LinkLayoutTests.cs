using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>Capacities and geometry of the link region.</summary>
[TestClass]
public sealed class LinkLayoutTests
{
    [TestMethod]
    [DataRow(0u, 0u)]
    [DataRow(1u, 1024u)]
    [DataRow(8192u, 1024u)]
    [DataRow(8193u, 2048u)]
    [DataRow(3_792_000u, 524_288u)]
    public void BucketCount_IsAPowerOfTwoForEightLinksEach(uint links, uint buckets) =>
        Assert.AreEqual(buckets, LinkLayout.ComputeBucketCount(links));

    [TestMethod]
    public void TheRegion_FollowsTheNamePoolAndEveryPartIsPageAligned()
    {
        var offset = BlockLayout.LinkRegionOffset(100, 100, 10, 1000);

        Assert.AreEqual(BlockLayout.NamePoolOffset(100, 100, 10) + BlockLayout.PageSize, offset);
        Assert.AreEqual(2 * 4096L, LinkLayout.RowRegionBytes(200));
        Assert.AreEqual(4096L, LinkLayout.EntryRegionBytes(200));
        Assert.AreEqual(4096L, LinkLayout.BucketRegionBytes(200));
        Assert.AreEqual(offset + 5 * 4096, BlockLayout.TotalBlockBytes(100, 100, 10, 1000, 200));
        Assert.AreEqual(BlockLayout.NamePoolOffset(100, 100, 10) + 2 * BlockLayout.PageSize,
            BlockLayout.TotalBlockBytes(100, 100, 10, 1000, 0), "no link capacity costs no link byte");
    }

    [TestMethod]
    public void ThePostingRows_HoldOneWordPerSlotAndPerLinkRow() =>
        Assert.AreEqual(8192L, BlockLayout.PostingRowRegionBytes(1024, 1));

    [TestMethod]
    [DataRow(0u, 1000u, 0u)]
    [DataRow(1u, 1000u, 4097u)]
    [DataRow(16_383u, 1000u, 20_479u)]
    [DataRow(16_384u, 1000u, 20_480u)]
    [DataRow(16_385u, 1000u, 20_482u)]
    [DataRow(100_000u, 1000u, 125_000u)]
    [DataRow(1_500_000_000u, 1_000_000u, 1_875_000_000u)]
    [DataRow(100u, int.MaxValue - 1u, 1u)]
    public void ScanCapacity_UsesHeadroomAndTheCombinedRowClamp(uint used, uint slots, uint expected) =>
        Assert.AreEqual(expected, LinkLayout.PlanScanCapacity(used, slots));

    [TestMethod]
    public void ScanCapacity_UsesCheckedArithmeticPastUInt32()
    {
        Assert.AreEqual(LinkLayout.MaximumLinkCapacity, LinkLayout.PlanScanCapacity(uint.MaxValue, 0));
    }

    [TestMethod]
    public void ThePlan_ReservesAFifthOfTheSlotsAndGivesWayToThemAtTheLimit()
    {
        Assert.AreEqual(250_000u, BlockLayout.PlanCapacities(1_000_000, default).LinkCapacity);
        var largest = BlockLayout.PlanCapacities(uint.MaxValue, default);
        Assert.AreEqual((ulong)int.MaxValue, (ulong)largest.SlotCapacity + largest.LinkCapacity);
        Assert.AreEqual(700_000u, BlockLayout.PlanCapacities(100, new BlockCapacities(0, 0, 0, 0, 700_000)).LinkCapacity);
    }

    [TestMethod]
    [DataRow(0u, 1000u, 4096u)]
    [DataRow(200u, 1000u, 400u)]
    [DataRow(1_500_000_000u, 1000u, 2_147_482_647u)]
    [DataRow(5u, 2_147_483_646u, 1u)]
    public void Growth_DoublesUpToWhatFitsBesideTheSlots(uint links, uint slots, uint grown) =>
        Assert.AreEqual(grown, LinkLayout.GrowCapacity(links, slots));

    [TestMethod]
    public void AWatchGrowth_AtTheLinkClampOrPastTheSharedLimit_Refuses()
    {
        var names = default(NameUsage);
        var full = new BlockCapacities(1000, 1000, 4096, 16, LinkLayout.LargestCapacityBeside(1000));

        Assert.ThrowsExactly<InvalidOperationException>(() => WatchGrowthPlan.Plan(full, 10, WriteRefusal.Links, 0, names));
        Assert.ThrowsExactly<InvalidOperationException>(() => WatchGrowthPlan.Plan(full, 10, WriteRefusal.Slots, 2000, names));
    }
}
