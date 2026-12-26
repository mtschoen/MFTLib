using System.Runtime.InteropServices;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.SyntheticNtfsImage;

namespace MFTLib.Tests;

// NTFS holds an attribute list to 256 KiB, and the walk over the extension records it names honours cancellation.
public partial class NativeMftProcessingTests
{
    const long LargestAttributeList = 256 * 1024;

    [TestMethod]
    [DataRow(LargestAttributeList + 1, "The MFT attribute list is larger than NTFS allows",
        DisplayName = "one byte past the largest list")]
    [DataRow(LargestAttributeList, "", DisplayName = "the largest list")]
    public void ParseMFTRecords_NonresidentAttributeList_IsHeldToTheNtfsLimit(long listSize, string expected)
    {
        var data = BuildBootSector();
        WriteFileRecord(data, MftRunOffset);
        const int dataAttribute = MftRunOffset + 0x38;
        var listAttribute = dataAttribute + WriteNonResidentDataAttribute(data, dataAttribute, 4096, 1, 1);
        // 65 clusters from cluster 2, all zeros: an empty list whatever length the attribute declares.
        WriteNonResidentDataAttribute(data, listAttribute, listSize, 2, 65);
        data[listAttribute] = 0x20; // AttributeList
        WriteEndMarker(data, listAttribute + 0x48);

        var result = NativeTestHooks.ParseImage(data);

        Assert.AreEqual(expected, result.ErrorMessage);
    }

    // The list names an extension record that is not a FILE record, so a walk that reads it fails on it.
    [TestMethod]
    public void ParseMFTRecords_CancelRequested_StopsBeforeReadingExtensionRecords()
    {
        var data = BuildBootSector();
        WriteFileRecord(data, MftRunOffset);
        const int dataAttribute = MftRunOffset + 0x38;
        var listAttribute = dataAttribute + WriteNonResidentDataAttribute(data, dataAttribute, 4096, 1, 1);
        WriteEndMarker(data, listAttribute + WriteResidentAttributeList(data, listAttribute, (1, 1)));
        using var control = new ParseControlBlock();
        control.RequestCancel();
        using var volume = NativeTestHooks.OpenMemoryVolume(data);

        var resultPointer = MFTLibNative.Hooks._parseMftRecordsWithProgress(volume.Handle, false, 256,
            control.Pointer, default);
        try
        {
            var result = Marshal.PtrToStructure<MftParseResult>(resultPointer);
            Assert.AreEqual("Parse cancelled", result.ErrorMessage);
            Assert.AreEqual(1u, result.Cancelled);
        }
        finally
        {
            MFTLibNative.Hooks._freeMftResult(resultPointer);
        }
    }
}
