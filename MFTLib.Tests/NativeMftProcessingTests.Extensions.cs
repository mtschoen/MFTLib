using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.SyntheticNtfsImage;

namespace MFTLib.Tests;

public partial class NativeMftProcessingTests
{
    // --- ReadNonResidentData success path ---

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ParseMFTRecords_NonResidentAttributeList_RequiresReadableData(bool failAttributeListAllocation)
    {
        // Non-resident AttributeList with data runs pointing to valid data in the file.
        var data = BuildBootSector();
        WriteFileRecord(data, 4096);

        // Attribute 1: Data (non-resident) -> clusters 1..256 (1MB)
        const int a1 = 4096 + 0x38;
        var a1Len = WriteNonResidentDataAttribute(data, a1, 1024L * 1024, 1, 256);

        // Attribute 2: Non-resident AttributeList with data at cluster 260
        // The data at cluster 260 is all zeros -> empty/invalid entries -> no extensions
        var a2 = a1 + a1Len;
        data[a2] = 0x20; // TypeCode = AttributeList
        data[a2 + 4] = 0x48; // RecordLength = 72
        data[a2 + 8] = 0x01; // FormCode = non-resident
        data[a2 + 0x20] = 0x40; // MappingPairsOffset
        // Size = 512 bytes (small, but enough to test the read path)
        var attrListSize = BitConverter.GetBytes(512L);
        Array.Copy(attrListSize, 0, data, a2 + 0x28, 8); // AllocatedLength
        Array.Copy(attrListSize, 0, data, a2 + 0x30, 8); // FileSize
        Array.Copy(attrListSize, 0, data, a2 + 0x38, 8); // ValidDataLength
        // Data run: 1 cluster at cluster 128 (offset 524,288, within our 2MB file)
        data[a2 + 0x40] = 0x21; // 1-byte length, 2-byte offset
        data[a2 + 0x41] = 0x01; // 1 cluster
        data[a2 + 0x42] = 0x80;
        data[a2 + 0x43] = 0x00; // cluster 128
        data[a2 + 0x44] = 0x00; // terminator

        WriteEndMarker(data, a2 + 0x48);

        if (failAttributeListAllocation)
        {
            NativeTestHooks.NativeSetAllocFailCountdown(2);
        }

        var result = NativeTestHooks.ParseImage(data);
        if (failAttributeListAllocation)
        {
            Assert.AreEqual("The volume could not be read completely.", result.ErrorMessage);
            Assert.AreEqual(0UL, result.UsedRecords);
            Assert.AreEqual(IntPtr.Zero, result.Entries);
        }
        else
        {
            Assert.AreEqual(string.Empty, result.ErrorMessage);
            Assert.AreEqual(1024UL, result.TotalRecords);
        }
    }

    [TestMethod]
    public void ParseMFTRecords_DuplicateExtensionReferences_AreDeduplicated()
    {
        var data = BuildBootSector();
        WriteFileRecord(data, 4096);
        const int dataAttribute = 4096 + 0x38;
        var dataLength = WriteNonResidentDataAttribute(data, dataAttribute, 72L * 1024, 1, 16);
        var attributeList = dataAttribute + dataLength;
        var attributeListLength = WriteResidentAttributeList(data, attributeList, (1, 16), (2, 17), (1, 16));
        WriteEndMarker(data, attributeList + attributeListLength);

        WriteMftExtensionRecord(data, 5120, 2, 16, 100, 1);
        WriteMftExtensionRecord(data, 6144, 3, 17, 101, 1);

        var result = NativeTestHooks.ParseImage(data);
        Assert.AreEqual(string.Empty, result.ErrorMessage);
        Assert.AreEqual(72UL, result.TotalRecords);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public void ParseMFTRecords_MalformedExtensionRecord_FailsTheParse(int malformedKind)
    {
        var data = BuildBootSector();
        WriteFileRecord(data, 4096);
        const int dataAttribute = 4096 + 0x38;
        var dataLength = WriteNonResidentDataAttribute(
            data, dataAttribute, 1024L * 1024, 1, 256);
        var attributeList = dataAttribute + dataLength;
        var attributeListLength = WriteResidentAttributeList(data, attributeList, (1, 256));
        WriteEndMarker(data, attributeList + attributeListLength);

        const int extensionRecord = 5120;
        if (malformedKind != 0)
        {
            WriteFileRecord(data, extensionRecord, 2, baseReference: MftReference);
            const int extensionAttribute = extensionRecord + 0x38;
            data[extensionAttribute] = 0x80;
            if (malformedKind == 2)
            {
                data[extensionAttribute + 4] = 0x18;
                data[extensionAttribute + 8] = 1; // nonresident header cannot fit
                WriteEndMarker(data, extensionAttribute + 0x18);
            }
            else if (malformedKind == 3)
            {
                WriteEndMarker(data, extensionAttribute);
                data[extensionRecord + 510] = 0;
            }
        }

        var result = NativeTestHooks.ParseImage(data);
        var expected = malformedKind switch
        {
            0 => "Invalid MFT extension record magic",
            3 => "MFT extension record has an invalid fixup",
            _ => "MFT extension record has a malformed attribute"
        };
        Assert.AreEqual(expected, result.ErrorMessage);
        Assert.AreEqual(0UL, result.UsedRecords);
        Assert.AreEqual(IntPtr.Zero, result.Entries);
    }

    // --- Extension record Data attribute parsing ---

    [TestMethod]
    [DataRow(false, false, false, false)]
    [DataRow(true, false, false, false)]
    [DataRow(false, true, false, false)]
    [DataRow(true, true, false, false)]
    [DataRow(true, true, true, false)]
    [DataRow(true, false, false, true)]
    public void ParseMFTRecords_ResidentAttributeList_WithExtensionRecord(
        bool metadataFirst, bool reverseDataOrder, bool uncoveredData, bool namedData)
    {
        // Record 1 reaches records 64..67. An earlier metadata reference must not
        // prevent that merge; a second data extension at record 64 requires VCN ordering.
        var data = BuildBootSector();

        // --- Record 0 at offset 4096 ---
        WriteFileRecord(data, 4096);

        // The base run covers records 0..63.
        const int a1 = 4096 + 0x38;
        var expectedRecords = reverseDataOrder ? 72 : 68;
        var a1Len = WriteNonResidentDataAttribute(data, a1, expectedRecords * 1024L, 1, 16);

        // Use the existing list writer, then give the metadata entry its type and name.
        var a2 = a1 + a1Len;
        var secondDataRecord = uncoveredData ? 68U : 64U; // record 68 lies in the extent it would itself describe
        var metadataRecord = namedData ? 9999U : 65U;
        (uint Segment, long LowestVcn)[] references = reverseDataOrder
            ? metadataFirst
                ? [(metadataRecord, 0), (secondDataRecord, 17), (1, 16), (0, 0)]
                : [(secondDataRecord, 17), (1, 16), (metadataRecord, 0), (0, 0)]
            : metadataFirst
                ? [(metadataRecord, 0), (1, 16), (0, 0)]
                : [(1, 16), (metadataRecord, 0), (0, 0)];
        var a2Len = WriteResidentAttributeList(data, a2, references);
        for (var index = 0; index < references.Length; index++)
        {
            var entry = a2 + 0x18 + (index * AttributeListEntrySize);
            if (references[index].Segment == metadataRecord)
            {
                data[entry] = namedData ? (byte)0x80 : (byte)0x30;
                data[entry + 6] = namedData ? (byte)1 : (byte)0;
                data[entry + 7] = namedData ? (byte)26 : (byte)0;
                data[entry + 26] = namedData ? (byte)'x' : (byte)0;
            }
        }

        // End marker
        WriteEndMarker(data, a2 + a2Len);

        // --- Record 1 at offset 5120 (4096 + 1024) ---
        // Its Data extent at cluster 100 adds four records.
        WriteMftExtensionRecord(data, 5120, 0x0002, 16, 100, 1);
        if (reverseDataOrder)
        {
            WriteMftExtensionRecord(data, 100 * 4096, 0x0002, 17, 101, 1);
        }

        WriteFileRecord(data, (100 * 4096) + 1024, 0x0002);
        WriteEndMarker(data, (100 * 4096) + 1024 + 0x38);

        var result = NativeTestHooks.ParseImage(data);
        if (uncoveredData)
        {
            Assert.AreEqual("The volume could not be read completely.", result.ErrorMessage);
            Assert.AreEqual(0UL, result.TotalRecords);
            Assert.AreEqual(IntPtr.Zero, result.Entries);
        }
        else
        {
            Assert.AreEqual(string.Empty, result.ErrorMessage);
            Assert.AreEqual((ulong)expectedRecords, result.TotalRecords);
        }
    }

    // --- An extension record the $MFT cannot hold ---

    [TestMethod]
    public void ParseMFTRecords_ExtensionRecordNotInTheMft_FailsTheParse()
    {
        // AttributeList points to segment 9999, past the 1024 records of the $MFT.
        var data = BuildBootSector();
        WriteFileRecord(data, 4096);

        const int a1 = 4096 + 0x38;
        var a1Len = WriteNonResidentDataAttribute(data, a1, 1024L * 1024, 1, 256);

        var a2 = a1 + a1Len;
        var a2Len = WriteResidentAttributeList(data, a2, (9999, 256));

        WriteEndMarker(data, a2 + a2Len);

        var result = NativeTestHooks.ParseImage(data);
        Assert.AreEqual("MFT extension record lies past the MFT valid data", result.ErrorMessage);
        Assert.AreEqual(0UL, result.UsedRecords);
        Assert.AreEqual(IntPtr.Zero, result.Entries);
    }
}
