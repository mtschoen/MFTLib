using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.SyntheticNtfsImage;

namespace MFTLib.Tests;

// A sole extent may leave both its VCNs zero whatever it maps, so its runs are not compared with a range. Runs too
// short for what the attribute must hold are still refused by the length and contiguity checks.
public partial class NativeMftProcessingTests
{
    // The $MFT's first 64 clusters in record 0, and 32 more in an extension record that the attribute list names.
    const int FirstExtentClusters = 64;
    const int ListCluster = 100;
    const int ExtensionDataAttribute = 5120 + 0x38;

    [TestMethod]
    [DataRow(4, DisplayName = "one cluster")]
    [DataRow(64, DisplayName = "sixteen clusters")]
    public void ParseMFTRecords_SingleExtentDeclaringNoVcnRange_MapsEveryCluster(int recordCount)
    {
        var image = SyntheticNtfsImage.Build(recordCount);
        DeclareNoVcnRange(image, RecordZeroDataAttribute);

        var result = NativeTestHooks.ParseImage(image);

        Assert.AreEqual(string.Empty, result.ErrorMessage);
        Assert.AreEqual((ulong)recordCount, result.TotalRecords);
    }

    // The list is two clusters long, and only reading it through both finds the extension extent.
    [TestMethod]
    public void ParseMFTRecords_AttributeListDeclaringNoVcnRange_IsReadThroughEveryCluster()
    {
        var image = BuildImageWithTwoClusterList(listClustersMapped: 2);

        var result = NativeTestHooks.ParseImage(image);

        Assert.AreEqual(string.Empty, result.ErrorMessage);
        Assert.AreEqual(384UL, result.TotalRecords);
    }

    [TestMethod]
    public void ParseMFTRecords_UndeclaredRangeShorterThanTheValidData_FailsTheParse()
    {
        var image = SyntheticNtfsImage.Build(64);
        DeclareNoVcnRange(image, RecordZeroDataAttribute);
        image[RecordZeroDataAttribute + RunListStart + 1] = 8; // eight of the sixteen clusters

        AssertInvalidExtensionInput(image, "The MFT valid data length does not fit its data runs");
    }

    [TestMethod]
    public void ParseMFTRecords_UndeclaredRangeShorterThanTheAttributeList_FailsTheParse()
    {
        var image = BuildImageWithTwoClusterList(listClustersMapped: 1);

        AssertInvalidExtensionInput(image, "The volume could not be read completely.");
    }

    [TestMethod]
    public void ParseMFTRecords_UndeclaredRangeShorterThanTheNextExtentStarts_FailsTheParse()
    {
        var image = BuildImageWithTwoClusterList(listClustersMapped: 2);
        DeclareNoVcnRange(image, RecordZeroDataAttribute);
        image[RecordZeroDataAttribute + RunListStart + 1] = FirstExtentClusters / 2;

        AssertInvalidExtensionInput(image, "The MFT data extents are not contiguous");
    }

    // A later extent starts past VCN zero, so a highest VCN of zero is an inverted range, not an undeclared one.
    [TestMethod]
    public void ParseMFTRecords_LaterExtentWithAHighestVcnOfZero_FailsTheParse()
    {
        var image = BuildImageWithTwoClusterList(listClustersMapped: 2);
        BitConverter.GetBytes(0L).CopyTo(image, ExtensionDataAttribute + HighestVcnOffset);

        AssertInvalidExtensionInput(image, "MFT extension record has a malformed attribute");
    }

    static void DeclareNoVcnRange(byte[] image, int attribute)
    {
        BitConverter.GetBytes(0L).CopyTo(image, attribute + LowestVcnOffset);
        BitConverter.GetBytes(0L).CopyTo(image, attribute + HighestVcnOffset);
    }

    // Record 0 with a nonresident attribute list of two clusters that declares no VCN range, naming the extension
    // extent in record 1.
    static byte[] BuildImageWithTwoClusterList(int listClustersMapped)
    {
        var image = BuildBootSector();
        WriteFileRecord(image, MftRunOffset);
        var listAttribute = RecordZeroDataAttribute + WriteNonResidentDataAttribute(image, RecordZeroDataAttribute,
            96L * 4096, 1, FirstExtentClusters);
        WriteNonResidentDataAttribute(image, listAttribute, 2 * 4096, ListCluster, listClustersMapped);
        image[listAttribute] = 0x20; // AttributeList
        DeclareNoVcnRange(image, listAttribute);
        WriteEndMarker(image, listAttribute + 0x48);
        WriteAttributeListEntry(image, ListCluster * 4096, 1, FirstExtentClusters);
        WriteMftExtensionRecord(image, 5120, 2, FirstExtentClusters, 65, 32);
        return image;
    }
}
