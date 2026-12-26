using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.SyntheticNtfsImage;

namespace MFTLib.Tests;

public partial class NativeMftProcessingTests
{
    // --- ReadMFTRecord: Read failure during extension record ---

    [TestMethod]
    public void ParseMFTRecords_ReadFailDuringExtensionRecordRead()
    {
        // Reads: 1=boot sector, 2=record 0, 3=ReadMFTRecord for extension -> fail here
        var data = BuildBootSector();
        WriteFileRecord(data, 4096);

        const int a1 = 4096 + 0x38;
        var a1Len = WriteNonResidentDataAttribute(data, a1, 1024L * 1024, 1, 256);

        var a2 = a1 + a1Len;
        var a2Len = WriteResidentAttributeList(data, a2, (1, 256));

        WriteEndMarker(data, a2 + a2Len);
        WriteMftExtensionRecord(data, 5120, 0x0002, 256, 100, 1);

        NativeTestHooks.NativeSetReadFailCountdown(3);
        var result = NativeTestHooks.ParseImage(data);
        Assert.AreEqual("The volume could not be read completely.", result.ErrorMessage);
        Assert.AreEqual(0UL, result.UsedRecords);
        Assert.AreEqual(IntPtr.Zero, result.Entries);
    }

    // --- VolumeReadChunk Read failure ---

    [TestMethod]
    public void ParseMFTRecords_VolumeReadChunkFail_ReturnsZeroUsedRecords()
    {
        // With no attribute list, reads: 1=boot sector, 2=record 0, 3=VolumeReadChunk -> fail
        var data = BuildBootSector();
        WriteFileRecord(data, 4096);

        // Just a Data attribute, no AttributeList -> straight to VolumeReadChunk
        const int a1 = 4096 + 0x38;
        WriteNonResidentDataAttribute(data, a1, 1024L * 1024, 1, 256);
        WriteEndMarker(data, a1 + 0x48);

        NativeTestHooks.NativeSetReadFailCountdown(3);
        var result = NativeTestHooks.ParseImage(data);
        Assert.AreEqual(0UL, result.UsedRecords);
        Assert.AreEqual(IntPtr.Zero, result.Entries);
        Assert.IsFalse(string.IsNullOrEmpty(result.ErrorMessage), "a failed batch read must fail the parse");
    }

    // --- ReadNonResidentData failure ---

    [TestMethod]
    public void ParseMFTRecords_ReadFailDuringNonResidentAttributeList()
    {
        // Record 0 has non-resident AttributeList. Read #3 targets its data -> fail.
        var data = BuildBootSector();
        WriteFileRecord(data, 4096);

        // Attribute 1: Data (non-resident) -> clusters 1..256
        const int a1 = 4096 + 0x38;
        var a1Len = WriteNonResidentDataAttribute(data, a1, 1024L * 1024, 1, 256);

        // Attribute 2: Non-resident AttributeList (FormCode=1)
        var a2 = a1 + a1Len;
        // TypeCode = AttributeList (0x20)
        data[a2] = 0x20;
        // RecordLength = 72 (0x48)
        data[a2 + 4] = 0x48;
        // FormCode = 1 (non-resident)
        data[a2 + 8] = 0x01;
        // MappingPairsOffset = 0x40
        data[a2 + 0x20] = 0x40;
        // FileSize = 4096 (one cluster of attribute list data)
        var attrListSize = BitConverter.GetBytes(4096L);
        Array.Copy(attrListSize, 0, data, a2 + 0x28, 8); // AllocatedLength
        Array.Copy(attrListSize, 0, data, a2 + 0x30, 8); // FileSize
        Array.Copy(attrListSize, 0, data, a2 + 0x38, 8); // ValidDataLength
        // Data run: cluster 300, 1 cluster
        data[a2 + 0x40] = 0x21; // 1-byte length, 2-byte signed offset
        data[a2 + 0x41] = 0x01; // 1 cluster
        data[a2 + 0x42] = 0x80; // cluster 128
        data[a2 + 0x43] = 0x00;
        data[a2 + 0x44] = 0x00; // terminator

        WriteEndMarker(data, a2 + 0x48);

        NativeTestHooks.NativeSetReadFailCountdown(3);
        var result = NativeTestHooks.ParseImage(data);
        Assert.AreEqual("The volume could not be read completely.", result.ErrorMessage);
        Assert.AreEqual(0UL, result.UsedRecords);
        Assert.AreEqual(IntPtr.Zero, result.Entries);
    }

    // --- FreeMftResult null safety ---

    [TestMethod]
    public void FreeMftResult_NullPointer_DoesNotThrow()
    {
        MFTLibNative.Hooks._freeMftResult(IntPtr.Zero);
    }

    // --- Platform pread/pwrite failure branches (platform_win32.cpp) ---

    [TestMethod]
    [TestCategory("DumpFile")]
    public void GenerateSyntheticMFT_PlatformWriteFail_WritesNoBytes()
    {
        // More than one buffer makes the generator observe the failed asynchronous
        // write before scheduling the final batch.
        using var temporaryFile = new TempFile(create: false);
        var path = temporaryFile.Path;
        NativeTestHooks.NativeSetFailPlatformWrite(1);
        var success = MFTLibNative.GenerateSyntheticMftSized(path, 600, 256, 1024);
        Assert.IsFalse(success, "Generation should report failure when the write fails");
        Assert.AreEqual(0L, new FileInfo(path).Length);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public void ReadPlatformBytes_WriteOnlyHandle_ReturnsFailure()
    {
        using var file = new TempFile();
        using var handle = File.OpenHandle(file.Path, FileMode.Open, FileAccess.Write);

        var read = NativeTestHooks.NativeTransferPlatformBytes(handle.DangerousGetHandle(), new byte[4], 4,
            write: false);

        Assert.AreEqual(-1L, read);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public void WritePlatformBytes_ReadOnlyHandle_ReturnsFailure()
    {
        using var file = new TempFile();
        using var handle = File.OpenHandle(file.Path);

        var written = NativeTestHooks.NativeTransferPlatformBytes(handle.DangerousGetHandle(), [1, 2, 3, 4], 4,
            write: true);

        Assert.AreEqual(-1L, written);
        Assert.AreEqual(0L, new FileInfo(file.Path).Length);
    }

    // --- Helpers for building synthetic NTFS data ---

    const int AttributeListEntrySize = 28;

    // An unnamed $DATA extent starting at lowestVcn, in the segment's incarnation with sequence number 1.
    static void WriteAttributeListEntry(byte[] data, int entry, uint segment, long lowestVcn)
    {
        data[entry] = 0x80;
        data[entry + 4] = AttributeListEntrySize;
        data[entry + 5] = 0;
        BitConverter.GetBytes(lowestVcn).CopyTo(data, entry + 8);
        BitConverter.GetBytes((1UL << 48) | segment).CopyTo(data, entry + 16);
    }

    static int WriteResidentAttributeList(byte[] data, int offset, params (uint Segment, long LowestVcn)[] extents)
    {
        const int valueOffset = 0x18;

        data[offset] = 0x20;
        data[offset + 8] = 0x00;
        var valueLength = AttributeListEntrySize * extents.Length;
        data[offset + 0x10] = (byte)(valueLength & 0xFF);
        data[offset + 0x11] = (byte)((valueLength >> 8) & 0xFF);
        data[offset + 0x14] = valueOffset;

        for (var index = 0; index < extents.Length; index++)
        {
            WriteAttributeListEntry(data, offset + valueOffset + (index * AttributeListEntrySize),
                extents[index].Segment, extents[index].LowestVcn);
        }

        var totalLength = (valueOffset + valueLength + 7) & ~7;
        data[offset + 4] = (byte)(totalLength & 0xFF);
        data[offset + 5] = (byte)((totalLength >> 8) & 0xFF);
        return totalLength;
    }
}
