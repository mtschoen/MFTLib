using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// A resident $DATA's size is its value length, which an untrusted record can set to anything, so a value that does not
// lie inside its attribute makes the record unreadable.
public partial class NativeMftProcessingTests
{
    [TestMethod]
    [DataRow(0xF0000000U, (ushort)0x18, DisplayName = "a length past the record")]
    [DataRow(7U, (ushort)0x18, DisplayName = "a length one byte past the attribute")]
    [DataRow(0U, (ushort)0x10, DisplayName = "a value starting inside the header")]
    [DataRow(0U, (ushort)0x28, DisplayName = "a value starting past the attribute")]
    public void ParseMFTRecords_ResidentDataOutsideItsAttribute_ReturnsNoRowForTheRecord(uint excess,
        ushort valueOffset)
    {
        // Two content bytes in a 0x20-byte attribute leave room for eight from the value offset.
        var image = BuildImageWithResidentData(excess, valueOffset);

        Assert.AreSequenceEqual(["f1.bin", "f3.bin"], ReadNames(image));
    }

    [TestMethod]
    public void ParseMFTRecords_ResidentDataFillingItsAttribute_KeepsTheRecordAndItsSize()
    {
        var image = BuildImageWithResidentData(6, 0x18);

        using var volume = NativeTestHooks.OpenMemoryVolume(image);
        using var result = new MftResult(MFTLibNative.Hooks._parseMftRecordsWithProgress(volume.Handle, false, 256,
            IntPtr.Zero, default));
        var record = result.ToRecords().Single(candidate => candidate.FileName == "f2.bin");

        Assert.AreEqual(8L, record.Size);
    }

    static byte[] BuildImageWithResidentData(uint excess, ushort valueOffset)
    {
        var records = new Dictionary<int, DumpRecord>
        {
            [1] = new("f1.bin", 5) { Content = [1] },
            [2] = new("f2.bin", 5) { Content = [1, 2], ValueLengthExcess = excess, ValueOffset = valueOffset },
            [3] = new("f3.bin", 5) { Content = [3] }
        };
        return SyntheticNtfsImage.Build(MftDumpFixture.Build(1024, 4, records));
    }
}
