using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The run list of record 0's $DATA is the only map of the MFT, so what ends it and what it may claim decide
// whether a volume parses at all.
public partial class NativeMftProcessingTests
{
    // Record 0 of a built image starts one cluster in; its $DATA is the first attribute, after the 0x38-byte header.
    const int RecordZeroDataAttribute = 4096 + 0x38;

    const int RunListStart = 0x40;
    const int LowestVcnOffset = 0x10;
    const int HighestVcnOffset = 0x18;

    // The one run the helper writes takes four bytes: its header, a two-byte length and a one-byte offset.
    const int OneRunLength = 4;

    // Room for a header and either field at nine bytes, so only the width of a field can refuse the run.
    const int WideRunLength = 1 + 9 + 2;

    [TestMethod]
    public void ParseMFTRecords_RunListWithoutATerminator_EndsAtTheEndOfItsAttribute()
    {
        var terminated = NativeTestHooks.ParseImage(SyntheticNtfsImage.Build(64));
        var image = SyntheticNtfsImage.Build(64);
        EndAttributeAt(image, RunListStart + OneRunLength);

        var result = NativeTestHooks.ParseImage(image);

        Assert.AreEqual(string.Empty, result.ErrorMessage);
        Assert.AreEqual(terminated.TotalRecords, result.TotalRecords);
        Assert.AreEqual(terminated.UsedRecords, result.UsedRecords);
        Assert.IsGreaterThan(0UL, result.UsedRecords);
    }

    [TestMethod]
    [DataRow(RunListStart + OneRunLength - 1, 0x12, DisplayName = "run cut off before its last field byte")]
    [DataRow(RunListStart + WideRunLength, 0x92, DisplayName = "offset field wider than eight bytes")]
    [DataRow(RunListStart + WideRunLength, 0x19, DisplayName = "length field wider than eight bytes")]
    public void ParseMFTRecords_RunListWithAMalformedRun_FailsWithNoDataRuns(int attributeLength, int runHeader)
    {
        var image = SyntheticNtfsImage.Build(64);
        EndAttributeAt(image, attributeLength);
        image[RecordZeroDataAttribute + RunListStart] = (byte)runHeader;

        var result = NativeTestHooks.ParseImage(image);

        Assert.AreEqual("MFT record 0 has no data runs", result.ErrorMessage);
        Assert.AreEqual(0UL, result.UsedRecords);
    }

    // Build(64) lays 16 clusters, so the attribute's range is VCN 0 to 15.
    [TestMethod]
    [DataRow(16, DisplayName = "the list ends a cluster early")]
    [DataRow(14, DisplayName = "the list runs a cluster past the range")]
    [DataRow(1, DisplayName = "a nonzero range far short of the list")]
    [DataRow(-1, DisplayName = "an empty range")]
    public void ParseMFTRecords_RunListNotCoveringItsVcnRange_FailsWithNoDataRuns(long highestVcn)
    {
        var image = SyntheticNtfsImage.Build(64);
        BitConverter.GetBytes(highestVcn).CopyTo(image, RecordZeroDataAttribute + HighestVcnOffset);

        AssertInvalidExtensionInput(image, "MFT record 0 has no data runs");
    }

    // Two runs of one cluster, the second sparse: it names no cluster, so it must not be read as the one before it.
    [TestMethod]
    public void ParseMFTRecords_RunListWithASparseRun_FailsWithNoDataRuns()
    {
        var image = BuildEightFileImage(8 * 1024);
        byte[] runs = [0x11, 0x01, 0x01, 0x01, 0x01, 0x00];
        runs.CopyTo(image, RecordZeroDataAttribute + RunListStart);

        AssertInvalidExtensionInput(image, "MFT record 0 has no data runs");
    }

    // A nonresident attribute list is read from its first cluster, so its one piece must start the stream.
    [TestMethod]
    public void ParseMFTRecords_AttributeListNotStartingAtItsFirstCluster_FailsTheParse()
    {
        var image = BuildNonResidentAttributeListImage();
        var listAttribute = RecordZeroDataAttribute + 0x48;
        BitConverter.GetBytes(1L).CopyTo(image, listAttribute + LowestVcnOffset);
        BitConverter.GetBytes(1L).CopyTo(image, listAttribute + HighestVcnOffset);

        AssertInvalidExtensionInput(image, "The volume could not be read completely.");
    }

    // Shortens record 0's $DATA to attributeLength bytes and puts the end marker where the next attribute would start.
    static void EndAttributeAt(byte[] image, int attributeLength)
    {
        image[RecordZeroDataAttribute + 4] = (byte)attributeLength;
        SyntheticNtfsImage.WriteEndMarker(image, RecordZeroDataAttribute + attributeLength);
    }
}
