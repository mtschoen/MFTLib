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

    // Shortens record 0's $DATA to attributeLength bytes and puts the end marker where the next attribute would start.
    static void EndAttributeAt(byte[] image, int attributeLength)
    {
        image[RecordZeroDataAttribute + 4] = (byte)attributeLength;
        SyntheticNtfsImage.WriteEndMarker(image, RecordZeroDataAttribute + attributeLength);
    }
}
